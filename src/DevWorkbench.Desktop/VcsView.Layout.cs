using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace DevWorkbench.Desktop;

internal sealed record CommitOverviewData(string Author, string Authored, string Committer, string Committed,
    string Identity, string Message);

internal sealed record ChangeFolder(string Path, string Name, int Indent, bool Expanded, bool Staged)
{
    public string Label => $"{(Expanded ? "▾" : "▸")}  {Name}";
}

internal sealed record CommitDraft(string Subject, string Description, string Separator = "\n\n")
{
    public string Message => Description.Length == 0 ? Subject : Subject + Separator + Description;

    public static CommitDraft FromMessage(string message)
    {
        var lines = message.ReplaceLineEndings("\n").Split('\n', 2);
        if (lines.Length == 1)
            return new(lines[0], "");
        var body = lines[1];
        return body.StartsWith('\n') ? new(lines[0], body[1..]) : new(lines[0], body, "\n");
    }
}

public partial class VcsView
{
    private ListCollectionView? _referenceItems;
    private readonly HashSet<(string Path, bool Staged)> _collapsedFolders = new();

    private void ChangeDiffLayout(object? sender, RoutedEventArgs? e)
    {
        if (InlineDiffColumn is null || SplitDiff is null || SideBySide is null)
            return;
        var sideBySide = SplitDiff.IsChecked == true;
        OldDiffColumn.Visibility = NewDiffColumn.Visibility = sideBySide ? Visibility.Visible : Visibility.Collapsed;
        InlineDiffColumn.Visibility = sideBySide ? Visibility.Collapsed : Visibility.Visible;
        var lines = sideBySide ? _pairedDiff : DiffLine.ToInline(_pairedDiff);
        SideBySide.ItemsSource = lines;
        PrepareHunkNavigation(lines);
        if (lines.Length > 0)
            SideBySide.ScrollIntoView(lines[0]);
        UpdateHunkNavigation();
    }

    private object[] BuildFileRows(IEnumerable<VcsChange> files, bool staged)
    {
        var rows = new List<object>();
        AddChildren("", files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase).ToArray(), 0);
        return rows.ToArray();

        void AddChildren(string prefix, VcsChange[] items, int depth)
        {
            var entries = items.GroupBy(file =>
            {
                var slash = file.Path.TrimEnd('/').IndexOf('/', prefix.Length);
                return slash >= 0 ? file.Path[..(slash + 1)] : "";
            }, StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (entry.Key.Length == 0)
                {
                    rows.AddRange(entry);
                    continue;
                }
                var expanded = FileFilter.Text.Length > 0 || !_collapsedFolders.Contains((entry.Key, staged));
                rows.Add(new ChangeFolder(entry.Key, entry.Key[prefix.Length..^1], Math.Min(depth, 16) * 13 + 4, expanded, staged));
                if (expanded)
                    AddChildren(entry.Key, entry.ToArray(), depth + 1);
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

    private async void OpenWorkspacePicker(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window)
            await window.ShowWorkspacePickerAsync();
    }

    private void ShowAllCommits(object sender, RoutedEventArgs e)
    {
        if (!_writing && _referenceName is { Length: > 0 } && HistoryView.IsChecked == true)
        {
            _referenceName = null;
            _historyCount = HistoryPageSize;
            LoadRepository();
        }
    }

    private void SetReferenceList(VcsReference[] refs, VcsReference? selected)
    {
        _updating = true;
        _referenceItems = new ListCollectionView(refs.Where(item => item.Name.Length > 0).ToArray());
        _referenceItems.GroupDescriptions.Add(new PropertyGroupDescription(nameof(VcsReference.Group)));
        _referenceItems.Filter = ReferenceMatches;
        ReferenceList.ItemsSource = _referenceItems;
        ReferenceList.SelectedItem = selected is { Name.Length: > 0 } ? selected : null;
        _updating = false;
    }

    private bool ReferenceMatches(object item) => item is VcsReference reference
        && reference.Display.Contains(ReferenceFilter.Text.Trim(), StringComparison.OrdinalIgnoreCase);

    private void FilterReferences(object sender, TextChangedEventArgs e)
    {
        if (_referenceItems is null)
            return;
        _updating = true;
        _referenceItems.Refresh();
        _updating = false;
    }

    private void ClearCommitOverview(string text = "")
    {
        CommitPeople.Visibility = Visibility.Collapsed;
        CommitIdentity.Clear();
        CommitInfo.Text = text;
        CommitChangedFiles.ItemsSource = null;
    }

    private void ShowCommitOverview(CommitOverviewData details, VcsChange[] files)
    {
        CommitPeople.Visibility = Visibility.Visible;
        CommitAuthor.Text = details.Author;
        CommitAuthored.Text = details.Authored;
        CommitCommitter.Text = details.Committer;
        CommitCommitted.Text = details.Committed;
        CommitIdentity.Text = details.Identity;
        CommitInfo.Text = details.Message;
        CommitChangedFiles.ItemsSource = files;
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
