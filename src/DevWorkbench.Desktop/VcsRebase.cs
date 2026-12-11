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
internal sealed record RebasePlan(string Head, string Branch, string Base, RebaseCommit[] Commits);
internal sealed record RebaseStep(string CommitId, string Action, string? Message = null);

internal static partial class VcsReader
{
    internal static async Task<RebasePlan> PlanRebaseAsync(VcsRepository repository, string @base, CancellationToken token)
    {
        var state = await GitRepositoryAsync(repository, token);
        if (state.Operation is not null || !state.HasCommit)
            throw new InvalidDataException(UiText.Get("请先完成当前操作，再整理提交。"));
        var ancestor = await RunAsync(repository, token, "merge-base", "--is-ancestor", @base, state.Head);
        if (ancestor.ExitCode == 1)
            throw new InvalidDataException(UiText.Get("起点必须是当前 HEAD 的祖先。"));
        if (ancestor.ExitCode != 0)
            throw new IOException(ancestor.Error);
        var range = $"{@base}..{state.Head}";
        var merges = await CheckedAsync(repository, token, "rev-list", "--max-count=1", "--merges", range);
        if (merges.Length > 0)
            throw new InvalidDataException(UiText.Get("该区间含有合并提交。请从合并之后的线性区间开始整理。"));
        var output = await CheckedAsync(repository, token, "log", "-n", "201", "--reverse", "--format=%H%x00%s", "-z", range);
        var commits = output.TrimEnd('\0').Split('\0').Chunk(2)
            .Where(fields => fields.Length == 2).Select(fields => new RebaseCommit(fields[0], fields[1])).ToArray();
        if (commits.Length is 0 or > 200)
            throw new InvalidDataException(UiText.Get("请选择包含 1 至 200 条待整理提交的起点。"));
        return new(state.Head, state.Branch, @base, commits);
    }

    internal static async Task ExecuteRebaseAsync(VcsRepository repository, RebasePlan plan, RebaseStep[] steps,
        CancellationToken token)
    {
        var work = await WorkingAsync(repository, token);
        if (work.Index?.Head != plan.Head || work.Index.Branch != plan.Branch
            || work.Changes.Any(file => file.Area != ChangeArea.Untracked))
            throw new InvalidDataException(UiText.Get("分支或工作目录已变化。请处理当前改动后重新发起变基。"));
        if (!steps.Select(step => step.CommitId).Order().SequenceEqual(plan.Commits.Select(commit => commit.Id).Order())
            || steps.Any(step => step.Action is not ("pick" or "drop" or "squash" or "fixup" or "reword")
                || step.Action == "reword" && string.IsNullOrWhiteSpace(step.Message))
            || steps.FirstOrDefault(step => step.Action != "drop")?.Action is not ("pick" or "reword"))
            throw new InvalidDataException(UiText.Get("重排计划无效。第一条保留的提交需使用 pick 或 reword。"));

        var path = Path.Combine(Path.GetTempPath(), $"DevWorkbench-rebase-{Guid.NewGuid():N}.todo");
        try
        {
            await File.WriteAllLinesAsync(path, steps.SelectMany(TodoLines), token);
            var environment = new Dictionary<string, string>
            {
                ["DEVWORKBENCH_REBASE_TODO"] = path.Replace('\\', '/'),
                ["GIT_SEQUENCE_EDITOR"] = "sh -c 'cat \"$DEVWORKBENCH_REBASE_TODO\" > \"$1\"' --"
            };
            await CheckedAsync(repository, token, ["rebase", "--interactive", "--no-autostash", "--no-update-refs",
                "--no-rebase-merges", "--reapply-cherry-picks", "--empty=stop", "--", plan.Base], environment);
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
            Header = UiText.Get("动作"), Width = 115, ItemsSource = new[] { "pick", "reword", "squash", "fixup", "drop" },
            SelectedItemBinding = new Binding(nameof(RebasePlanRow.Action)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }
        });
        grid.Columns.Add(new DataGridTextColumn { Header = UiText.Get("提交"), Width = 100, IsReadOnly = true, Binding = new Binding("Abbreviation") });
        grid.Columns.Add(new DataGridTextColumn { Header = UiText.Get("说明"), Width = new(1, DataGridLengthUnitType.Star),
            IsReadOnly = true, Binding = new Binding("Commit.Subject") });
        grid.Columns.Add(new DataGridTextColumn { Header = UiText.Get("新提交说明（reword）"), Width = new(1, DataGridLengthUnitType.Star),
            Binding = new Binding(nameof(RebasePlanRow.Message)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged } });

        var panel = new DockPanel { Margin = new(15) };
        var label = new TextBlock { Text = UiText.Format("{0} · 基于 {1} 重排 {2} 条提交", plan.Branch, plan.Base[..10], plan.Commits.Length) };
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

public partial class VcsView
{
    internal async void RebaseInteractively(object sender, RoutedEventArgs e)
    {
        if (RepositoryTabs.SelectedItem is VcsRepository { Kind: RepositoryKind.Git } repository
            && CommitList.SelectedItem is HistoryRow row)
            await RebaseFromCommitAsync(repository, row.Commit);
    }

    private async Task RebaseFromCommitAsync(VcsRepository repository, VcsCommit commit)
    {
        if (_closed || !RepositoryMenuState.Ready || !Equals(RepositoryTabs.SelectedItem, repository))
            return;
        _openingGitAction = true;
        NotifyRepositoryMenuChanged();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var plan = await VcsReader.PlanRebaseAsync(repository, commit.Id, timeout.Token);
            if (_closed || !Equals(RepositoryTabs.SelectedItem, repository))
                return;
            var window = new RebaseWindow(plan) { Owner = Window.GetWindow(this) };
            if (window.ShowDialog() != true)
                return;
            var steps = window.Steps;
            await RunWriteAsync(repository, UiText.Get("交互式变基"), async token =>
            {
                await VcsReader.ExecuteRebaseAsync(repository, plan, steps, token);
                return UiText.Get("交互式变基已完成。");
            });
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
    }
}
