using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private void AttachBranchMenu(TreeViewItem leaf, VcsRepository repository, VcsReference reference)
    {
        var isRemote = reference.Group == "远端分支";
        var menu = new ContextMenu { PlacementTarget = leaf, Style = (Style)FindResource("BranchMenu") };
        System.Windows.Automation.AutomationProperties.SetName(menu, UiText.Format("{0} 分支操作", reference.Label));
        leaf.ContextMenu = menu;
        leaf.ContextMenuOpening += (_, e) =>
        {
            if (!RepositoryMenuState.Ready || !Equals(RepositoryTabs.SelectedItem, repository))
            {
                e.Handled = true;
                return;
            }

            menu.Items.Clear();
            PopulateBranchMenu(menu, repository, reference);
        };

        leaf.PreviewMouseDown += async (_, e) =>
        {
            if (_closed || _updating || !RepositoryMenuState.Ready || !Equals(RepositoryTabs.SelectedItem, repository))
                return;

            // TreeView raises SelectedItemChanged only when moving to a different branch.
            if (leaf.IsSelected && IsRowClick(leaf, e, 1))
            {
                LocateBranch(reference.Name, reference.Target);
                return;
            }
            if (!IsRowDoubleClick(leaf, e) || !CanCheckoutBranch(reference))
                return;

            e.Handled = true;
            await RunGitActionAsync(isRemote ? GitAction.TrackBranch : GitAction.SwitchBranch,
                UiText.Get(isRemote ? "检出并跟踪…" : "检出…").TrimEnd('…'), reference, repository);
        };

        leaf.PreviewKeyDown += async (_, e) =>
        {
            if (!RepositoryMenuState.Ready || !Equals(RepositoryTabs.SelectedItem, repository))
                return;
            var modifiers = Keyboard.Modifiers;
            if (e.Key == Key.C && modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                CopyContextText(reference.Label);
                return;
            }
            var (action, title) = (e.Key, modifiers) switch
            {
                (Key.F2, ModifierKeys.None) when !isRemote => (GitAction.RenameBranch, UiText.Get("重命名分支")),
                (Key.Delete, ModifierKeys.None) when !isRemote && !reference.Current && reference.WorktreePath.Length == 0 =>
                    (GitAction.DeleteBranch, UiText.Get("删除分支")),
                (Key.B, ModifierKeys.Control | ModifierKeys.Shift) => (GitAction.NewBranch, UiText.Get("新建分支")),
                (Key.G, ModifierKeys.Control | ModifierKeys.Shift) => (GitAction.NewTag, UiText.Get("新建标签")),
                _ => (default, "")
            };
            if (title.Length == 0)
                return;
            e.Handled = true;
            await RunGitActionAsync(action, title, reference, repository);
        };
    }

    private void PopulateBranchMenu(ItemsControl menu, VcsRepository repository, VcsReference reference)
    {
        if (reference.Group == "远端分支")
            PopulateRemoteMenu();
        else
            PopulateLocalMenu();
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "BranchContextCopyName", UiText.Get("复制分支名称"), () => CopyContextText(reference.Label), shortcut: "Ctrl+C");

        void PopulateLocalMenu()
        {
            var upstream = reference.Upstream.StartsWith("refs/remotes/", StringComparison.Ordinal)
                ? reference.Upstream["refs/remotes/".Length..] : reference.Upstream;
            var tracksRemote = reference.UpstreamRemote.Length > 0 && reference.UpstreamRemote != ".";
            var canFastForward = reference.Current && upstream.Length > 0
                && _references.Any(item => item.Name == reference.Upstream && item.Target != reference.Target);
            var canDelete = !reference.Current && reference.WorktreePath.Length == 0;
            var remote = tracksRemote ? $"「{reference.UpstreamRemote}」" : UiText.Get("远端");

            Add(menu, GitAction.SwitchBranch, UiText.Get("检出…"), CanCheckoutBranch(reference));
            Add(menu, GitAction.CheckoutWorktree, UiText.Get("检出为工作树…"));
            menu.Items.Add(new Separator());
            Add(menu, GitAction.FastForwardBranch, upstream.Length > 0 ? UiText.Format("快进到「{0}」…", upstream) : UiText.Get("快进到上游…"), canFastForward);
            Add(menu, GitAction.Pull, tracksRemote && upstream.Length > 0 ? UiText.Format("拉取「{0}」…", upstream) : UiText.Get("拉取…"), reference.Current);
            Add(menu, GitAction.Push, UiText.Format("推送到{0}…", remote));
            Add(menu, GitAction.CreatePullRequest, UiText.Format("在{0}创建 Pull Request…", remote));
            menu.Items.Add(new Separator());
            Add(menu, GitAction.NewBranch, UiText.Get("新建分支…"), shortcut: "Ctrl+Shift+B");
            Add(menu, GitAction.NewTag, UiText.Get("新建标签…"), shortcut: "Ctrl+Shift+G");
            var tracking = new MenuItem { Header = UiText.Get("跟踪") };
            Add(tracking, GitAction.SetBranchUpstream, UiText.Get("设置上游…"),
                _references.Any(item => item.Name.StartsWith("refs/remotes/", StringComparison.Ordinal)));
            Add(tracking, GitAction.UnsetBranchUpstream, UiText.Get("停止跟踪…"), upstream.Length > 0);
            menu.Items.Add(tracking);
            Add(menu, GitAction.RenameBranch, UiText.Get("重命名…"), shortcut: "F2");
            Add(menu, GitAction.DeleteBranch, UiText.Get("删除…"), canDelete, "Delete");
        }

        void PopulateRemoteMenu()
        {
            var current = _references.FirstOrDefault(item => item.Group == "本地分支" && item.Current);
            Add(menu, GitAction.TrackBranch, UiText.Get("检出并跟踪…"));
            Add(menu, GitAction.CheckoutWorktree, UiText.Get("检出为工作树…"));
            menu.Items.Add(new Separator());
            Add(menu, GitAction.FastForwardBranch, UiText.Get("快进当前分支…"), current is not null && current.Target != reference.Target);
            Add(menu, GitAction.Pull, UiText.Get("拉取到当前分支…"), current is not null);
            Add(menu, GitAction.Push, UiText.Get("推送到此远端分支…"));
            Add(menu, GitAction.Merge, UiText.Get("合并到当前分支…"), current is not null);
            Add(menu, GitAction.Rebase, UiText.Get("将当前分支变基到此处…"), current is not null);
            Add(menu, GitAction.CreatePullRequest, UiText.Get("创建 Pull Request…"));
            menu.Items.Add(new Separator());
            Add(menu, GitAction.NewBranch, UiText.Get("新建分支…"), shortcut: "Ctrl+Shift+B");
            Add(menu, GitAction.NewTag, UiText.Get("新建标签…"), shortcut: "Ctrl+Shift+G");
            Add(menu, GitAction.TrackRemoteUpstream, UiText.Get("设为当前分支的上游…"), current is not null);
            Add(menu, GitAction.DeleteRemoteBranch, UiText.Get("删除远端分支…"));
        }

        void Add(ItemsControl parent, GitAction action, string title, bool enabled = true, string shortcut = "")
        {
            var item = new MenuItem { Header = title, IsEnabled = enabled, InputGestureText = shortcut };
            item.Click += async (_, _) => await RunGitActionAsync(action, title.TrimEnd('…'), reference, repository);
            parent.Items.Add(item);
        }
    }

    private static bool CanCheckoutBranch(VcsReference reference) =>
        reference.Group == "远端分支" || (!reference.Current && reference.WorktreePath.Length == 0);
}
