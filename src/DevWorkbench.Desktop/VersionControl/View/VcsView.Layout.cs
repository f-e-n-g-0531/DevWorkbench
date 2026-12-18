using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record CommitOverviewData(string Author, string Authored, string Committer, string Committed,
    string Revision, string[] References, string Message);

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
    private sealed record ReferenceFolderRow(bool IsSection, bool IsRemoteRoot);
    private const double MaximumRepositorySidebarWidth = 520;
    private VcsReference[] _references = [];
    private SidebarSubmodule[] _sidebarSubmodules = [];
    private VcsRepository? _referenceRepository;
    private readonly Dictionary<string, TreeViewItem> _referenceLeaves = new(StringComparer.Ordinal);
    private readonly Dictionary<TreeViewItem, IGrouping<string, VcsReference>> _deferredReferenceGroups = new();
    private readonly Dictionary<string, Dictionary<string, bool>> _referenceExpansion = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _referenceFilterTimer = new(DispatcherPriority.Background)
    {
        Interval = TimeSpan.FromMilliseconds(160)
    };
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
        RememberDiffTools();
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
        var hasComparison = _previewFile is not null && (_hasDiff || _imagePreview is not null || _fileComparison is not null);
        FocusDiffButton.Visibility = _fileHistoryCommit is null && (_diffFocused || hasComparison) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SelectDiffLayout(object sender, SelectionChangedEventArgs e)
    {
        UpdateDiffLayout();
        if (_preferences is not { } session || DiffLayout.SelectedItem is not ComboBoxItem { Tag: string layout })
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
        var summary = _pureRename && !ReferenceEquals(DiffLayout.SelectedItem, RawDiffLayout);
        RenameSummary.Visibility = summary ? Visibility.Visible : Visibility.Collapsed;
        DiffLayout.Visibility = canFormat || _pureRename ? Visibility.Visible : Visibility.Collapsed;
        SideBySide.Visibility = formatted ? Visibility.Visible : Visibility.Collapsed;
        RawDiff.Visibility = _hasDiff && !formatted && !summary ? Visibility.Visible : Visibility.Collapsed;
        if (RawDiff.Visibility == Visibility.Visible && !string.Equals(RawDiff.Text, _decodedDiffText, StringComparison.Ordinal))
            RawDiff.Text = _decodedDiffText;
        OldDiffColumn.Visibility = NewDiffColumn.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        InlineDiffColumn.Visibility = split ? Visibility.Collapsed : Visibility.Visible;
        SplitDiffDivider.Visibility = formatted && split ? Visibility.Visible : Visibility.Collapsed;
        SideBySide.HeadersVisibility = split ? DataGridHeadersVisibility.Column : DataGridHeadersVisibility.None;
        var lines = formatted ? split ? _pairedDiff : _inlineDiff : [];
        ResetDiffTextSelection();
        _diffRowAnchor = -1;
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
                var measured = new Dictionary<string, double>(StringComparer.Ordinal);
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
                    if (line.Length == 0)
                        return 0;
                    if (measured.TryGetValue(line, out var width))
                        return width;
                    var displayed = showWhitespace ? DiffCodeTextBox.MarkWhitespace(line) : line;
                    width = new FormattedText(displayed, culture, direction, typeface, fontSize,
                        Brushes.Black, null, formattingMode, pixelsPerDip).WidthIncludingTrailingWhitespace;
                    if (line.Length <= 128 && measured.Count < 512)
                        measured.Add(line, width);
                    return width;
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

    private async void BrowseWorkspace(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window)
            await window.BrowseWorkspaceAsync();
    }

    private void ShowAllCommits(object sender, RoutedEventArgs e)
    {
        if (_writing || HistoryView.IsChecked != true)
            return;

        var filters = (RepositoryTabs.SelectedItem as VcsRepository) is { Kind: RepositoryKind.Git } repository
            ? GetBranchHistory(repository).Filtered : null;
        if (_selectedBranchName is not null)
        {
            _selectedBranchName = null;
            SetReferenceList(_references, null, _sidebarSubmodules);
        }
        if (_referenceName is { Length: > 0 } || filters is { Count: > 0 })
        {
            var hadFilters = filters is { Count: > 0 };
            filters?.Clear();
            _referenceName = null;
            _historyCount = HistoryPageSize;
            if (hadFilters)
                RebuildReferenceTree();
            LoadRepository();
        }
    }

    private void SetReferenceList(VcsReference[] refs, VcsReference? scope, SidebarSubmodule[] submodules, bool revealSelection = false)
    {
        var repository = RepositoryTabs.SelectedItem as VcsRepository;
        var changed = repository != _referenceRepository || !_references.SequenceEqual(refs)
            || !_sidebarSubmodules.SequenceEqual(submodules);
        _referenceRepository = repository;
        _references = refs;
        _sidebarSubmodules = submodules;
        if (changed)
            RebuildReferenceTree();

        var name = HistoryView.IsChecked == true ? _selectedBranchName ?? scope?.Name : null;
        _updating = true;
        if (ReferenceList.SelectedItem is TreeViewItem current && current.Tag is VcsReference reference
            && reference.Name != name)
            current.IsSelected = false;
        if (revealSelection && name is not null && !_referenceLeaves.ContainsKey(name))
        {
            var section = _deferredReferenceGroups.FirstOrDefault(pair => pair.Value.Any(item => item.Name == name)).Key;
            if (section is not null)
                section.IsExpanded = true;
        }
        if (name is not null && _referenceLeaves.TryGetValue(name, out var leaf))
        {
            leaf.IsSelected = true;
            if (revealSelection)
                leaf.BringIntoView();
        }
        HistoryView.Tag = scope is { Name.Length: > 0 } ? scope : null;
        _updating = false;
    }

    private void RebuildReferenceTree()
    {
        _referenceFilterTimer.Stop();
        if (ReferenceList is null)
            return;
        _updating = true;
        ReferenceList.Items.Clear();
        _referenceLeaves.Clear();
        _deferredReferenceGroups.Clear();
        if (_referenceRepository is { } repository)
        {
            var state = GetBranchHistory(repository);
            var filter = ReferenceFilter.Text.Trim();
            var groups = _references.Where(reference => reference.Name.Length > 0
                && reference.Label.Contains(filter, StringComparison.OrdinalIgnoreCase))
                .GroupBy(reference => reference.IsBranch && state.Preferences.Pinned.Contains(reference.Name) ? "已固定分支" : reference.Group)
                .OrderBy(group => group.Key switch { "已固定分支" => 0, "本地分支" => 1, "远端分支" => 2, "标签" => 3, _ => 4 });
            foreach (var group in groups)
            {
                var section = group.Key.Length == 0 ? null
                    : AddFolder(ReferenceList.Items, repository, group.Key, "", UiText.Get(group.Key), filter.Length > 0);
                if (section is { IsExpanded: false })
                {
                    // Keep the expander visible without creating hidden rows and their context menus.
                    section.Items.Add(new TreeViewItem());
                    _deferredReferenceGroups.Add(section, group);
                    section.Expanded += PopulateOnExpansion;
                }
                else
                    Populate(group, section?.Items ?? ReferenceList.Items);
            }
            AddSidebarSubmodules(repository, filter);
            if (HistoryView.IsChecked == true && (_selectedBranchName ?? _referenceName) is { } name
                && _referenceLeaves.TryGetValue(name, out var selected))
                selected.IsSelected = true;

            void PopulateOnExpansion(object sender, RoutedEventArgs e)
            {
                if (sender is not TreeViewItem section || !ReferenceEquals(section, e.OriginalSource)
                    || !_deferredReferenceGroups.Remove(section, out var group))
                    return;
                section.Expanded -= PopulateOnExpansion;
                section.Items.Clear();
                Populate(group, section.Items);
                if (HistoryView.IsChecked == true && (_selectedBranchName ?? _referenceName) is { } target
                    && _referenceLeaves.TryGetValue(target, out var leaf))
                {
                    var wasUpdating = _updating;
                    _updating = true;
                    leaf.IsSelected = true;
                    _updating = wasUpdating;
                }
            }

            void Populate(IGrouping<string, VcsReference> group, ItemCollection items)
            {
                var folders = new Dictionary<string, TreeViewItem>(StringComparer.Ordinal);
                IEnumerable<VcsReference> entries = group.Key == "贮藏" ? group
                    : group.OrderBy(reference => reference.Label, StringComparer.OrdinalIgnoreCase).ThenBy(reference => reference.Label, StringComparer.Ordinal);
                foreach (var reference in entries)
                {
                    var parent = items;
                    var parts = group.Key is "本地分支" or "远端分支" or "标签"
                        ? reference.Label.Split('/') : [reference.Label];
                    var path = "";
                    foreach (var part in parts[..^1])
                    {
                        path += part + "/";
                        if (!folders.TryGetValue(path, out var folder))
                        {
                            folder = AddFolder(parent, repository, group.Key, path, part, filter.Length > 0,
                                sortByName: true);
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
                    if (reference.IsBranch)
                    {
                        AttachBranchMenu(leaf, repository, reference);
                        UpdateBranchRow(leaf, reference, state);
                    }
                    else if (reference.Group == "贮藏")
                        AttachStashMenu(leaf, repository, reference);
                    parent.Add(leaf);
                    _referenceLeaves.Add(reference.Name, leaf);
                }
            }
        }
        _updating = false;
    }

    private TreeViewItem AddFolder(ItemCollection items, VcsRepository repository, string group, string path,
        string title, bool filtering, bool sortByName = false)
    {
        var repositoryKey = RepositoryKey(repository);
        if (!_referenceExpansion.TryGetValue(repositoryKey, out var expansion))
            _referenceExpansion.Add(repositoryKey, expansion = _preferences?.ReadReferenceExpansion(repositoryKey) ?? new());
        var key = group + "\n" + path;
        var expanded = expansion.GetValueOrDefault(key, group is "贮藏" or "已固定分支");
        var folder = new TreeViewItem
        {
            Header = title, IsExpanded = filtering || expanded,
            DataContext = new ReferenceFolderRow(path.Length == 0,
                group == "远端分支" && path.Length > 0 && path.IndexOf('/') == path.Length - 1)
        };
        folder.SetResourceReference(StyleProperty, "ReferenceRow");
        folder.Expanded += SaveExpansion;
        folder.Collapsed += SaveExpansion;
        if (path.Length == 0)
        {
            var sectionTitle = group switch
            {
                "本地分支" => "分支列表",
                "远端分支" => "远端仓库",
                _ => group
            };
            folder.SetBinding(HeaderedItemsControl.HeaderProperty, UiText.Bind(() => UiText.Get(sectionTitle)));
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
                _preferences?.RememberReferenceExpansion(repositoryKey, expansion);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                ToolTip = UiText.Format("无法保存引用展开状态。{0}", error.Message);
            }
        }
    }

    private void FilterReferences(object sender, TextChangedEventArgs e)
    {
        _referenceFilterTimer.Stop();
        _referenceFilterTimer.Start();
    }

    private void ApplyPendingReferenceFilter(object? sender, EventArgs e) => RebuildReferenceTree();

    private void ClearCommitOverview(string text = "")
    {
        _ = CancelCommitPreviewsAsync();
        CommitPeople.Visibility = Visibility.Collapsed;
        CommitMetadataPanel.Visibility = Visibility.Collapsed;
        CommitIdentity.Clear();
        CommitReferences.ItemsSource = null;
        CommitParents.ItemsSource = null;
        CommitInfo.Text = text;
        CommitChangedFiles.ItemsSource = null;
        ExpandCommitFiles.Visibility = Visibility.Collapsed;
    }

    private void ShowCommitOverview(VcsRepository repository, VcsCommit commit, string? parent, CommitOverviewData details, VcsChange[] files)
    {
        CommitPeople.Visibility = Visibility.Visible;
        CommitMetadataPanel.Visibility = Visibility.Visible;
        CommitAuthor.Text = details.Author;
        CommitAuthored.Text = details.Authored;
        CommitCommitter.Text = details.Committer;
        CommitCommitted.Text = details.Committed;
        CommitCommitterPanel.Visibility = details.Committer.Length == 0
            || (details.Author == details.Committer && details.Authored == details.Committed) ? Visibility.Collapsed : Visibility.Visible;
        CommitIdentityLabel.Text = repository.Kind == RepositoryKind.Git ? "SHA" : UiText.Get("提交 / 修订");
        CommitIdentity.Text = details.Revision;
        CommitReferencesRow.Visibility = details.References.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CommitReferences.ItemsSource = details.References;
        var parents = commit.Parents?.Select((id, i) => new ParentChoice(id, UiText.Format("父提交 {0} · {1}", i + 1, id[..10]))).ToArray() ?? [];
        CommitParentsRow.Visibility = parents.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        CommitParents.ItemsSource = parents;
        CommitInfo.Text = details.Message;
        _commitPreviewRequest = new CancellationTokenSource();
        CommitChangedFiles.ItemsSource = files.Select(file => new CommitFilePreview(repository, commit, file, parent)).ToArray();
        SetCommitExpansionState(false);
        ExpandCommitFiles.Visibility = files.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}
