using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record RebaseCommit(string Id, string Subject);
internal sealed record RebasePlan(string Head, string Branch, string? Base, RebaseCommit[] Commits);
internal sealed record RebaseStep(string CommitId, string Action, string? Message = null);

internal static partial class VcsReader
{
    internal static async Task<RebasePlan> PlanRebaseAsync(VcsRepository repository, string? @base, CancellationToken token)
    {
        var state = await GitRepositoryAsync(repository, token);
        if (state.Operation is not null || !state.HasCommit)
            throw new InvalidDataException(UiText.Get("请先完成当前操作，再整理提交。"));
        if (state.Branch.Length == 0)
            throw new InvalidDataException(UiText.Get("请先检出要整理的本地分支。"));
        if (@base is not null)
        {
            var ancestor = await RepositoryCommand.RunAsync(repository, token, "merge-base", "--is-ancestor", @base, state.Head);
            if (ancestor.ExitCode == 1)
                throw new InvalidDataException(UiText.Get("起点必须是当前 HEAD 的祖先。"));
            if (ancestor.ExitCode != 0)
                throw new IOException(ancestor.Error);
        }
        var range = @base is null ? state.Head : $"{@base}..{state.Head}";
        var merges = await RepositoryCommand.CheckedAsync(repository, token, "rev-list", "--max-count=1", "--merges", range);
        if (merges.Length > 0)
            throw new InvalidDataException(UiText.Get("该区间含有合并提交。请从合并之后的线性区间开始整理。"));
        var output = await RepositoryCommand.CheckedAsync(repository, token, "log", "-n", "201", "--reverse", "--format=%H%x00%s", "-z", range);
        var commits = output.TrimEnd('\0').Split('\0').Chunk(2)
            .Where(fields => fields.Length == 2).Select(fields => new RebaseCommit(fields[0], fields[1])).ToArray();
        if (commits.Length is 0 or > 200)
            throw new InvalidDataException(UiText.Get("请选择包含 1 至 200 条待整理提交的起点。"));
        return new(state.Head, state.Branch, @base, commits);
    }

    internal static async Task<RebasePlan> PlanQuickRebaseAsync(VcsRepository repository, VcsCommit commit,
        string action, CancellationToken token)
    {
        var @base = commit.FirstParent;
        if (action is "squash" or "fixup")
        {
            if (@base is null)
                throw new InvalidDataException(UiText.Get("此提交没有可合并的父提交。"));
            var parent = await RepositoryCommand.CheckedAsync(repository, token, "rev-list", "--parents", "-n", "1", @base, "--");
            @base = parent.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries).Skip(1).FirstOrDefault();
        }
        var plan = await PlanRebaseAsync(repository, @base, token);
        if (!plan.Commits.Any(row => row.Id == commit.Id))
            throw new InvalidDataException(UiText.Get("所选提交不在当前分支的变基范围内。"));
        return plan;
    }

    internal static async Task ExecuteRebaseAsync(VcsRepository repository, RebasePlan plan, RebaseStep[] steps,
        CancellationToken token)
    {
        var state = await GitRepositoryAsync(repository, token);
        if (state.Operation is not null)
            throw new InvalidDataException(UiText.Get("请先完成当前操作，再整理提交。"));
        var work = await WorkingAsync(repository, token);
        if (work.Index?.Head != plan.Head || work.Index.Branch != plan.Branch
            || work.Changes.Any(file => file.Area != ChangeArea.Untracked))
            throw new InvalidDataException(UiText.Get("分支或工作目录已变化。请处理当前改动后重新发起变基。"));
        var firstAction = steps.FirstOrDefault(step => step.Action != "drop")?.Action;
        if (!steps.Select(step => step.CommitId).Order().SequenceEqual(plan.Commits.Select(commit => commit.Id).Order())
            || steps.Any(step => step.Action is not ("pick" or "drop" or "squash" or "fixup" or "reword" or "edit")
                || step.Action == "reword" && string.IsNullOrWhiteSpace(step.Message))
            || firstAction is "squash" or "fixup" || (firstAction is null && plan.Base is null))
            throw new InvalidDataException(UiText.Get("重排计划无效。合并操作需要前一条保留的提交，根提交变基需保留至少一条提交。"));

        var path = Path.Combine(Path.GetTempPath(), $"DevWorkbench-rebase-{Guid.NewGuid():N}.todo");
        try
        {
            await File.WriteAllLinesAsync(path, steps.SelectMany(TodoLines), token);
            var environment = new Dictionary<string, string>
            {
                ["DEVWORKBENCH_REBASE_TODO"] = path.Replace('\\', '/'),
                ["GIT_SEQUENCE_EDITOR"] = "sh -c 'cat \"$DEVWORKBENCH_REBASE_TODO\" > \"$1\"' --"
            };
            string[] start = plan.Base is { } baseCommit ? ["--", baseCommit] : ["--root"];
            await RepositoryCommand.CheckedAsync(repository, token, ["rebase", "--interactive", "--no-autostash", "--no-update-refs",
                "--no-rebase-merges", "--reapply-cherry-picks", "--empty=stop", .. start], environment);
        }
        finally
        {
            DeleteTemporaryFile(path);
        }
    }

    private static IEnumerable<string> TodoLines(RebaseStep step)
    {
        if (step.Action != "reword")
        {
            yield return $"{step.Action} {step.CommitId}";
            yield break;
        }
        yield return $"pick {step.CommitId}";
        // The message travels with the todo so continuing after a conflict does not depend on the temp file.
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(step.Message!.ReplaceLineEndings("\n")));
        yield return $"exec printf '%s' '{encoded}' | base64 -d | git commit --amend --cleanup=verbatim --file -";
    }
}

internal sealed class RebaseWindow : WorkbenchDialog
{
    private readonly ObservableCollection<RebasePlanRow> _rows;
    internal RebaseStep[] Steps => _rows.Select(row => new RebaseStep(row.Commit.Id, row.Action, row.Message)).ToArray();

    internal RebaseWindow(RebasePlan plan)
    {
        Title = UiText.Get("交互式变基");
        Width = 745;
        Height = 480;
        MinWidth = 520;
        MinHeight = 335;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _rows = new(plan.Commits.Select(commit => new RebasePlanRow(commit)));
        var grid = new DataGrid
        {
            ItemsSource = _rows, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
            CanUserSortColumns = false, CanUserReorderColumns = false, SelectionMode = DataGridSelectionMode.Single,
            Margin = new(0, 9, 0, 9)
        };
        grid.Columns.Add(new DataGridComboBoxColumn
        {
            Header = UiText.Get("动作"), Width = 115, ItemsSource = new[] { "pick", "reword", "edit", "squash", "fixup", "drop" },
            SelectedItemBinding = new Binding(nameof(RebasePlanRow.Action)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }
        });
        grid.Columns.Add(new DataGridTextColumn { Header = UiText.Get("提交"), Width = 100, IsReadOnly = true, Binding = new Binding("Abbreviation") });
        grid.Columns.Add(new DataGridTextColumn { Header = UiText.Get("说明"), Width = new(1, DataGridLengthUnitType.Star),
            IsReadOnly = true, Binding = new Binding("Commit.Subject") });
        grid.Columns.Add(new DataGridTextColumn { Header = UiText.Get("新提交说明（reword）"), Width = new(1, DataGridLengthUnitType.Star),
            Binding = new Binding(nameof(RebasePlanRow.Message)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged } });

        var panel = new DockPanel { Margin = new(15) };
        var start = plan.Base is { } baseCommit ? baseCommit[..10] : UiText.Get("（根提交）");
        var label = new TextBlock { Text = UiText.Format("{0} · 基于 {1} 重排 {2} 条提交", plan.Branch, start, plan.Commits.Length) };
        panel.Children.Add(label);
        DockPanel.SetDock(label, Dock.Top);
        var buttons = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        var up = new Button { Content = UiText.Get("上移"), Padding = new(8, 3, 8, 3), Margin = new(0, 0, 6, 0) };
        var down = new Button { Content = UiText.Get("下移"), Padding = new(8, 3, 8, 3) };
        var apply = new Button { Content = UiText.Get("开始变基"), Padding = new(8, 3, 8, 3), IsDefault = true };
        apply.SetResourceReference(StyleProperty, "PrimaryButton");
        var cancel = new Button { Content = UiText.Get("取消"), Padding = new(8, 3, 8, 3), IsCancel = true, Margin = new(8, 0, 0, 0) };
        DockPanel.SetDock(cancel, Dock.Right);
        DockPanel.SetDock(apply, Dock.Right);
        DockPanel.SetDock(up, Dock.Left);
        DockPanel.SetDock(down, Dock.Left);
        buttons.Children.Add(cancel);
        buttons.Children.Add(apply);
        buttons.Children.Add(up);
        buttons.Children.Add(down);
        buttons.Children.Add(new TextBlock());
        AutomationProperties.SetAutomationId(grid, "RebasePlan");
        up.Click += (_, _) => Move(-1);
        down.Click += (_, _) => Move(1);
        apply.Click += (_, _) =>
        {
            grid.CommitEdit(DataGridEditingUnit.Cell, true);
            grid.CommitEdit(DataGridEditingUnit.Row, true);
            DialogResult = true;
        };
        panel.Children.Add(buttons);
        panel.Children.Add(grid);
        Content = panel;

        void Move(int offset)
        {
            var from = grid.SelectedIndex;
            var to = from + offset;
            if (from < 0 || to < 0 || to >= _rows.Count)
                return;
            grid.CommitEdit(DataGridEditingUnit.Cell, true);
            _rows.Move(from, to);
            grid.SelectedIndex = to;
            grid.ScrollIntoView(_rows[to]);
        }
    }

    private sealed class RebasePlanRow(RebaseCommit commit)
    {
        public RebaseCommit Commit { get; } = commit;
        public string Abbreviation => Commit.Id[..10];
        public string Action { get; set; } = "pick";
        public string Message { get; set; } = "";
    }
}

internal sealed class RewordCommitDialog : WorkbenchDialog
{
    private readonly TextBox _message;
    internal string Message => _message.Text;

    internal RewordCommitDialog(string summary, string message)
    {
        Title = UiText.Get("修改提交说明");
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new(20) };
        Content = panel;
        panel.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 9) });
        _message = new TextBox
        {
            Text = message, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 110, MaxHeight = 280,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(7)
        };
        AutomationProperties.SetName(_message, UiText.Get("说明"));
        panel.Children.Add(_message);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
        var apply = new Button { Content = UiText.Get("开始变基"), IsDefault = true, IsEnabled = !string.IsNullOrWhiteSpace(message) };
        apply.SetResourceReference(StyleProperty, "PrimaryButton");
        _message.TextChanged += (_, _) => apply.IsEnabled = !string.IsNullOrWhiteSpace(Message);
        apply.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(apply);
        buttons.Children.Add(new Button { Content = UiText.Get("取消"), IsCancel = true, Margin = new(8, 0, 0, 0) });
        panel.Children.Add(buttons);
        Loaded += (_, _) => _message.Focus();
    }
}

public partial class VcsView
{
    internal async void RebaseInteractively(object sender, RoutedEventArgs e)
    {
        if (RepositoryTabs.SelectedItem is VcsRepository { Kind: RepositoryKind.Git } repository
            && CommitList.SelectedItem is HistoryRow row)
            await RebaseFromCommitAsync(repository, row.Commit);
    }

    private async Task RebaseFromCommitAsync(VcsRepository repository, VcsCommit commit, string? quickAction = null,
        VcsReference? expectedBranch = null)
    {
        if (_closed || !RepositoryMenuState.Ready || !Equals(RepositoryTabs.SelectedItem, repository))
            return;
        _openingGitAction = true;
        NotifyRepositoryMenuChanged();
        var workspace = _workspace?.Id;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var plan = quickAction is null
                ? await VcsReader.PlanRebaseAsync(repository, commit.Id, timeout.Token)
                : await VcsReader.PlanQuickRebaseAsync(repository, commit, quickAction, timeout.Token);
            if (!IsCurrent())
                return;
            if (expectedBranch is not null && (plan.Branch != expectedBranch.Label || plan.Head != expectedBranch.Target))
                throw new InvalidDataException(UiText.Get("当前分支或操作状态已变化，请重新发起操作。"));

            RebaseStep[] steps;
            var owner = Window.GetWindow(this);
            if (quickAction is null)
            {
                var window = new RebaseWindow(plan) { Owner = owner };
                if (window.ShowDialog() != true)
                    return;
                steps = window.Steps;
            }
            else
            {
                string? message = null;
                var summary = $"{plan.Branch} · {commit.Abbreviation}  {commit.Subject}";
                if (quickAction == "reword")
                {
                    var details = await VcsReader.CommitDetailsAsync(repository, commit, timeout.Token);
                    if (!IsCurrent())
                        return;
                    var window = new RewordCommitDialog(summary, details.Message) { Owner = owner };
                    if (window.ShowDialog() != true)
                        return;
                    message = window.Message;
                }
                else
                {
                    var description = quickAction switch
                    {
                        "edit" => UiText.Get("变基会在此提交处暂停。修改并修订该提交后，可从「操作」菜单继续变基。"),
                        "squash" => UiText.Get("将此提交及其说明合并到父提交。"),
                        "fixup" => UiText.Get("将此提交的改动合并到父提交，保留父提交的说明。"),
                        _ => UiText.Get("从当前分支的历史中移除此提交。")
                    };
                    if (WorkbenchMessage.Show(owner, $"{summary}\n\n{description}", UiText.Get("交互式变基"),
                            MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK)
                        return;
                }
                steps = plan.Commits.Select(row => row.Id == commit.Id
                    ? new RebaseStep(row.Id, quickAction, message) : new RebaseStep(row.Id, "pick")).ToArray();
            }
            if (!IsCurrent())
                return;

            var paused = false;
            await RunWriteAsync(repository, UiText.Get("交互式变基"), async token =>
            {
                await VcsReader.ExecuteRebaseAsync(repository, plan, steps, token);
                if (!steps.Any(step => step.Action == "edit"))
                    return UiText.Get("交互式变基已完成。");
                paused = true;
                return UiText.Get("变基已暂停，正在等待编辑提交。");
            });
            if (paused && IsCurrent())
                WorkingView.IsChecked = true;
        }
        catch (OperationCanceledException)
        {
            RecordOperation(repository, UiText.Get("交互式变基"), UiText.Get("读取变基范围超时。"), VcsOperationResult.TimedOut);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or Win32Exception or UnauthorizedAccessException)
        {
            RecordOperation(repository, UiText.Get("交互式变基"), error.Message, VcsOperationResult.Failed);
        }
        finally
        {
            _openingGitAction = false;
            NotifyRepositoryMenuChanged();
        }

        bool IsCurrent() => !_closed && workspace == _workspace?.Id && Equals(RepositoryTabs.SelectedItem, repository);
    }
}
