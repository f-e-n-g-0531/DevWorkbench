using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DevWorkbench.Desktop;

internal sealed record ChangeFolder(string Path, string Name, int Indent, bool Expanded, bool Staged)
{
    public string Label => $"{(Expanded ? "▾" : "▸")}  {Name}";
}

public partial class VcsView
{
    private readonly HashSet<(string Path, bool Staged)> _collapsedFolders = new();
    private VcsChange[] _visibleScopeFiles = [];
    private VcsChange[] _changedFilesByPath = [];
    private VcsChange[] _stagedFilesByPath = [];
    private readonly DispatcherTimer _fileFilterTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(150)
    };

    private void ChangeFileFilter(object sender, TextChangedEventArgs e)
    {
        _fileFilterTimer.Stop();
        if (_visibleScopeFiles.Length == 0)
            return;
        _fileFilterTimer.Start();
    }

    private void ApplyPendingFileFilter(object? sender, EventArgs e)
    {
        _fileFilterTimer.Stop();
        ShowFiles(_visibleScopeFiles, preserveSelection: true);
        UpdateWriteControls();
    }

    private void SetFiles(VcsChange[] files)
    {
        SetFileSnapshot(files);
        ApplyFileFilter();
    }

    private void SetFileSnapshot(VcsChange[] files)
    {
        if (ReferenceEquals(_visibleScopeFiles, files))
            return;
        _visibleScopeFiles = files;
        var sorted = files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .ToLookup(file => file.Area == ChangeArea.Staged);
        _changedFilesByPath = sorted[false].ToArray();
        _stagedFilesByPath = sorted[true].ToArray();
    }

    private VcsChange[] ApplyFileFilter()
    {
        _fileFilterTimer.Stop();
        var text = FileFilter.Text;
        var filter = text.Trim();
        var files = filter.Length == 0 ? _visibleScopeFiles : _visibleScopeFiles
            .Where(Matches).ToArray();
        _updating = true;
        ChangedFiles.ItemsSource = BuildFileRows(Filter(_changedFilesByPath), staged: false, text.Length > 0);
        StagedFiles.ItemsSource = BuildFileRows(Filter(_stagedFilesByPath), staged: true, text.Length > 0);
        _updating = false;
        return files;

        IEnumerable<VcsChange> Filter(VcsChange[] snapshot) => filter.Length == 0 ? snapshot : snapshot.Where(Matches);

        bool Matches(VcsChange file) => file.Path.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || file.OldPath?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true;
    }

    private void ShowFiles(VcsChange[] files, bool preserveSelection = false, bool refreshPreview = false)
    {
        var selected = preserveSelection
            ? ChangedFiles.SelectedItems.OfType<VcsChange>().Concat(StagedFiles.SelectedItems.OfType<VcsChange>()).ToArray()
            : [];
        var preview = _previewFile;
        SetFileSnapshot(files);
        files = ApplyFileFilter();
        var visible = preserveSelection ? ChangedFiles.Items.OfType<VcsChange>()
            .Concat(StagedFiles.Items.OfType<VcsChange>()).ToHashSet() : null;
        _updating = true;
        foreach (var file in selected)
        {
            if (visible!.TryGetValue(file, out var current))
                FilesList(current).SelectedItems.Add(current);
        }
        if (preserveSelection && preview is not null && FilesList(preview).SelectedItems.Contains(preview))
        {
            _updating = false;
            if (refreshPreview)
                LoadFile(keepPreview: true);
            return;
        }
        var matchingPreview = visible is not null && preview is not null
            ? files.FirstOrDefault(file => file.Path == preview.Path && file.Area == preview.Area
                && visible.Contains(file))
            : null;
        var retained = ChangedFiles.SelectedItems.OfType<VcsChange>().FirstOrDefault()
            ?? StagedFiles.SelectedItems.OfType<VcsChange>().FirstOrDefault();
        _previewFile = matchingPreview ?? retained ?? files.FirstOrDefault(file => _rememberedFile is { } remembered && file.Path == remembered.Path
            && file.Area == remembered.Area) ?? files.FirstOrDefault(file => file.Path == _rememberedFile?.Path)
            ?? files.FirstOrDefault();
        if (_previewFile is not null && !FilesList(_previewFile).Items.Contains(_previewFile))
            _previewFile = ChangedFiles.Items.OfType<VcsChange>().FirstOrDefault() ?? StagedFiles.Items.OfType<VcsChange>().FirstOrDefault();
        if (_diffFocused && (preview?.Path != _previewFile?.Path || preview?.Area != _previewFile?.Area))
            SetDiffFocus(false);
        if (matchingPreview is not null && !FilesList(matchingPreview).SelectedItems.Contains(matchingPreview))
            FilesList(matchingPreview).SelectedItems.Add(matchingPreview);
        else if (_previewFile is not null && retained is null)
            FilesList(_previewFile).SelectedItem = _previewFile;
        _updating = false;
        LoadFile(keepPreview: refreshPreview && matchingPreview is not null);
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

    private object[] BuildFileRows(IEnumerable<VcsChange> files, bool staged, bool filtering)
    {
        var rows = new List<object>();
        AddChildren("", files, 0);
        return rows.ToArray();

        void AddChildren(string prefix, IEnumerable<VcsChange> items, int depth)
        {
            var entries = items.GroupBy(file =>
            {
                var path = file.Path.AsSpan().TrimEnd('/');
                var slash = path[prefix.Length..].IndexOf('/');
                return slash >= 0 ? file.Path[..(prefix.Length + slash + 1)] : "";
            }, StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (entry.Key.Length == 0)
                {
                    rows.AddRange(entry);
                    continue;
                }
                var expanded = filtering || !_collapsedFolders.Contains((entry.Key, staged));
                rows.Add(new ChangeFolder(entry.Key, entry.Key[prefix.Length..^1], Math.Min(depth, 16) * 13 + 4, expanded, staged));
                if (expanded)
                    AddChildren(entry.Key, entry, depth + 1);
            }
        }
    }

    private void ToggleChangeFolder(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ChangeFolder folder })
            return;
        if (!_collapsedFolders.Add((folder.Path, folder.Staged)))
            _collapsedFolders.Remove((folder.Path, folder.Staged));
        ShowFiles(_visibleScopeFiles, preserveSelection: true);
        UpdateWriteControls();
    }

    private void SelectSummaryFile(object sender, SelectionChangedEventArgs e)
    {
        if (CommitChangedFiles.SelectedItem is not VcsChange file)
            return;
        var slash = file.Path.LastIndexOf('/');
        while (slash >= 0)
        {
            _collapsedFolders.Remove((file.Path[..(slash + 1)], false));
            slash = slash == 0 ? -1 : file.Path.LastIndexOf('/', slash - 1);
        }
        FileFilter.Clear();
        if (!ChangedFiles.Items.Contains(file))
            ShowFiles(_visibleScopeFiles);
        ChangeDetails.IsChecked = true;
        ChangedFiles.SelectedItem = file;
    }
}
