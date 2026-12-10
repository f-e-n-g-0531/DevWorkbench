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
        System.Windows.Automation.AutomationProperties.SetName(menu, $"{reference.Label} 分支操作");
        leaf.ContextMenu = menu;
        leaf.ContextMenuOpening += (_, e) =>
        {
            if (!RepositoryMenuState.Ready || !Equals(RepositoryTabs.SelectedItem, repository))
            {
                e.Handled = true;
                return;
            }

            menu.Items.Clear();
            if (isRemote)
                PopulateRemoteMenu();
            else
                PopulateLocalMenu();
            menu.Items.Add(new Separator());
            var copy = new MenuItem { Header = "复制分支名称", InputGestureText = "Ctrl+C" };
            copy.Click += (_, _) => CopyContextText(reference.Label);
            menu.Items.Add(copy);
        };

        void PopulateLocalMenu()
        {
            var upstream = reference.Upstream.StartsWith("refs/remotes/", StringComparison.Ordinal)
                ? reference.Upstream["refs/remotes/".Length..] : reference.Upstream;
            var tracksRemote = reference.UpstreamRemote.Length > 0 && reference.UpstreamRemote != ".";
            var canFastForward = reference.Current && upstream.Length > 0
                && _references.Any(item => item.Name == reference.Upstream && item.Target != reference.Target);
            var canDelete = !reference.Current && reference.WorktreePath.Length == 0;
            var remote = tracksRemote ? $"「{reference.UpstreamRemote}」" : "远端";

            Add(menu, GitAction.SwitchBranch, "检出…", !reference.Current && reference.WorktreePath.Length == 0);
            Add(menu, GitAction.CheckoutWorktree, "检出为工作树…");
            menu.Items.Add(new Separator());
            Add(menu, GitAction.FastForwardBranch, upstream.Length > 0 ? $"快进到「{upstream}」…" : "快进到上游…", canFastForward);
            Add(menu, GitAction.Pull, tracksRemote && upstream.Length > 0 ? $"拉取「{upstream}」…" : "拉取…", reference.Current);
            Add(menu, GitAction.Push, $"推送到{remote}…");
            Add(menu, GitAction.CreatePullRequest, $"在{remote}创建 Pull Request…");
            menu.Items.Add(new Separator());
            Add(menu, GitAction.NewBranch, "新建分支…", shortcut: "Ctrl+Shift+B");
            Add(menu, GitAction.NewTag, "新建标签…", shortcut: "Ctrl+Shift+G");
            var tracking = new MenuItem { Header = "跟踪" };
            Add(tracking, GitAction.SetBranchUpstream, "设置上游…",
                _references.Any(item => item.Name.StartsWith("refs/remotes/", StringComparison.Ordinal)));
            Add(tracking, GitAction.UnsetBranchUpstream, "停止跟踪…", upstream.Length > 0);
            menu.Items.Add(tracking);
            Add(menu, GitAction.RenameBranch, "重命名…", shortcut: "F2");
            Add(menu, GitAction.DeleteBranch, "删除…", canDelete, "Delete");
        }

        void PopulateRemoteMenu()
        {
            var current = _references.FirstOrDefault(item => item.Group == "本地分支" && item.Current);
            Add(menu, GitAction.TrackBranch, "检出并跟踪…");
            Add(menu, GitAction.CheckoutWorktree, "检出为工作树…");
            menu.Items.Add(new Separator());
            Add(menu, GitAction.FastForwardBranch, "快进当前分支…", current is not null && current.Target != reference.Target);
            Add(menu, GitAction.Pull, "拉取到当前分支…", current is not null);
            Add(menu, GitAction.Push, "推送到此远端分支…");
            Add(menu, GitAction.Merge, "合并到当前分支…", current is not null);
            Add(menu, GitAction.Rebase, "将当前分支变基到此处…", current is not null);
            Add(menu, GitAction.CreatePullRequest, "创建 Pull Request…");
            menu.Items.Add(new Separator());
            Add(menu, GitAction.NewBranch, "新建分支…", shortcut: "Ctrl+Shift+B");
            Add(menu, GitAction.NewTag, "新建标签…", shortcut: "Ctrl+Shift+G");
            Add(menu, GitAction.TrackRemoteUpstream, "设为当前分支的上游…", current is not null);
            Add(menu, GitAction.DeleteRemoteBranch, "删除远端分支…");
        }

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
                (Key.F2, ModifierKeys.None) when !isRemote => (GitAction.RenameBranch, "重命名分支"),
                (Key.Delete, ModifierKeys.None) when !isRemote && !reference.Current && reference.WorktreePath.Length == 0 =>
                    (GitAction.DeleteBranch, "删除分支"),
                (Key.B, ModifierKeys.Control | ModifierKeys.Shift) => (GitAction.NewBranch, "新建分支"),
                (Key.G, ModifierKeys.Control | ModifierKeys.Shift) => (GitAction.NewTag, "新建标签"),
                _ => (default, "")
            };
            if (title.Length == 0)
                return;
            e.Handled = true;
            await RunGitActionAsync(action, title, reference, repository);
        };

        void Add(ItemsControl parent, GitAction action, string title, bool enabled = true, string shortcut = "")
        {
            var item = new MenuItem { Header = title, IsEnabled = enabled, InputGestureText = shortcut };
            item.Click += async (_, _) => await RunGitActionAsync(action, title.TrimEnd('…'), reference, repository);
            parent.Items.Add(item);
        }
    }
}
