using System.IO;
using System.Windows.Controls;
using System.Windows.Input;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static partial class VcsReader
{
    internal static async Task<string> GitCommitInfoAsync(VcsRepository repository, VcsCommit[] commits, CancellationToken token) =>
        (await CheckedAsync(repository, token, ["show", "--no-patch", "--no-show-signature", "--no-notes",
            "--no-decorate", "--no-color", "--format=medium", .. commits.Select(commit => commit.Id), "--"])).TrimEnd();

    internal static async Task ExportGitCommitPatchAsync(VcsRepository repository, VcsCommit commit, string? parent,
        Stream output, CancellationToken token)
    {
        string[] flags = ["--binary", "--no-ext-diff", "--no-textconv", "--no-color", "--no-relative", "--src-prefix=a/", "--dst-prefix=b/", "-M"];
        parent ??= commit.FirstParent;
        var patch = parent is null
            ? await ReadPatchAsync(repository, token, ["diff-tree", "--root", "-r", "-p", "--no-commit-id", .. flags, commit.Id, "--"])
            : await ReadPatchAsync(repository, token, ["diff", .. flags, parent, commit.Id, "--"]);
        if (patch.Content.Length == 0)
            throw new InvalidDataException(UiText.Get("此提交没有可导出的文件变更。"));
        await output.WriteAsync(patch.GetBytes(), token);
    }
}

public partial class VcsView
{
    private void CommitMenu(Control owner, ContextMenu menu)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository { Kind: RepositoryKind.Git } repository)
            return;

        var rows = SelectedHistoryRows();
        if (rows.Length == 0)
            return;
        var ready = !_closed && RepositoryMenuState.Ready;
        if (rows is [var row])
        {
            var commit = row.Commit;
            var branches = _references.Where(reference => reference.Target == commit.Id
                && reference.Group is "本地分支" or "远端分支").ToArray();
            foreach (var branch in branches)
            {
                var submenu = new MenuItem { Header = branch.Label, IsEnabled = ready };
                PopulateBranchMenu(submenu, repository, branch);
                menu.Items.Add(submenu);
            }
            if (branches.Length > 0)
                menu.Items.Add(new Separator());

            AddAction("CommitContextNewBranch", GitAction.NewBranch, "新建分支…", "Ctrl+Shift+B");
            AddAction("CommitContextNewTag", GitAction.NewTag, "新建标签…", "Ctrl+Shift+G");
            menu.Items.Add(new Separator());
            var rebase = new MenuItem { Header = UiText.Get("交互式变基"), IsEnabled = ready };
            AddMenuItem(rebase, "CommitContextRebase", UiText.Get("从此处交互式变基…"),
                async () => await RebaseFromCommitAsync(repository, commit));
            menu.Items.Add(rebase);
            menu.Items.Add(new Separator());
            AddAction("CommitContextCheckout", GitAction.CheckoutCommit, "检出提交…");
            AddAction("CommitContextCherryPick", GitAction.CherryPick, "拣选提交…");
            AddAction("CommitContextRevert", GitAction.Revert, "撤销提交…");

            var parent = (ComparisonParent.SelectedItem as ParentChoice)?.Id;
            AddMenuItem(menu, "CommitContextSavePatch", UiText.Get("另存为补丁…"),
                async () => await SaveGitPatchAsync(repository, UiText.Get("另存为补丁…").TrimEnd('…'), $"{commit.Abbreviation}.patch",
                    (output, token) => VcsReader.ExportGitCommitPatchAsync(repository, commit, parent, output, token)), ready);
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "CommitContextCompareWorkingTree", UiText.Get("与工作区变更比较"),
                () => LoadWorkingTreeComparison(repository, new(commit.Id, "", ToWorkingTree: true)), ready);
            menu.Items.Add(new Separator());

            void AddAction(string id, GitAction action, string title, string shortcut = "")
            {
                var caption = UiText.Get(title);
                AddMenuItem(menu, id, caption, async () => await RunGitActionAsync(action, caption.TrimEnd('…'),
                    targetRepository: repository, targetCommit: commit), ready, shortcut);
            }
        }

        var commits = rows.Select(row => row.Commit).ToArray();
        AddMenuItem(menu, "CommitContextCopySha", UiText.Get("复制提交 SHA"),
            () => CopyContextText(string.Join(Environment.NewLine, commits.Select(commit => commit.Id))), shortcut: "Ctrl+C");
        AddMenuItem(menu, "CommitContextCopyInfo", UiText.Get("复制提交信息"),
            async () => await CopyGitCommitInfoAsync(repository, commits), shortcut: "Ctrl+Shift+C");
    }

    private Task CopyGitCommitInfoAsync(VcsRepository repository, VcsCommit[] commits) =>
        RunGitFileQueryAsync(repository, UiText.Get("复制提交信息"), async token =>
        {
            var info = await VcsReader.GitCommitInfoAsync(repository, commits, token);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!_closed)
                    CopyContextText(info);
            });
        }, TimeSpan.FromSeconds(25));

    private bool HandleGitCommitShortcut(KeyEventArgs e)
    {
        if (!CommitList.IsKeyboardFocusWithin || RepositoryTabs.SelectedItem is not VcsRepository { Kind: RepositoryKind.Git } repository)
            return false;
        var rows = SelectedHistoryRows();
        if (rows.Length == 0)
            return false;

        switch (e.Key, Keyboard.Modifiers)
        {
            case (Key.C, ModifierKeys.Control):
                CopyContextText(string.Join(Environment.NewLine, rows.Select(row => row.Commit.Id)));
                break;
            case (Key.C, ModifierKeys.Control | ModifierKeys.Shift):
                _ = CopyGitCommitInfoAsync(repository, rows.Select(row => row.Commit).ToArray());
                break;
            case (Key.B, ModifierKeys.Control | ModifierKeys.Shift) when rows is [var branch]:
                _ = RunGitActionAsync(GitAction.NewBranch, UiText.Get("新建分支"), targetRepository: repository, targetCommit: branch.Commit);
                break;
            case (Key.G, ModifierKeys.Control | ModifierKeys.Shift) when rows is [var tag]:
                _ = RunGitActionAsync(GitAction.NewTag, UiText.Get("新建标签"), targetRepository: repository, targetCommit: tag.Commit);
                break;
            default:
                return false;
        }
        e.Handled = true;
        return true;
    }
}
