using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DevWorkbench.Desktop;

internal sealed partial class SvnBrowserDialog : WorkbenchDialog
{
    private readonly VcsRepository _repository;
    private readonly Action<string> _copy;
    private readonly RepositoryRead _read = new();
    private SvnListing? _listing;
    private SvnBrowserEntry? Selected => Entries.SelectedItem as SvnBrowserEntry;
    internal SvnListing? SwitchTarget { get; private set; }
    internal HistoryFileVersion? Export { get; private set; }

    internal SvnBrowserDialog(VcsRepository repository, Action<string> copy, string? initialDirectory = null)
    {
        _repository = repository;
        _copy = copy;
        InitializeComponent();
        Loaded += (_, _) => Navigate(initialDirectory);
        Closed += (_, _) => _read.Close();
    }

    private async void Navigate(string? directory)
    {
        var location = _listing?.Location;
        Status.Text = UiText.Get("正在读取…");
        Entries.IsEnabled = Root.IsEnabled = Up.IsEnabled = false;
        UpdateButtons();
        await _read.RunAsync(token => SvnOperations.BrowseSvnAsync(_repository, location, directory, token), listing =>
        {
            _listing = listing;
            Address.Text = listing.Directory;
            Address.CaretIndex = Address.Text.Length;
            Filter.Clear();
            Entries.ItemsSource = listing.Entries;
            Status.Text = UiText.Format("共 {0} 项 · 双击打开目录或另存文件", listing.Entries.Length);
        }, error => Status.Text = error);
        if (_read.IsBusy) return;
        Entries.IsEnabled = Root.IsEnabled = _listing is not null;
        Up.IsEnabled = _listing is { } current && current.Directory != current.Location.Root;
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        var ready = Entries.IsEnabled && _listing is not null;
        Copy.IsEnabled = ready;
        Open.IsEnabled = ready && Selected is { Folder: true };
        Save.IsEnabled = ready && Selected is { Folder: false };
        Switch.IsEnabled = ready && Selected is not { Folder: false } && TargetUrl() != _listing!.Location.Url;
    }

    private string TargetUrl() => VcsHistoryFiles.SvnChild(_listing!.Directory, Selected?.Name ?? "");
    private void SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();
    private void FilterChanged(object sender, TextChangedEventArgs e)
    {
        if (_listing is null) return;
        var query = Filter.Text.Trim();
        Entries.ItemsSource = query.Length == 0 ? _listing.Entries : _listing.Entries
            .Where(item => item.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private void Refresh(object sender, RoutedEventArgs e) => Navigate(_listing?.Directory);
    private void GoRoot(object sender, RoutedEventArgs e) => Navigate(_listing!.Location.Root);
    private void GoUp(object sender, RoutedEventArgs e)
    {
        var url = _listing!.Directory;
        Navigate(url[..Math.Max(_listing.Location.Root.Length, url.LastIndexOf('/'))]);
    }

    private void CopyUrl(object sender, RoutedEventArgs e) => _copy(TargetUrl());
    private void OpenDirectory(object sender, RoutedEventArgs e) => Navigate(TargetUrl());
    private void SaveFile(object sender, RoutedEventArgs e) => ExportSelected();

    private void ExportSelected()
    {
        if (Selected is not { Folder: false } file) return;
        // A copied branch can be younger than the file's last change revision.
        Export = new("HEAD", file.Name, _listing!.Directory);
        DialogResult = true;
    }

    private void SwitchDirectory(object sender, RoutedEventArgs e)
    {
        SwitchTarget = _listing! with { Directory = TargetUrl() };
        DialogResult = true;
    }

    private void ActivateEntry(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(Entries, source) is DataGridRow)
            ActivateSelection();
    }

    private void HandleKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        ActivateSelection();
    }

    private void ActivateSelection()
    {
        if (Open.IsEnabled) Navigate(TargetUrl());
        else if (Save.IsEnabled) ExportSelected();
    }
}
