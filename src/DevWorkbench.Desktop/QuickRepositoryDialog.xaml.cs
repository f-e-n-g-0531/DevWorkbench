using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DevWorkbench.Desktop;

internal sealed partial class QuickRepositoryDialog : WorkbenchDialog
{
    private readonly VcsRepository[] _repositories;
    internal VcsRepository? SelectedRepository => RepositoryResults.SelectedItem as VcsRepository;

    internal QuickRepositoryDialog(IEnumerable<VcsRepository> repositories, VcsRepository? selected)
    {
        _repositories = repositories.OrderBy(repository => repository.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(repository => repository.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        InitializeComponent();
        RepositoryResults.ItemsSource = _repositories;
        RepositoryResults.SelectedItem = selected ?? _repositories.FirstOrDefault();
    }

    private void FilterRepositories(object sender, TextChangedEventArgs e)
    {
        var query = RepositoryQuery.Text.Trim();
        RepositoryResults.ItemsSource = _repositories.Where(repository =>
            repository.Path.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        RepositoryResults.SelectedIndex = 0;
    }

    private void SelectRepository(object sender, SelectionChangedEventArgs e) => ChooseRepository.IsEnabled = SelectedRepository is not null;

    private void FocusResults(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Down || SelectedRepository is not { } selected)
            return;
        RepositoryResults.ScrollIntoView(selected);
        if (RepositoryResults.ItemContainerGenerator.ContainerFromItem(selected) is ListBoxItem item)
            item.Focus();
        else
            RepositoryResults.Focus();
        e.Handled = true;
    }

    private void OpenByMouse(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(RepositoryResults, source) is ListBoxItem)
            OpenRepository(sender, e);
    }

    private void OpenRepository(object sender, RoutedEventArgs e)
    {
        if (SelectedRepository is not null)
            DialogResult = true;
    }
}
