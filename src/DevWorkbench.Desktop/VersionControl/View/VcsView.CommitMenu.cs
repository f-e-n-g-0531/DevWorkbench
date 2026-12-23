using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static partial class VcsReader
{
    internal static async Task<string> GitCommitInfoAsync(VcsRepository repository, VcsCommit[] commits, CancellationToken token) =>
        (await RepositoryCommand.CheckedAsync(repository, token, ["show", "--no-patch", "--no-show-signature", "--no-notes",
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

    internal static Task<VcsPatch> SvnRevisionPatchAsync(VcsRepository repository, VcsCommit commit, CancellationToken token) =>
        ReadPatchAsync(repository, token, "diff", "--internal-diff", "-c", commit.Id, "--", ".");
}

public partial class VcsView
{
    private void CommitMenu(ItemsControl menu)
    {
        if (RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;

        var rows = SelectedHistoryRows();
        if (rows.Length == 0)
            return;
        var ready = !_closed && RepositoryMenuState.Ready;
        var commits = rows.Select(item => item.Commit).ToArray();
        var reviewParent = repository.Kind == RepositoryKind.Git && commits.Length == 1
            ? SelectedGitParent(commits[0]) : null;
        AddMenuItem(menu, "CommitContextAiReview", UiText.Get("AI 代码审查"),
            () => ReviewCommits(repository, commits, reviewParent), ready);
        if (repository.Kind == RepositoryKind.Svn)
        {
            PopulateSvnRevisionMenu(menu, repository, rows, commits, ready);
            return;
        }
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

            AddMenuItem(menu, "CommitContextTree", UiText.Get("浏览文件树…"),
                () => new GitTreeWindow(repository, commit) { Owner = Window.GetWindow(this) }.ShowDialog(), ready);
            AddAction("CommitContextVerify", GitAction.VerifySignature, "验证提交签名…");
            AddAction("CommitContextNewBranch", GitAction.NewBranch, "新建分支…", "Ctrl+Shift+B");
            AddAction("CommitContextNewTag", GitAction.NewTag, "新建标签…", "Ctrl+Shift+G");
            menu.Items.Add(new Separator());
            var currentBranch = _references.FirstOrDefault(reference => reference.Current && reference.Group == "本地分支");
            var rebase = new MenuItem { Header = UiText.Get("交互式变基"), IsEnabled = ready && currentBranch is not null };
            AddMenuItem(rebase, "CommitContextRebase", currentBranch is null ? UiText.Get("从此处交互式变基…")
                    : UiText.Format("将「{0}」交互式变基到此处…", currentBranch.Label),
                async () => await RebaseFromCommitAsync(repository, commit, expectedBranch: currentBranch),
                currentBranch?.Target != commit.Id);
            rebase.Items.Add(new Separator());
            rebase.Items.Add(new MenuItem { Header = UiText.Get("快速操作"), IsEnabled = false });
            var singleParent = commit.Parents is not { Length: > 1 };
            AddQuickRebase("CommitContextReword", "修改提交说明…", "reword", singleParent);
            AddQuickRebase("CommitContextEdit", "编辑提交…", "edit", singleParent);
            AddQuickRebase("CommitContextSquash", "合并到父提交…", "squash", singleParent && commit.FirstParent is not null);
            AddQuickRebase("CommitContextFixup", "修补父提交…", "fixup", singleParent && commit.FirstParent is not null);
            AddQuickRebase("CommitContextDrop", "丢弃提交…", "drop",
                singleParent && (commit.FirstParent is not null || currentBranch?.Target != commit.Id));
            menu.Items.Add(rebase);
            menu.Items.Add(new Separator());
            AddMenuItem(menu, "CommitContextReset", currentBranch is null ? UiText.Get("重置分支…")
                    : UiText.Format("将「{0}」重置到此处…", currentBranch.Label),
                async () =>
                {
                    if (currentBranch is not null)
                        await ResetBranchToCommitAsync(repository, commit, currentBranch);
                }, ready && currentBranch is not null);
            menu.Items.Add(new Separator());
            AddAction("CommitContextCheckout", GitAction.CheckoutCommit, "检出提交…");
            AddAction("CommitContextCherryPick", GitAction.CherryPick, "拣选提交…");
            AddAction("CommitContextRevert", GitAction.Revert, "撤销提交…");

            AddMenuItem(menu, "CommitContextSavePatch", UiText.Get("另存为补丁…"),
                async () => await SavePatchAsync(repository, UiText.Get("另存为补丁…").TrimEnd('…'), $"{commit.Abbreviation}.patch",
                    (output, token) => VcsReader.ExportGitCommitPatchAsync(repository, commit, reviewParent, output, token)), ready);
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

            void AddQuickRebase(string id, string title, string action, bool enabled) =>
                AddMenuItem(rebase, id, UiText.Get(title),
                    async () => await RebaseFromCommitAsync(repository, commit, action, currentBranch), enabled);
        }

        AddMenuItem(menu, "CommitContextCopySha", UiText.Get("复制提交 SHA"),
            () => CopyContextText(string.Join(Environment.NewLine, commits.Select(commit => commit.Id))), shortcut: "Ctrl+C");
        AddMenuItem(menu, "CommitContextCopyInfo", UiText.Get("复制提交信息"),
            async () => await CopyGitCommitInfoAsync(repository, commits), shortcut: "Ctrl+Shift+C");
    }

    private string? SelectedGitParent(VcsCommit commit) =>
        (ComparisonParent.SelectedItem as ParentChoice)?.Id is { } parent && commit.Parents?.Contains(parent) == true
            ? parent : null;

    private void PopulateSvnRevisionMenu(ItemsControl menu, VcsRepository repository, HistoryRow[] rows,
        VcsCommit[] commits, bool ready)
    {
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "SvnRevisionCompare", UiText.Get("比较版本…"),
            async () => await CompareHistoryAsync(repository, rows, comparison: null), ready);
        if (commits is [var commit])
        {
            AddMenuItem(menu, "SvnRevisionUpdate", UiText.Format("更新工作副本到 {0}…", commit.Abbreviation),
                async () => await UpdateSvnAsync(repository, commit), ready);
            AddMenuItem(menu, "SvnRevisionReverse", UiText.Get("反向合并…"),
                async () => await ReverseSvnRevisionAsync(repository, commit), ready && commit.Id != "0");
            AddMenuItem(menu, "SvnRevisionSavePatch", UiText.Get("另存为补丁…"),
                async () => await SavePatchAsync(repository, UiText.Get("另存为补丁…").TrimEnd('…'),
                    $"{commit.Abbreviation}.patch", async (output, token) =>
                    {
                        var patch = await VcsReader.SvnRevisionPatchAsync(repository, commit, token);
                        if (patch.Content.Length == 0)
                            throw new InvalidDataException(UiText.Get("此提交没有可导出的文件变更。"));
                        await output.WriteAsync(patch.GetBytes(), token);
                    }), ready);
        }
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "SvnRevisionCopyNumber", UiText.Get("复制修订号"),
            () => CopyContextText(string.Join(Environment.NewLine, commits.Select(commit => commit.Id))), shortcut: "Ctrl+C");
        AddMenuItem(menu, "CommitContextCopyInfo", UiText.Get("复制提交信息"), () => CopySvnRevisionInfo(commits),
            shortcut: "Ctrl+Shift+C");
    }

    private void CopySvnRevisionInfo(IEnumerable<VcsCommit> commits) =>
        CopyContextText(string.Join(Environment.NewLine + Environment.NewLine, commits.Select(commit =>
            $"{commit.Abbreviation} | {commit.Author} | {commit.Date:yyyy-MM-dd HH:mm:ss zzz}{Environment.NewLine}{commit.Message ?? commit.Subject}")));

    private Task CopyGitCommitInfoAsync(VcsRepository repository, VcsCommit[] commits) =>
        RunGitFileQueryAsync(repository, UiText.Get("复制提交信息"), async token =>
        {
            var info = await VcsReader.GitCommitInfoAsync(repository, commits, token);
            await Dispatcher.InvokeAsync(() =>
            {
                if (!_closed)
                    Clipboard.SetText(info);
            });
        }, TimeSpan.FromSeconds(25));

    private bool HandleCommitShortcut(KeyEventArgs e)
    {
        if (!CommitList.IsKeyboardFocusWithin || RepositoryTabs.SelectedItem is not VcsRepository repository)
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
                var commits = rows.Select(row => row.Commit).ToArray();
                if (repository.Kind == RepositoryKind.Svn)
                    CopySvnRevisionInfo(commits);
                else
                    _ = CopyGitCommitInfoAsync(repository, commits);
                break;
            case (Key.B, ModifierKeys.Control | ModifierKeys.Shift) when repository.Kind == RepositoryKind.Git && rows is [var branch]:
                _ = RunGitActionAsync(GitAction.NewBranch, UiText.Get("新建分支"), targetRepository: repository, targetCommit: branch.Commit);
                break;
            case (Key.G, ModifierKeys.Control | ModifierKeys.Shift) when repository.Kind == RepositoryKind.Git && rows is [var tag]:
                _ = RunGitActionAsync(GitAction.NewTag, UiText.Get("新建标签"), targetRepository: repository, targetCommit: tag.Commit);
                break;
            default:
                return false;
        }
        e.Handled = true;
        return true;
    }
}
