using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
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
                ? await GitRebase.PlanRebaseAsync(repository, commit.Id, timeout.Token)
                : await GitRebase.PlanQuickRebaseAsync(repository, commit, quickAction, timeout.Token);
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
                    var details = await RepositoryHistory.CommitDetailsAsync(repository, commit, timeout.Token);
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
                await GitRebase.ExecuteRebaseAsync(repository, plan, steps, token);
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
