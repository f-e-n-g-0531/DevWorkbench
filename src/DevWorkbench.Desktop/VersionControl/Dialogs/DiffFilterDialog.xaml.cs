using System.IO;
using System.Windows;

namespace DevWorkbench.Desktop;

internal sealed partial class DiffFilterDialog : WorkbenchDialog
{
    private readonly string _root;
    private readonly string _location;
    internal DiffFilters Filters { get; private set; }

    internal DiffFilterDialog(string root, DiffFilters filters, bool review = false)
    {
        InitializeComponent();
        _root = root;
        Filters = filters;
        Extensions.Text = string.Join(", ", filters.Extensions);
        Directories.Text = string.Join(Environment.NewLine, filters.Directories);
        _location = review ? DiffFilters.ReviewLocation(root) : DiffFilters.Location(root);
        Location.Text = _location;
        if (review)
            Title = UiText.Get("AI 代码审查排除规则");
    }

    private void ResetExtensions(object sender, RoutedEventArgs e) =>
        Extensions.Text = string.Join(", ", new DiffFilters().Extensions);

    private void ResetDirectories(object sender, RoutedEventArgs e) =>
        Directories.Text = string.Join(Environment.NewLine, new DiffFilters().Directories);

    private void SaveFilters(object sender, RoutedEventArgs e)
    {
        try
        {
            var next = DiffFilters.Parse(Filters.Enabled, Extensions.Text, Directories.Text);
            WorkspaceConfigFile.Write(_root, _location, next);
            Filters = next;
            DialogResult = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ErrorMessage.Text = error.Message;
        }
    }
}
