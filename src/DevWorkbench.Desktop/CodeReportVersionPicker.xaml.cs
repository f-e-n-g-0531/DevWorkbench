using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Xml;

namespace DevWorkbench.Desktop;

internal sealed partial class CodeReportVersionPicker : WorkbenchDialog
{
    private sealed record ScopeNode(string Display, string Label, VcsReference? Scope, ObservableCollection<ScopeNode> Children,
        string? SvnDirectory = null, bool Placeholder = false)
    {
        public bool IsExpanded { get; set; }
        internal bool IsLoading { get; set; }
    }

    private readonly VcsRepository _repository;
    private readonly CodeReportRevision? _previous;
    private ObservableCollection<CodeReportRevision> _versions = [];
    private CodeReportVersionCatalog? _catalog;
    private ScopeNode[] _scopeTree = [];
    private VcsReference? _scope;
    private CancellationTokenSource? _request;
    private readonly CancellationTokenSource _directoryLifetime = new();

    internal CodeReportRevision? SelectedVersion => VersionList.SelectedItem as CodeReportRevision;

    internal CodeReportVersionPicker(VcsRepository repository, string project, string side, CodeReportRevision? previous)
    {
        _repository = repository;
        _previous = previous;
        InitializeComponent();
        Title = $"{side} · {project}";
        VersionList.ItemsSource = _versions;
        ScopePicker.AddHandler(TreeViewItem.ExpandedEvent, new RoutedEventHandler(ExpandScope), handledEventsToo: true);
    }

    private async void LoadCatalog(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadCatalog;
        var catalog = await ReadAsync(token => VcsReader.ReadCodeReportVersionCatalogAsync(_repository, token));
        if (catalog is null)
            return;

        _catalog = catalog;
        var choices = catalog.Scopes.Concat(catalog.Tags).ToArray();
        if (catalog.Svn is { } svn)
        {
            ScopeSearchLabel.Content = UiText.Get("搜索已加载的 SVN 路径");
            _scopeTree = BuildSvnScopeTree(svn, choices);
        }
        else
            _scopeTree = BuildScopeTree(choices);
        FilterScopeList();
        var initial = _previous is { SvnTarget: { } target } previous
            ? new VcsReference(previous.Scope, "^/" + previous.Scope, "SVN", target,
                Current: choices.Any(scope => scope.Current && scope.Name == previous.Scope))
            : choices.FirstOrDefault(scope => scope.Name == _previous?.Scope)
            ?? choices.FirstOrDefault(scope => scope.Current) ?? choices.FirstOrDefault();
        if (initial is null)
        {
            PickerStatus.Text = UiText.Get("此项目没有可选版本。");
            return;
        }
        await ShowScopeAsync(initial);
    }

    private static ScopeNode[] BuildScopeTree(VcsReference[] choices)
    {
        var groups = choices.GroupBy(scope => scope.Group switch
        {
            "本地分支" or "远端分支" or "标签" => scope.Group,
            _ => ""
        }).ToDictionary(group => group.Key, group => group.OrderBy(scope => scope.Label, StringComparer.OrdinalIgnoreCase)
            .ThenBy(scope => scope.Label, StringComparer.Ordinal)
            .Select(scope => new ScopeNode(scope.Display, scope.Label, scope, [])).ToArray());

        var nodes = new List<ScopeNode>(groups.GetValueOrDefault("") ?? []);
        foreach (var name in new[] { "本地分支", "远端分支", "标签" })
        {
            if (groups.TryGetValue(name, out var children))
            {
                var label = UiText.Get(name);
                nodes.Add(new(label, label, null, new(children)));
            }
        }
        return nodes.ToArray();
    }

    private static ScopeNode[] BuildSvnScopeTree(SvnCodeReportTree svn, VcsReference[] choices)
    {
        var nodes = choices.Select(scope => new ScopeNode(scope.Display, scope.Label, scope, [])).ToList();
        foreach (var name in svn.Folders)
        {
            var path = JoinSvnPath(svn.LayoutPath, name);
            var scope = name is "branches" or "tags" ? null : svn.Directory(path);
            nodes.Add(SvnFolder(name, path, scope));
        }
        if (svn.LayoutPath.Length > 0)
            nodes.Add(SvnFolder(UiText.Get("仓库根目录"), "", svn.Directory("")));
        return nodes.ToArray();
    }

    private static ScopeNode SvnFolder(string name, string path, VcsReference? scope)
    {
        var loading = UiText.Get("正在读取 SVN 目录…");
        return new(name, "^/" + path, scope, [new(loading, loading, null, [], Placeholder: true)], path);
    }

    private static string JoinSvnPath(string parent, string child) => parent.Length == 0 ? child : $"{parent}/{child}";

    private async void ExpandScope(object sender, RoutedEventArgs e)
    {
        if (_directoryLifetime.IsCancellationRequested || _catalog?.Svn is not { } svn
            || e.OriginalSource is not TreeViewItem
            {
                DataContext: ScopeNode { SvnDirectory: { } path, Children: [{ Placeholder: true }], IsLoading: false } node
            })
            return;

        node.IsLoading = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_directoryLifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        try
        {
            var names = await Task.Run(() => VcsReader.ReadSvnCodeReportDirectoriesAsync(_repository, svn.Directory(path).Target!, timeout.Token),
                timeout.Token);
            timeout.Token.ThrowIfCancellationRequested();
            node.Children.Clear();
            foreach (var name in names)
            {
                var childPath = JoinSvnPath(path, name);
                node.Children.Add(SvnFolder(name, childPath, svn.Directory(childPath)));
            }
            if (ScopeSearch.Text.Trim().Length > 0)
                FilterScopeList();
            else
                ShowScopeNotice(_catalog.Notice);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException
            or UnauthorizedAccessException or Win32Exception or XmlException)
        {
            if (!_directoryLifetime.IsCancellationRequested)
            {
                var detail = error is OperationCanceledException ? UiText.Get("读取超时，请刷新重试。") : error.Message;
                ShowScopeNotice(UiText.Format("无法读取 SVN 目录。{0}", detail));
            }
        }
        finally
        {
            node.IsLoading = false;
        }
    }

    private void FilterScopes(object sender, TextChangedEventArgs e) => FilterScopeList();

    private void FilterScopeList()
    {
        if (_catalog is not { } catalog)
            return;

        var query = ScopeSearch.Text.Trim();
        var visible = query.Length == 0 ? _scopeTree : FilterScopeTree(query);
        ScopePicker.ItemsSource = visible;
        var notice = visible.Length == 0 && query.Length > 0 ? UiText.Get("没有匹配的分支、标签或路径。") : catalog.Notice;
        ShowScopeNotice(notice);
    }

    private void ShowScopeNotice(string? notice)
    {
        ScopeNotice.Text = notice ?? "";
        ScopeNotice.ToolTip = notice;
        ScopeNotice.Visibility = notice is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private ScopeNode[] FilterScopeTree(string query)
    {
        return _scopeTree.Select(Filter).OfType<ScopeNode>().ToArray();

        ScopeNode? Filter(ScopeNode node)
        {
            if (node.Placeholder)
                return null;
            var children = node.Children.Select(Filter).OfType<ScopeNode>().ToArray();
            if (children.Length > 0)
                return node with { Children = new(children), IsExpanded = true };
            var matches = node.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                || node.Scope?.Name.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
            return matches && (node.Scope is not null || node.SvnDirectory is not null) ? node : null;
        }
    }

    private async void SelectScope(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is ScopeNode { Scope: { } scope } && scope != _scope)
            await ShowScopeAsync(scope);
    }

    private async Task ShowScopeAsync(VcsReference scope)
    {
        _scope = scope;
        ActiveScopeText.Text = scope.Display;
        ActiveScopeText.ToolTip = scope.Label;
        ActiveScopeText.Visibility = Visibility.Visible;
        _versions.Clear();
        MoreButton.Visibility = Visibility.Collapsed;
        await LoadVersionsAsync();
    }

    private async void LoadOlder(object sender, RoutedEventArgs e) => await LoadVersionsAsync();

    private async Task LoadVersionsAsync()
    {
        if (_catalog is not { } catalog || _scope is not { } scope)
            return;

        var skip = _versions.Count;
        var oldest = _versions.LastOrDefault()?.Id;
        var page = await ReadAsync(token => VcsReader.ReadCodeReportVersionsAsync(_repository, catalog, scope, skip, oldest, token));
        if (page is null)
            return;

        if (skip == 0)
        {
            _versions = new(page.Versions);
            VersionList.ItemsSource = _versions;
        }
        else
        {
            foreach (var version in page.Versions)
                _versions.Add(version);
        }
        if (SelectedVersion is null && _previous is { } previous && previous.Scope == scope.Name)
        {
            var match = page.Versions.FirstOrDefault(version => version.Id == previous.Id && version.Label == previous.Label);
            if (match is not null)
            {
                VersionList.SelectedItem = match;
                VersionList.ScrollIntoView(match);
            }
        }
        if (scope.Group == "标签" && page.Versions is [var tag])
            VersionList.SelectedItem = tag;
        MoreButton.Visibility = page.HasMore ? Visibility.Visible : Visibility.Collapsed;
        if (skip > 0 && page.Versions.FirstOrDefault() is { } first)
            VersionList.ScrollIntoView(first);
        PickerStatus.Text = _versions.Count == 0 ? UiText.Get("此范围没有可选版本。") : "";
    }

    private async Task<T?> ReadAsync<T>(Func<CancellationToken, Task<T>> read) where T : class
    {
        _ = _request?.CancelAsync();
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        _request = request;
        MoreButton.IsEnabled = false;
        PickerStatus.Text = UiText.Get("正在读取可选版本…");
        try
        {
            var result = await Task.Run(() => read(request.Token), request.Token);
            return ReferenceEquals(_request, request) && !request.IsCancellationRequested ? result : null;
        }
        catch (Exception error) when (error is OperationCanceledException or IOException
            or InvalidDataException or UnauthorizedAccessException or Win32Exception or XmlException)
        {
            if (ReferenceEquals(_request, request))
                PickerStatus.Text = error is OperationCanceledException ? UiText.Get("读取超时，请刷新重试。") : error.Message;
            return null;
        }
        finally
        {
            if (ReferenceEquals(_request, request))
            {
                _request = null;
                MoreButton.IsEnabled = true;
            }
        }
    }

    private void SelectVersion(object sender, SelectionChangedEventArgs e) => ChooseButton.IsEnabled = SelectedVersion is not null;

    private void ChooseVersion(object sender, RoutedEventArgs e)
    {
        if (SelectedVersion is not null)
            DialogResult = true;
    }

    private async void ClosePicker(object? sender, EventArgs e)
    {
        _ = _request?.CancelAsync();
        _request = null;
        await _directoryLifetime.CancelAsync();
        _directoryLifetime.Dispose();
    }
}
