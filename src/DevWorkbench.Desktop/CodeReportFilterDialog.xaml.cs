using System.IO;
using System.Windows;

namespace DevWorkbench.Desktop;

internal sealed partial class CodeReportFilterDialog : WorkbenchDialog
{
    private readonly string _root;
    internal CodeReportFilters Filters { get; private set; }

    internal CodeReportFilterDialog(string root, CodeReportFilters filters)
    {
        InitializeComponent();
        _root = root;
        Filters = filters;
        Extensions.Text = string.Join(", ", filters.Extensions);
        Directories.Text = string.Join(Environment.NewLine, filters.Directories);
        Location.Text = CodeReportFilters.Location(root);
    }

    private void ResetExtensions(object sender, RoutedEventArgs e) =>
        Extensions.Text = string.Join(", ", new CodeReportFilters().Extensions);

    private void ResetDirectories(object sender, RoutedEventArgs e) =>
        Directories.Text = string.Join(Environment.NewLine, new CodeReportFilters().Directories);

    private void SaveFilters(object sender, RoutedEventArgs e)
    {
        try
        {
            var next = CodeReportFilters.Parse(Filters.Enabled, Extensions.Text, Directories.Text);
            next.Save(_root);
            Filters = next;
            DialogResult = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ErrorMessage.Text = error.Message;
        }
    }
}
