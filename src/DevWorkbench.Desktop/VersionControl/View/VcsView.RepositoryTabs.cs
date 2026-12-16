using System.ComponentModel;
using System.Diagnostics;
using System.IO;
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
}
