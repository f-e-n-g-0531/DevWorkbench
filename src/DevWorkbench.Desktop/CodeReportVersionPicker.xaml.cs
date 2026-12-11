using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Xml;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed partial class CodeReportVersionPicker : WorkbenchDialog
{
    private readonly VcsRepository _repository;
    private readonly CodeReportRevision? _previous;
    private readonly ObservableCollection<CodeReportRevision> _versions = [];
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
        if (repository.Kind == RepositoryKind.Svn)
            ScopeLabel.Content = UiText.Get("SVN 工作副本路径");
    }

    private async void LoadCatalog(object sender, RoutedEventArgs e)
    {
        Loaded -= LoadCatalog;
        var catalog = await ReadAsync(token => VcsReader.ReadCodeReportVersionCatalogAsync(_repository, token));
        if (catalog is null)
            return;

        _catalog = catalog;
        ScopePicker.ItemsSource = catalog.Scopes;
        if (catalog.Scopes.Length == 0)
        {
            PickerStatus.Text = UiText.Get("此项目没有可选版本。");
            return;
        }
        ScopePicker.SelectedItem = catalog.Scopes.FirstOrDefault(scope => scope.Name == _previous?.Scope) ?? catalog.Scopes[0];
        ScopePicker.Focus();
    }

    private async void SelectScope(object sender, SelectionChangedEventArgs e)
    {
        _versions.Clear();
        MoreButton.Visibility = Visibility.Collapsed;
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

        foreach (var version in page.Versions)
            _versions.Add(version);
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
