using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Xml;

namespace DevWorkbench.Desktop;

internal sealed partial class CodeReportVersionPicker : WorkbenchDialog
{
    private readonly VcsRepository _repository;
    private readonly CodeReportRevision? _previous;
    private ObservableCollection<CodeReportRevision> _versions = [];
    private CodeReportVersionCatalog? _catalog;
    private CancellationTokenSource? _request;

    internal CodeReportRevision? SelectedVersion => VersionList.SelectedItem as CodeReportRevision;

    internal CodeReportVersionPicker(VcsRepository repository, string project, string side, CodeReportRevision? previous)
    {
        _repository = repository;
        _previous = previous;
        InitializeComponent();
        Title = $"{side} · {project}";
        VersionList.ItemsSource = _versions;
    }

    private async void LoadCatalog(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadCatalog;
        var catalog = await ReadAsync(token => VcsReader.ReadCodeReportVersionCatalogAsync(_repository, token));
        if (catalog is null)
            return;

        _catalog = catalog;
        ScopePicker.ItemsSource = catalog.Scopes;
        FilterScopeList();
        if (ScopePicker.Items.IsEmpty)
        {
            PickerStatus.Text = catalog.Scopes.Length == 0 ? UiText.Get("此项目没有可选版本。") : "";
            return;
        }
        ScopePicker.SelectedItem = ScopePicker.Items.OfType<VcsReference>().FirstOrDefault(scope => scope.Name == _previous?.Scope)
            ?? ScopePicker.Items[0];
        ScopePicker.ScrollIntoView(ScopePicker.SelectedItem);
    }

    private void FilterScopes(object sender, TextChangedEventArgs e) => FilterScopeList();

    private void FilterScopeList()
    {
        if (_catalog is not { } catalog)
            return;

        var query = ScopeSearch.Text.Trim();
        ScopePicker.Items.Filter = query.Length == 0 ? null : item => item is VcsReference scope
            && (scope.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
                || scope.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
        var notice = ScopePicker.Items.IsEmpty && query.Length > 0 ? UiText.Get("没有匹配的分支或路径。") : catalog.Notice;
        ScopeNotice.Text = notice ?? "";
        ScopeNotice.ToolTip = notice;
        ScopeNotice.Visibility = notice is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void SelectScope(object sender, SelectionChangedEventArgs e)
    {
        _versions.Clear();
        MoreButton.Visibility = Visibility.Collapsed;
        if (ScopePicker.SelectedItem is null)
        {
            _ = _request?.CancelAsync();
            _request = null;
            PickerStatus.Text = "";
            return;
        }
        await LoadVersionsAsync();
    }

    private async void LoadOlder(object sender, RoutedEventArgs e) => await LoadVersionsAsync();

    private async Task LoadVersionsAsync()
    {
        if (_catalog is not { } catalog || ScopePicker.SelectedItem is not VcsReference scope)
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

    private void ClosePicker(object? sender, EventArgs e)
    {
        _ = _request?.CancelAsync();
        _request = null;
    }
}
