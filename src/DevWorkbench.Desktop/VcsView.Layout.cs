using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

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
    private const double MaximumRepositorySidebarWidth = 520;
    private VcsReference[] _references = [];
    private SidebarSubmodule[] _sidebarSubmodules = [];
    private VcsRepository? _referenceRepository;
    private readonly Dictionary<string, TreeViewItem> _referenceLeaves = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, bool>> _referenceExpansion = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string Path, bool Staged)> _collapsedFolders = new();
    private GridLength _gitChangedFileWidth;
    private bool _diffFocused;
    private CancellationTokenSource? _diffWidthRequest;

    private void ResizeRepositorySidebarLimit(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || e.NewSize.Width == 0)
            return;
        var available = e.NewSize.Width - RepositoryContentColumn.MinWidth - RepositorySidebarSplitter.Width;
        RepositorySidebarColumn.MaxWidth = Math.Clamp(available, RepositorySidebarColumn.MinWidth, MaximumRepositorySidebarWidth);
    }

    private void ChangeDiffFocus(object sender, RoutedEventArgs e) => SetDiffFocus(FocusDiffButton.IsChecked == true);

    private void SetDiffFocus(bool focused)
    {
        if (_diffFocused == focused)
            return;

        _diffFocused = focused;
        FocusDiffButton.IsChecked = focused;
        FocusDiffButton.Content = focused ? UiText.Get("退出专注") : UiText.Get("专注对比");
        var surrounding = focused ? Visibility.Collapsed : Visibility.Visible;
        RepositorySidebar.Visibility = RepositorySidebarSplitter.Visibility = surrounding;
        Grid.SetColumn(RepositoryContent, focused ? 0 : 2);
        Grid.SetColumnSpan(RepositoryContent, focused ? 3 : 1);
        RepositoryBar.Visibility = RepositoryTabs.HasItems ? surrounding : Visibility.Collapsed;
        var history = HistoryView.IsChecked == true;
        CommitPanel.Visibility = history ? Visibility.Collapsed : surrounding;
        UpdateHistoryPaneVisibility(history);
        UpdateComparisonPanes();
        UpdateDiffFocusButton();
    }

    private void SetChangedFilePanelParent(bool git)
    {
        Panel destination = git ? ChangeBrowser : RepositorySidebarContent;
        if (ReferenceEquals(ChangedFilePanel.Parent, destination))
            return;

        var source = (Panel)ChangedFilePanel.Parent;
        source.Children.Remove(ChangedFilePanel);
        source.Children.Remove(CommitPanel);
        if (git)
        {
            ChangedFileColumn.MinWidth = 190;
            ChangedFileColumn.Width = _gitChangedFileWidth;
            ChangeBrowser.Children.Insert(0, ChangedFilePanel);
            ChangeBrowser.Children.Add(CommitPanel);
        }
        else
        {
            _gitChangedFileWidth = ChangedFileColumn.Width;
            ChangedFileColumn.MinWidth = 0;
            ChangedFileColumn.Width = new GridLength(0);
            RepositorySidebarContent.Children.Add(CommitPanel);
            RepositorySidebarContent.Children.Add(ChangedFilePanel);
        }
    }

    private void UpdateComparisonPanes()
    {
        var filesInSidebar = ReferenceEquals(ChangedFilePanel.Parent, RepositorySidebarContent);
        var showFiles = !_diffFocused && ChangeBrowser.Visibility == Visibility.Visible;
        ChangedFilePanel.Visibility = showFiles ? Visibility.Visible : Visibility.Collapsed;
        DiffSplitter.Visibility = showFiles && !filesInSidebar ? Visibility.Visible : Visibility.Collapsed;
        var spanColumns = _diffFocused || filesInSidebar;
        Grid.SetColumn(DiffPane, spanColumns ? 0 : 2);
        Grid.SetColumnSpan(DiffPane, spanColumns ? 3 : 1);
    }

    private void UpdateDiffFocusButton()
    {
        var hasComparison = _previewFile is not null && (_hasDiff || ShowImageButton.Visibility == Visibility.Visible);
        FocusDiffButton.Visibility = _diffFocused || hasComparison ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectDiffLayout(object sender, SelectionChangedEventArgs e)
    {
        UpdateDiffLayout();
        if (_session is not { } session || DiffLayout.SelectedItem is not ComboBoxItem { Tag: string layout })
            return;

        try
        {
            session.RememberDiffLayout(layout);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ToolTip = UiText.Format("无法保存差异视图。{0}", error.Message);
        }
    }

    private void UpdateDiffLayout(bool keepPosition = false)
    {
        if (InlineDiffColumn is null || DiffLayout is null || RawDiff is null || SplitDiffHorizontalScroll is null)
            return;
        var canFormat = _hasDiff && _pairedDiff.Length > 0;
        var formatted = canFormat && !ReferenceEquals(DiffLayout.SelectedItem, RawDiffLayout);
        var split = ReferenceEquals(DiffLayout.SelectedItem, SplitDiffLayout);
        DiffLayout.Visibility = canFormat ? Visibility.Visible : Visibility.Collapsed;
        SideBySide.Visibility = formatted ? Visibility.Visible : Visibility.Collapsed;
        RawDiff.Visibility = _hasDiff && !formatted ? Visibility.Visible : Visibility.Collapsed;
        if (RawDiff.Visibility == Visibility.Visible && !string.Equals(RawDiff.Text, _decodedDiffText, StringComparison.Ordinal))
            RawDiff.Text = _decodedDiffText;
        OldDiffColumn.Visibility = NewDiffColumn.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        InlineDiffColumn.Visibility = split ? Visibility.Collapsed : Visibility.Visible;
        SplitDiffDivider.Visibility = formatted && split ? Visibility.Visible : Visibility.Collapsed;
        SideBySide.HeadersVisibility = split ? DataGridHeadersVisibility.Column : DataGridHeadersVisibility.None;
        var lines = formatted ? split ? _pairedDiff : DiffLine.ToInline(_pairedDiff) : [];
        ResetDiffTextSelection();
        SideBySide.ItemsSource = lines;
        UpdateDiffTextDisplay();
        UpdateDiffColumnWidths();
        if (!keepPosition)
            SplitDiffHorizontalScroll.Value = 0;
        PrepareHunkNavigation(lines);
        if (!keepPosition && lines.Length > 0)
        {
            SideBySide.ScrollIntoView(lines[0]);
            (SideBySide.Template?.FindName("DG_ScrollViewer", SideBySide) as ScrollViewer)?.ScrollToLeftEnd();
        }
        UpdateHunkButton();
        UpdateImageButton();
        UpdateHunkNavigation();
        UpdateDiffFocusButton();
        UpdateDiffTools();
    }

    private async void UpdateDiffColumnWidths()
    {
        _ = _diffWidthRequest?.CancelAsync();
        if (IsDiffWrapped || SideBySide.Visibility != Visibility.Visible || SideBySide.ItemsSource is not DiffLine[] { Length: > 0 } lines)
        {
            _oldDiffContentWidth = _newDiffContentWidth = 0;
            InlineDiffColumn.MinWidth = 20;
            UpdateSplitDiffHorizontalRange();
            return;
        }

        using var request = new CancellationTokenSource();
        _diffWidthRequest = request;
        var split = SplitDiffDivider.Visibility == Visibility.Visible;
        var font = ((FontFamily)FindResource("DiffCodeFont")).Source;
        var fontSize = (double)FindResource("DiffCodeFontSize");
        var padding = (Thickness)FindResource("DiffCodePadding");
        var culture = CultureInfo.GetCultureInfo(UiText.Language);
        var direction = FlowDirection;
        var pixelsPerDip = VisualTreeHelper.GetDpi(SideBySide).PixelsPerDip;
        var formattingMode = TextOptions.GetTextFormattingMode(SideBySide);
        var showWhitespace = WhitespaceCharactersButton.IsChecked == true;
        try
        {
            var widths = await Task.Run(() =>
            {
                var typeface = new Typeface(new FontFamily(font), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
                double left = 0, right = 0;
                foreach (var line in lines)
                {
                    request.Token.ThrowIfCancellationRequested();
                    if (split)
                    {
                        var before = line.DisplayLeft;
                        var after = line.DisplayRight;
                        var width = Measure(before);
                        left = Math.Max(left, width);
                        right = Math.Max(right, before == after ? width : Measure(after));
                    }
                    else
                        left = Math.Max(left, Measure(line.InlineText));
                }
                var inset = padding.Left + padding.Right + 1;
                return (Left: Math.Ceiling(left + inset), Right: Math.Ceiling(right + inset));

                double Measure(string line)
                {
                    var displayed = showWhitespace ? DiffCodeTextBox.MarkWhitespace(line) : line;
                    return new FormattedText(displayed, culture, direction, typeface, fontSize,
                        Brushes.Black, null, formattingMode, pixelsPerDip).WidthIncludingTrailingWhitespace;
                }
            }, request.Token);
            if (_closed || request.IsCancellationRequested)
                return;
            _oldDiffContentWidth = split ? widths.Left : 0;
            _newDiffContentWidth = split ? widths.Right : 0;
            InlineDiffColumn.MinWidth = split ? 20 : widths.Left;
            UpdateSplitDiffHorizontalRange();
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_diffWidthRequest, request))
                _diffWidthRequest = null;
        }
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

    private async void BrowseWorkspace(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window)
            await window.BrowseWorkspaceAsync();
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

    private void SetReferenceList(VcsReference[] refs, VcsReference? selected, SidebarSubmodule[] submodules, bool revealSelection = false)
    {
        var repository = RepositoryTabs.SelectedItem as VcsRepository;
        var changed = repository != _referenceRepository || !_references.SequenceEqual(refs)
            || !_sidebarSubmodules.SequenceEqual(submodules);
        _referenceRepository = repository;
        _references = refs;
        _sidebarSubmodules = submodules;
        if (changed)
            RebuildReferenceTree();

        _updating = true;
        if (ReferenceList.SelectedItem is TreeViewItem current && current.Tag is VcsReference reference
            && reference.Name != selected?.Name)
            current.IsSelected = false;
        if (selected is not null && _referenceLeaves.TryGetValue(selected.Name, out var leaf))
        {
            leaf.IsSelected = true;
            if (revealSelection)
                leaf.BringIntoView();
        }
        HistoryView.Tag = selected is { Name.Length: > 0 } ? selected : null;
        _updating = false;
    }

    private void RebuildReferenceTree()
    {
        if (ReferenceList is null)
            return;
        _updating = true;
        ReferenceList.Items.Clear();
        _referenceLeaves.Clear();
        if (_referenceRepository is { } repository)
        {
            var filter = ReferenceFilter.Text.Trim();
            var groups = _references.Where(reference => reference.Name.Length > 0
                && reference.Label.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .GroupBy(reference => reference.Group);
            foreach (var group in groups)
            {
                var isBranchGroup = group.Key is "本地分支" or "远端分支";
                var items = group.Key.Length == 0 ? ReferenceList.Items
                    : AddFolder(ReferenceList.Items, repository, group.Key, "", UiText.Get(group.Key), filter.Length > 0).Items;
                var folders = new Dictionary<string, TreeViewItem>(StringComparer.Ordinal);
                IEnumerable<VcsReference> entries = isBranchGroup
                    ? group.OrderBy(reference => reference.Label, StringComparer.OrdinalIgnoreCase)
                    : group;
                foreach (var reference in entries)
                {
                    var parent = items;
                    var parts = isBranchGroup || group.Key == "标签"
                        ? reference.Label.Split('/') : [reference.Label];
                    var path = "";
                    foreach (var part in parts[..^1])
                    {
                        path += part + "/";
                        if (!folders.TryGetValue(path, out var folder))
                        {
                            folder = AddFolder(parent, repository, group.Key, path, part, filter.Length > 0,
                                sortByName: isBranchGroup);
                            folders.Add(path, folder);
                        }
                        parent = folder.Items;
                    }

                    var leaf = new TreeViewItem
                    {
                        Header = parts[^1],
                        ToolTip = reference.Label, Tag = reference, FontWeight = reference.Current ? FontWeights.SemiBold : FontWeights.Normal
                    };
                    leaf.SetResourceReference(StyleProperty, "ReferenceRow");
                    System.Windows.Automation.AutomationProperties.SetName(leaf, reference.Label);
                    if (isBranchGroup)
                        AttachBranchMenu(leaf, repository, reference);
                    parent.Add(leaf);
                    _referenceLeaves.Add(reference.Name, leaf);
                }
            }
            AddSidebarSubmodules(repository, filter);
            if (HistoryView.IsChecked == true && _referenceName is { } name
                && _referenceLeaves.TryGetValue(name, out var selected))
                selected.IsSelected = true;
        }
        _updating = false;
    }

    private TreeViewItem AddFolder(ItemCollection items, VcsRepository repository, string group, string path,
        string title, bool filtering, bool sortByName = false)
    {
        var repositoryKey = RepositoryKey(repository);
        if (!_referenceExpansion.TryGetValue(repositoryKey, out var expansion))
            _referenceExpansion.Add(repositoryKey, expansion = _session?.ReadReferenceExpansion(repositoryKey) ?? new());
        var key = group + "\n" + path;
        var expanded = expansion.GetValueOrDefault(key, group == "贮藏");
        var folder = new TreeViewItem
        {
            Header = title, IsExpanded = filtering || expanded,
            FontWeight = path.Length == 0 ? FontWeights.SemiBold : FontWeights.Normal
        };
        folder.SetResourceReference(StyleProperty, "ReferenceRow");
        folder.Expanded += SaveExpansion;
        folder.Collapsed += SaveExpansion;
        if (path.Length == 0)
        {
            items.Add(folder);
        }
        else
        {
            // Reference and submodule leaves carry their model in Tag.
            var index = 0;
            while (index < items.Count && items[index] is TreeViewItem { Tag: null, Header: string name }
                && (!sortByName || StringComparer.OrdinalIgnoreCase.Compare(name, title) <= 0))
                index++;
            items.Insert(index, folder);
        }
        return folder;

        void SaveExpansion(object sender, RoutedEventArgs e)
        {
            if (_updating || filtering || !ReferenceEquals(e.OriginalSource, folder))
                return;
            expansion[key] = folder.IsExpanded;
            try
            {
                _session?.RememberReferenceExpansion(repositoryKey, expansion);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                ToolTip = UiText.Format("无法保存引用展开状态。{0}", error.Message);
            }
        }
    }

    private void FilterReferences(object sender, TextChangedEventArgs e) => RebuildReferenceTree();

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
