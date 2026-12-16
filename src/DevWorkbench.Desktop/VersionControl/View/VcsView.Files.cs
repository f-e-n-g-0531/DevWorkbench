using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private readonly HashSet<(string Path, bool Staged)> _collapsedFolders = new();
    private ChangeTree _fileTree = new([]);
    private readonly DispatcherTimer _fileFilterTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(150)
    };

    private void ChangeFileFilter(object sender, TextChangedEventArgs e)
    {
        _fileFilterTimer.Stop();
        if (_fileTree.Files.Length == 0)
            return;
        _fileFilterTimer.Start();
    }

    private void ApplyPendingFileFilter(object? sender, EventArgs e)
    {
        _fileFilterTimer.Stop();
        ShowFiles(_fileTree.Files, preserveSelection: true);
        UpdateWriteControls();
    }

    private VcsChange[] SetFiles(VcsChange[] files)
    {
        if (!ReferenceEquals(_fileTree.Files, files))
            _fileTree = new ChangeTree(files);
        _fileFilterTimer.Stop();
        var rows = _fileTree.Project(FileFilter.Text, _collapsedFolders);
        _updating = true;
        ChangedFiles.ItemsSource = rows.Working;
        StagedFiles.ItemsSource = rows.Staged;
        _updating = false;
        return rows.Matches;
    }

    private void ShowFiles(VcsChange[] files, bool preserveSelection = false, bool refreshPreview = false)
    {
        var selected = preserveSelection
            ? ChangedFiles.SelectedItems.OfType<VcsChange>().Concat(StagedFiles.SelectedItems.OfType<VcsChange>()).ToArray()
            : [];
        var preview = _previewFile;
        files = SetFiles(files);
        var visible = preserveSelection ? ChangedFiles.Items.OfType<VcsChange>()
            .Concat(StagedFiles.Items.OfType<VcsChange>()).ToHashSet() : null;
        _updating = true;
        // A cached projection can keep the same ItemsSource and therefore the same selection.
        if (ChangedFiles.SelectedItems.Count == 0 && StagedFiles.SelectedItems.Count == 0)
        {
            foreach (var file in selected)
            {
                if (visible!.TryGetValue(file, out var current))
                    FilesList(current).SelectedItems.Add(current);
            }
        }
        if (preserveSelection && preview is not null && FilesList(preview).SelectedItems.Contains(preview))
        {
            _updating = false;
            if (refreshPreview)
                LoadFile(keepPreview: true);
            return;
        }
        var matchingPreview = visible is not null && preview is not null
            ? files.FirstOrDefault(file => file.Path == preview.Path && file.Area == preview.Area && file.SourceCommit?.Id == preview.SourceCommit?.Id
                && visible.Contains(file))
            : null;
        var retained = ChangedFiles.SelectedItems.OfType<VcsChange>().FirstOrDefault()
            ?? StagedFiles.SelectedItems.OfType<VcsChange>().FirstOrDefault();
        _previewFile = matchingPreview ?? retained ?? files.FirstOrDefault(file => _rememberedFile is { } remembered && file.Path == remembered.Path
            && file.SourceCommit?.Id == remembered.SourceCommit?.Id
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

    private void ToggleChangeFolder(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ChangeFolder folder })
            return;
        if (!_collapsedFolders.Add((folder.Path, folder.Staged)))
            _collapsedFolders.Remove((folder.Path, folder.Staged));
        ShowFiles(_fileTree.Files, preserveSelection: true);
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
            ShowFiles(_fileTree.Files);
        ChangeDetails.IsChecked = true;
        ChangedFiles.SelectedItem = file;
    }
}
