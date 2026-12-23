using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private readonly HashSet<(string Path, bool Staged)> _collapsedFolders = new();
    private VcsChange[] _latestFiles = [];
    private ChangeTree _fileTree = new([]);
    private CancellationTokenSource? _fileProjectionRequest;
    private long _fileProjectionVersion;
    private const int BackgroundProjectionThreshold = 3000;
    private readonly DispatcherTimer _fileFilterTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(150)
    };

    private void ChangeFileFilter(object sender, TextChangedEventArgs e)
    {
        _ = _fileProjectionRequest?.CancelAsync();
        _fileProjectionVersion++;
        _fileFilterTimer.Stop();
        if (_latestFiles.Length == 0)
            return;
        _fileFilterTimer.Start();
    }

    private void ApplyPendingFileFilter(object? sender, EventArgs e)
    {
        _fileFilterTimer.Stop();
        ShowFiles(_latestFiles, preserveSelection: true);
        UpdateWriteControls();
    }

    private VcsChange[] SetFiles(VcsChange[] files)
    {
        _latestFiles = files;
        _ = _fileProjectionRequest?.CancelAsync();
        _fileProjectionVersion++;
        if (!ReferenceEquals(_fileTree.Files, files))
            _fileTree = new ChangeTree(files);
        _fileFilterTimer.Stop();
        var rows = _fileTree.Project(FileFilter.Text, _collapsedFolders);
        ApplyFileProjection(rows);
        return rows.Matches;
    }

    private void ApplyFileProjection(ChangeTreeProjection rows, bool refresh = false)
    {
        _updating = true;
        ApplyRows(ChangedFiles, rows.Working);
        ApplyRows(StagedFiles, rows.Staged);
        _updating = false;

        void ApplyRows(ListBox list, object[] items)
        {
            if (refresh && list.ItemsSource is object[] current && current.SequenceEqual(items))
                return;
            var scroll = refresh ? FindFileScroll(list) : null;
            var offset = scroll?.VerticalOffset ?? 0;
            list.ItemsSource = items;
            if (offset > 0 && items.Length > 0)
                scroll!.ScrollToVerticalOffset(offset);
        }
    }

    private static ScrollViewer? FindFileScroll(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if ((child as ScrollViewer ?? FindFileScroll(child)) is { } scroll)
                return scroll;
        }
        return null;
    }

    private async void ShowFiles(VcsChange[] files, bool preserveSelection = false, bool refreshPreview = false)
    {
        _fileFilterTimer.Stop();
        _latestFiles = files;
        var requestVersion = ++_fileProjectionVersion;
        _ = _fileProjectionRequest?.CancelAsync();
        var token = CancellationToken.None;
        CancellationTokenSource? request = null;
        var existingTree = ReferenceEquals(_fileTree.Files, files) ? _fileTree : null;
        var query = FileFilter.Text;
        var collapsed = new HashSet<(string Path, bool Staged)>(_collapsedFolders);
        ChangeTreeProjection projection;

        if (files.Length >= BackgroundProjectionThreshold)
        {
            request = _fileProjectionRequest = new CancellationTokenSource();
            token = request.Token;
            try
            {
                var result = await Task.Run(() =>
                {
                    token.ThrowIfCancellationRequested();
                    var tree = existingTree ?? new ChangeTree(files);
                    return (Tree: tree, Projection: tree.Project(query, collapsed, token));
                }, token);
                if (_closed || token.IsCancellationRequested || requestVersion != _fileProjectionVersion
                    || query != FileFilter.Text || !collapsed.SetEquals(_collapsedFolders))
                    return;
                _fileTree = result.Tree;
                projection = result.Projection;
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                if (ReferenceEquals(_fileProjectionRequest, request))
                    _fileProjectionRequest = null;
                request.Dispose();
            }
        }
        else
        {
            if (!ReferenceEquals(_fileTree.Files, files))
                _fileTree = new ChangeTree(files);
            projection = _fileTree.Project(query, collapsed);
        }

        ApplyShownFiles(projection, preserveSelection, refreshPreview);
        UpdateWriteControls();
    }

    private void ApplyShownFiles(ChangeTreeProjection rows, bool preserveSelection, bool refreshPreview)
    {
        var files = rows.Matches;
        var selected = preserveSelection
            ? ChangedFiles.SelectedItems.OfType<VcsChange>().Concat(StagedFiles.SelectedItems.OfType<VcsChange>()).ToArray()
            : [];
        var preview = _previewFile;
        ApplyFileProjection(rows, refreshPreview);
        bool IsVisible(VcsChange file) => file.Area == ChangeArea.Staged
            ? rows.Staged.Contains(file) : rows.Working.Contains(file);
        _updating = true;
        // Preserve the few selected rows without copying the entire visible tree to a HashSet.
        if (ChangedFiles.SelectedItems.Count == 0 && StagedFiles.SelectedItems.Count == 0)
        {
            foreach (var file in selected)
                if (IsVisible(file))
                    FilesList(file).SelectedItems.Add(file);
        }
        if (preserveSelection && preview is not null && FilesList(preview).SelectedItems.Contains(preview))
        {
            _updating = false;
            if (refreshPreview)
                LoadFile(keepPreview: true);
            return;
        }
        var matchingPreview = preserveSelection && preview is not null
            ? files.FirstOrDefault(file => file.Path == preview.Path && file.Area == preview.Area
                && file.SourceCommit?.Id == preview.SourceCommit?.Id && IsVisible(file))
            : null;
        var retained = ChangedFiles.SelectedItems.OfType<VcsChange>().FirstOrDefault()
            ?? StagedFiles.SelectedItems.OfType<VcsChange>().FirstOrDefault();
        _previewFile = matchingPreview ?? retained ?? files.FirstOrDefault(file => _rememberedFile is { } remembered && file.Path == remembered.Path
            && file.SourceCommit?.Id == remembered.SourceCommit?.Id
            && file.Area == remembered.Area) ?? files.FirstOrDefault(file => file.Path == _rememberedFile?.Path)
            ?? files.FirstOrDefault();
        if (_previewFile is not null && !IsVisible(_previewFile))
            _previewFile = rows.Working.OfType<VcsChange>().FirstOrDefault() ?? rows.Staged.OfType<VcsChange>().FirstOrDefault();
        var moved = refreshPreview && preview is not null && _previewFile is { } next
            && preview.Area != ChangeArea.History && next.Area != ChangeArea.History
            && preview.Path == next.Path && preview.Area != next.Area;
        if (_diffFocused && !moved && (preview?.Path != _previewFile?.Path || preview?.Area != _previewFile?.Area))
            SetDiffFocus(false);
        if (matchingPreview is not null && !FilesList(matchingPreview).SelectedItems.Contains(matchingPreview))
            FilesList(matchingPreview).SelectedItems.Add(matchingPreview);
        else if (_previewFile is not null && retained is null)
            FilesList(_previewFile).SelectedItem = _previewFile;
        _updating = false;
        if (moved && _previewFile is { } destination)
            FilesList(destination).ScrollIntoView(destination);
        LoadFile(keepPreview: refreshPreview && (matchingPreview is not null || moved), moved: moved);
    }

    private void SelectFile(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || sender is not ListBox list)
            return;
        if (e.AddedItems.Count > 0)
        {
            _updating = true;
            (ReferenceEquals(list, StagedFiles) ? ChangedFiles : StagedFiles).UnselectAll();
            _updating = false;
        }
        _previewFile = e.AddedItems.OfType<VcsChange>().LastOrDefault() ?? list.SelectedItem as VcsChange;
        LoadFile();
        UpdateWriteControls();
    }

    private ListBox FilesList(VcsChange file) => file.Area == ChangeArea.Staged ? StagedFiles : ChangedFiles;

    private void ToggleChangeFolder(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ChangeFolder folder })
            return;
        if (!_collapsedFolders.Add((folder.Path, folder.Staged)))
            _collapsedFolders.Remove((folder.Path, folder.Staged));
        ShowFiles(_latestFiles, preserveSelection: true);
        UpdateWriteControls();
    }

    private void OpenSummaryFile(VcsChange file)
    {
        var slash = file.Path.LastIndexOf('/');
        while (slash >= 0)
        {
            _collapsedFolders.Remove((file.Path[..(slash + 1)], false));
            slash = slash == 0 ? -1 : file.Path.LastIndexOf('/', slash - 1);
        }
        FileFilter.Clear();
        if (!ChangedFiles.Items.Contains(file))
            ShowFiles(_latestFiles);
        ChangeDetails.IsChecked = true;
        ChangedFiles.SelectedItem = file;
    }
}
