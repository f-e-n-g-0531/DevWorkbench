using System.ComponentModel;
using System.IO;
using System.Windows;

namespace DevWorkbench.Desktop;

internal enum GitResetMode { Soft, Mixed, Hard }

internal static partial class VcsReader
{
    internal static async Task ResetGitBranchAsync(VcsRepository repository, GitRepositoryState expected,
        VcsCommit commit, GitResetMode mode, CancellationToken token)
    {
        var current = await GitRepositoryAsync(repository, token);
        ValidateGitActionState(expected, current);
        if (current.Branch.Length == 0 || current.Operation is not null)
            throw new InvalidDataException(UiText.Get("请先检出本地分支并结束当前 Git 操作。"));
        var option = mode switch
        {
            GitResetMode.Soft => "--soft",
            GitResetMode.Mixed => "--mixed",
            GitResetMode.Hard => "--hard",
            _ => throw new ArgumentOutOfRangeException(nameof(mode))
        };
        await RepositoryCommand.CheckedAsync(repository, token, "reset", option, "--no-recurse-submodules", commit.Id, "--");
    }
}

public partial class VcsView
{
    private async Task ResetBranchToCommitAsync(VcsRepository repository, VcsCommit commit, VcsReference expectedBranch)
    {
        if (_closed || !RepositoryMenuState.Ready || !Equals(RepositoryTabs.SelectedItem, repository))
            return;
        var workspace = _workspace?.Id;
        var operation = UiText.Get("重置分支");
        _openingGitAction = true;
        NotifyRepositoryMenuChanged();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var state = await VcsReader.GitRepositoryAsync(repository, timeout.Token);
            if (!IsCurrent())
                return;
            if (state.Branch != expectedBranch.Label || state.Head != expectedBranch.Target || state.Operation is not null)
                throw new InvalidDataException(UiText.Get("当前分支或操作状态已变化，请重新发起操作。"));
            var dialog = new GitResetDialog(state.Branch, commit) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() != true || !IsCurrent())
                return;

            var mode = dialog.Mode;
            await RunWriteAsync(repository, operation, async token =>
            {
                await VcsReader.ResetGitBranchAsync(repository, state, commit, mode, token);
                return UiText.Format("已将「{0}」重置到 {1}。", state.Branch, commit.Abbreviation);
            }, checkedOutBranch: expectedBranch.Name);
        }
        catch (OperationCanceledException)
        {
            RecordOperation(repository, operation, UiText.Get("读取 Git 仓库状态超时。"), VcsOperationResult.TimedOut);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            RecordOperation(repository, operation, error.Message, VcsOperationResult.Failed);
        }
        finally
        {
            _openingGitAction = false;
            NotifyRepositoryMenuChanged();
        }

        bool IsCurrent() => !_closed && workspace == _workspace?.Id && Equals(RepositoryTabs.SelectedItem, repository);
    }
}
