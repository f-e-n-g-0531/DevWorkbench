using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private void AttachStashMenu(TreeViewItem leaf, VcsRepository repository, VcsReference stash)
    {
        var menu = new ContextMenu { PlacementTarget = leaf, Style = (Style)FindResource("BranchMenu") };
        System.Windows.Automation.AutomationProperties.SetName(menu, UiText.Format("{0} 贮藏操作", stash.Name));
        leaf.ContextMenu = menu;
        leaf.ContextMenuOpening += (_, e) =>
        {
            if (!RepositoryMenuState.Ready || !Equals(RepositoryTabs.SelectedItem, repository))
            {
                e.Handled = true;
                return;
            }

            menu.Items.Clear();
            PopulateStashMenu(menu, repository, stash);
        };

        leaf.PreviewKeyDown += async (_, e) =>
        {
            if (!RepositoryMenuState.Ready || !Equals(RepositoryTabs.SelectedItem, repository))
                return;
            var action = e.Key switch
            {
                Key.F2 when Keyboard.Modifiers == ModifierKeys.None => GitAction.RenameStash,
                Key.Delete when Keyboard.Modifiers == ModifierKeys.None => GitAction.DropStash,
                _ => (GitAction?)null
            };
            if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
            {
                e.Handled = true;
                CopyContextText(stash.Name);
                return;
            }
            if (action is not { } selected)
                return;
            e.Handled = true;
            await RunGitActionAsync(selected, UiText.Get(selected == GitAction.RenameStash ? "重命名贮藏" : "删除贮藏"), stash, repository);
        };
    }

    private void PopulateStashMenu(ItemsControl menu, VcsRepository repository, VcsReference stash)
    {
        var ready = RepositoryMenuState.Ready && stash.Target is not null;
        AddAction(GitAction.ApplyStash, "应用贮藏…", "StashContextApply");
        AddAction(GitAction.PopStash, "弹出贮藏…", "StashContextPop");
        menu.Items.Add(new Separator());
        AddAction(GitAction.RenameStash, "重命名贮藏…", "StashContextRename", "F2");
        AddMenuItem(menu, "StashContextSavePatch", UiText.Get("贮藏另存为补丁…"),
            async () => await SaveGitPatchAsync(repository, UiText.Get("保存贮藏补丁"), stash.Name + ".patch",
                (output, token) => VcsReader.ExportGitStashPatchAsync(repository,
                    new GitChoice(stash.Name, stash.Label, stash.Target), output, token)), ready);
        menu.Items.Add(new Separator());
        AddAction(GitAction.DropStash, "删除贮藏…", "StashContextDrop", "Delete");
        menu.Items.Add(new Separator());
        AddMenuItem(menu, "StashContextCopyName", UiText.Get("复制贮藏名称"), () => CopyContextText(stash.Name), shortcut: "Ctrl+C");
        AddMenuItem(menu, "StashContextCopySha", UiText.Get("复制贮藏 SHA"), () => CopyContextText(stash.Target ?? ""), stash.Target is not null);

        void AddAction(GitAction action, string label, string id, string shortcut = "") =>
            AddMenuItem(menu, id, UiText.Get(label),
                async () => await RunGitActionAsync(action, UiText.Get(label.TrimEnd('…')), stash, repository), ready, shortcut);
    }
}
