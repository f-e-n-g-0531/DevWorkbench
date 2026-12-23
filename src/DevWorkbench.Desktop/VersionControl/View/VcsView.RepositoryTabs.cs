using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Xml;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private static readonly TimeSpan RepositoryTabRefreshInterval = TimeSpan.FromMinutes(1);
    private readonly HashSet<VcsRepository> _repositoriesWithChanges = [];
    private CancellationTokenSource? _repositoryTabStatusRequest;
    private long? _lastRepositoryTabRefresh;
    private int _repositorySelectionVersion;
    private Dictionary<string, RepositoryTabUsage> _repositoryTabUsage = new();

    private void SetUpRepositoryTabStatus()
    {
        RepositoryTabs.ItemContainerGenerator.StatusChanged += (_, _) =>
        {
            if (RepositoryTabs.ItemContainerGenerator.Status != GeneratorStatus.ContainersGenerated)
                return;
            foreach (VcsRepository repository in RepositoryTabs.Items)
                UpdateRepositoryTabIndicator(repository);
        };
    }

    private void SetRepositoryTabStatus(VcsRepository repository, bool hasChanges)
    {
        if (hasChanges ? _repositoriesWithChanges.Add(repository) : _repositoriesWithChanges.Remove(repository))
            UpdateRepositoryTabIndicator(repository);
    }

    private void UpdateRepositoryTabIndicator(VcsRepository repository)
    {
        if (RepositoryTabs.ItemContainerGenerator.ContainerFromItem(repository) is not ListBoxItem tab)
            return;
        var hasChanges = _repositoriesWithChanges.Contains(repository);
        tab.Tag = hasChanges;
        AutomationProperties.SetHelpText(tab, hasChanges ? UiText.Get("有未提交的变更") : "");
    }

    private async void RefreshOtherRepositoryTabs(bool restart = false, bool force = false)
    {
        if (restart)
        {
            _ = _repositoryTabStatusRequest?.CancelAsync();
            _repositoryTabStatusRequest = null;
            _lastRepositoryTabRefresh = null;
        }
        if (_closed || RepositoryTabs.ItemsSource is not VcsRepository[] { Length: > 1 } repositories)
            return;
        if (_repositoryTabStatusRequest is not null || (!force && _lastRepositoryTabRefresh is { } last
            && Stopwatch.GetElapsedTime(last) < RepositoryTabRefreshInterval))
            return;

        var selected = RepositoryTabs.SelectedItem as VcsRepository;
        using var request = new CancellationTokenSource();
        _repositoryTabStatusRequest = request;
        try
        {
            foreach (var repository in repositories)
            {
                if (request.IsCancellationRequested)
                    break;
                if (repository == selected || Equals(repository, RepositoryTabs.SelectedItem))
                    continue;

                var selectionVersion = _repositorySelectionVersion;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(request.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    var hasChanges = await Task.Run(() => VcsReader.HasWorkingChangesAsync(repository, timeout.Token), timeout.Token);
                    if (ReferenceEquals(_repositoryTabStatusRequest, request) && !timeout.IsCancellationRequested
                        && selectionVersion == _repositorySelectionVersion)
                        SetRepositoryTabStatus(repository, hasChanges);
                }
                catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException
                    or UnauthorizedAccessException or Win32Exception or XmlException)
                {
                    // A failed read leaves the last known indicator in place.
                }
            }
        }
        finally
        {
            if (ReferenceEquals(_repositoryTabStatusRequest, request))
            {
                _repositoryTabStatusRequest = null;
                _lastRepositoryTabRefresh = Stopwatch.GetTimestamp();
            }
        }
    }

    private VcsRepository[] _discoveryOrder = [];

    private void SelectRepositorySort(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || _workspace is not { } workspace || RepositorySort.SelectedItem is not ComboBoxItem { Tag: string sort })
            return;
        try { _preferences?.RememberRepositoryTabSort(workspace.Id, sort); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            RepositoryStatus.Text = error.Message;
        }
        _repositoryTabUsage = _preferences?.ReadRepositoryTabUsage(workspace.Id) ?? new();
        if (RepositoryTabs.ItemsSource is VcsRepository[] repositories)
            SetRepositories(repositories, RepositoryTabs.SelectedItem as VcsRepository);
    }

    private VcsRepository[] SortRepositories(VcsRepository[] repositories) =>
        ((RepositorySort.SelectedItem as ComboBoxItem)?.Tag as string) switch
        {
            "name-ascending" => [.. repositories.OrderBy(repository => repository.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(repository => repository.Path, StringComparer.OrdinalIgnoreCase)],
            "name-descending" => [.. repositories.OrderByDescending(repository => repository.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(repository => repository.Path, StringComparer.OrdinalIgnoreCase)],
            "recent-use" => [.. repositories.OrderByDescending(repository => UsageFor(repository)?.LastUsed ?? DateTimeOffset.MinValue)
                .ThenBy(repository => repository.Name, StringComparer.OrdinalIgnoreCase)],
            "use-frequency" => [.. repositories.OrderByDescending(repository => UsageFor(repository)?.UseCount ?? 0)
                .ThenByDescending(repository => UsageFor(repository)?.LastUsed ?? DateTimeOffset.MinValue)
                .ThenBy(repository => repository.Name, StringComparer.OrdinalIgnoreCase)],
            _ => repositories
        };

    private RepositoryTabUsage? UsageFor(VcsRepository repository) =>
        _repositoryTabUsage.GetValueOrDefault(RepositoryKey(repository));

    private void SetRepositories(VcsRepository[] repositories, VcsRepository? selection = null)
    {
        if (!ReferenceEquals(RepositoryTabs.ItemsSource, repositories))
        {
            _discoveryOrder = repositories;
            VcsRepository.UpdateNames(repositories);
        }
        else repositories = _discoveryOrder;
        repositories = SortRepositories(repositories);
        if (!Equals(RepositoryTabs.SelectedItem, selection))
        {
            SetDiffFocus(false);
            ResetWorkingChangesIndicator();
        }
        _updating = true;
        var tabsChanged = RepositoryTabs.ItemsSource is not VcsRepository[] current || !current.SequenceEqual(repositories);
        if (tabsChanged)
        {
            _repositoriesWithChanges.IntersectWith(repositories);
            RepositoryTabs.ItemsSource = repositories;
        }
        RepositoryTabs.SelectedItem = selection;
        _updating = false;
        RepositoryBar.Visibility = repositories.Length > 0 && !_diffFocused ? Visibility.Visible : Visibility.Collapsed;
        WorkingView.IsEnabled = HistoryView.IsEnabled = selection is not null;
        Browser.Visibility = selection is null ? Visibility.Collapsed : Visibility.Visible;
        if (selection is null)
            ClearLists();
        UpdateWriteControls();
        RefreshOtherRepositoryTabs(restart: tabsChanged, force: true);
    }

    private void SelectRepository(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || _workspace is not { } workspace || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;
        _repositorySelectionVersion++;
        try
        {
            _repositoryTabUsage = _preferences?.RememberRepositoryTabUse(workspace.Id, RepositoryKey(repository)) ?? new();
            if ((RepositorySort.SelectedItem as ComboBoxItem)?.Tag as string is "recent-use" or "use-frequency"
                && RepositoryTabs.ItemsSource is VcsRepository[] repositories)
                SetRepositories(repositories, repository);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ToolTip = UiText.Format("无法保存仓库使用记录。{0}", error.Message);
        }
        ResetWorkingChangesIndicator();
        try
        {
            _preferences?.RememberRepository(workspace.Id, RepositoryKey(repository));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ToolTip = UiText.Format("无法保存仓库选择。{0}", error.Message);
        }
        _rememberedCommit = null;
        _rememberedFile = null;
        FileFilter.Clear();
        ResetHistoryScope();
        LoadRepository();
    }

    private static string RepositoryKey(VcsRepository repository) => $"{repository.Kind}\n{repository.Path}";
}
