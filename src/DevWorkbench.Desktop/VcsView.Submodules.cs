using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record SidebarSubmodule(string Path, bool CanOpen)
{
    internal const string GroupName = "子模块";
    public string Group => GroupName;
}

public partial class VcsView
{
    private static async Task<SidebarSubmodule[]> ReadSidebarSubmodulesAsync(VcsRepository repository, CancellationToken token)
    {
        try
        {
            var modules = await VcsReader.GitSubmodulesAsync(repository, token).ConfigureAwait(false);
            return modules.Select(module => new SidebarSubmodule(module.Value,
                    VcsReader.FindSubmoduleDirectory(repository.Path, module.Value) is not null))
                .OrderBy(module => module.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            // A failed submodule read must not prevent the rest of the repository from loading.
            return [];
        }
    }

    private void AddSidebarSubmodules(VcsRepository repository, string filter)
    {
        var modules = _sidebarSubmodules.Where(module => module.Path.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (modules.Length == 0)
            return;
        var filtering = filter.Length > 0;
        var group = AddFolder(ReferenceList.Items, repository, SidebarSubmodule.GroupName, "",
            UiText.Get(SidebarSubmodule.GroupName), filtering);
        var folders = new Dictionary<string, TreeViewItem>(StringComparer.Ordinal);
        foreach (var module in modules)
        {
            var parts = module.Path.Split('/');
            var parent = group;
            var path = "";
            foreach (var part in parts[..^1])
            {
                path += part + "/";
                if (!folders.TryGetValue(path, out var folder))
                {
                    folder = AddFolder(parent.Items, repository, SidebarSubmodule.GroupName, path, part, filtering, sortByName: true);
                    folders.Add(path, folder);
                }
                parent = folder;
            }
            var leaf = new TreeViewItem
            {
                Header = parts[^1],
                Tag = module,
                ToolTip = module.CanOpen ? module.Path : $"{module.Path}\n{UiText.Get("未初始化")}"
            };
            leaf.SetResourceReference(StyleProperty, "ReferenceRow");
            System.Windows.Automation.AutomationProperties.SetName(leaf,
                module.CanOpen ? module.Path : UiText.Format("{0}（未初始化）", module.Path));
            parent.Items.Add(leaf);
            AttachSubmoduleMenu(leaf, repository, module);
        }
    }

    private void AttachSubmoduleMenu(TreeViewItem leaf, VcsRepository repository, SidebarSubmodule module)
    {
        var menu = new ContextMenu { PlacementTarget = leaf, Style = (Style)FindResource("BranchMenu") };
        leaf.ContextMenu = menu;
        leaf.ContextMenuOpening += (_, e) => e.Handled = !IsCurrent();
        leaf.MouseDoubleClick += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && module.CanOpen && IsCurrent())
            {
                e.Handled = true;
                OpenSubmodule(repository, module.Path);
            }
        };
        leaf.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter && module.CanOpen && IsCurrent())
            {
                e.Handled = true;
                OpenSubmodule(repository, module.Path);
            }
        };

        var open = new MenuItem { Header = UiText.Get("打开子模块仓库"), IsEnabled = module.CanOpen };
        open.Click += (_, _) =>
        {
            if (IsCurrent())
                OpenSubmodule(repository, module.Path);
        };
        menu.Items.Add(open);
        AddAction(GitAction.UpdateSubmodule, "初始化或更新子模块…");
        AddAction(GitAction.SyncSubmodule, "同步子模块地址…");
        menu.Items.Add(new Separator());
        var copy = new MenuItem { Header = UiText.Get("复制相对路径") };
        copy.Click += (_, _) => CopyContextText(module.Path);
        menu.Items.Add(copy);

        bool IsCurrent() => !_closed && RepositoryMenuState.Ready && Equals(RepositoryTabs.SelectedItem, repository);

        void AddAction(GitAction action, string label)
        {
            var title = UiText.Get(label);
            var item = new MenuItem { Header = title };
            item.Click += async (_, _) => await RunGitActionAsync(action, title.TrimEnd('…'),
                targetRepository: repository, submodulePath: module.Path);
            menu.Items.Add(item);
        }
    }

    internal async void ShowGitSubmodules()
    {
        if (_closed || !RepositoryMenuState.Ready
            || RepositoryTabs.SelectedItem is not VcsRepository { Kind: RepositoryKind.Git } parent)
            return;

        var workspace = _workspace?.Id;
        var title = UiText.Get("子模块");
        _openingGitAction = true;
        NotifyRepositoryMenuChanged();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var modules = await VcsReader.ReadSubmodulesAsync(parent, timeout.Token);
            if (!IsCurrent())
                return;
            var dialog = new GitSubmodulesWindow(parent, modules) { Owner = Window.GetWindow(this) };
            if (dialog.ShowDialog() == true && dialog.Selected is { } selected && IsCurrent())
                OpenSubmodule(parent, selected.Path);
        }
        catch (OperationCanceledException)
        {
            if (IsCurrent())
                RepositoryStatus.Text = UiText.Get("读取 Git 仓库状态超时。");
            RecordOperation(parent, title, UiText.Get("读取 Git 仓库状态超时。"), VcsOperationResult.TimedOut);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception)
        {
            if (IsCurrent())
                RepositoryStatus.Text = error.Message;
            RecordOperation(parent, title, error.Message, VcsOperationResult.Failed);
        }
        finally
        {
            _openingGitAction = false;
            NotifyRepositoryMenuChanged();
        }

        bool IsCurrent() => !_closed && workspace == _workspace?.Id && Equals(RepositoryTabs.SelectedItem, parent);
    }

    private void OpenSubmodule(VcsRepository parent, string relative)
    {
        if (_workspace is not { } workspace)
            return;
        if (VcsReader.FindSubmoduleDirectory(parent.Path, relative) is not { } path)
        {
            RepositoryStatus.Text = UiText.Get("子模块尚未检出，请先初始化或更新。");
            return;
        }

        var tabs = (VcsRepository[])RepositoryTabs.ItemsSource;
        var child = tabs.FirstOrDefault(repository => repository.Kind == RepositoryKind.Git
            && string.Equals(repository.Path, path, StringComparison.OrdinalIgnoreCase));
        if (child is null)
        {
            child = new(path, RepositoryKind.Git) { Session = _session };
            SetRepositories([.. tabs, child], parent);
        }
        try
        {
            _session?.RememberOpenedSubmodule(workspace.Id, path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ToolTip = UiText.Format("无法保存已打开的子模块。{0}", error.Message);
        }
        RepositoryTabs.SelectedItem = child;
    }

    private static async Task<VcsRepository[]> DiscoverWithSubmodulesAsync(string root, int maxDepth,
        string[] openedSubmodules, VcsRepository[] openTabs, string? saved, CancellationToken token)
    {
        var discovered = VcsReader.Discover(root, maxDepth, token);
        var paths = openedSubmodules.Concat(openTabs.Where(repository => repository.Kind == RepositoryKind.Git)
            .Select(repository => repository.Path));
        const string gitKeyPrefix = "Git\n";
        if (saved?.StartsWith(gitKeyPrefix, StringComparison.Ordinal) == true)
            paths = paths.Append(saved[gitKeyPrefix.Length..]);

        var result = new List<VcsRepository>(discovered);
        var seen = discovered.Where(repository => repository.Kind == RepositoryKind.Git)
            .Select(repository => repository.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var path in paths)
        {
            token.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(path) || !Path.IsPathFullyQualified(path)
                || path.IndexOfAny(Path.GetInvalidPathChars()) >= 0 || seen.Contains(path))
                continue;
            var relative = Path.GetRelativePath(root, path);
            if (VcsReader.FindSubmoduleDirectory(root, relative) is not { } resolved || !seen.Add(resolved))
                continue;
            var candidate = new VcsRepository(resolved, RepositoryKind.Git);
            if (await VcsReader.IsGitSubmoduleAsync(candidate, token))
                result.Add(candidate);
        }
        return result.ToArray();
    }
}
