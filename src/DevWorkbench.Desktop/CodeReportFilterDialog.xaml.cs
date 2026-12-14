using System.IO;
using System.Windows;

namespace DevWorkbench.Desktop;

internal sealed partial class CodeReportFilterDialog : WorkbenchDialog
{
    private readonly string _root;
    private readonly string _location;
    internal CodeReportFilters Filters { get; private set; }

    internal CodeReportFilterDialog(string root, CodeReportFilters filters, bool review = false)
    {
        InitializeComponent();
        _root = root;
        Filters = filters;
        Extensions.Text = string.Join(", ", filters.Extensions);
        Directories.Text = string.Join(Environment.NewLine, filters.Directories);
        _location = review ? CodeReportFilters.ReviewLocation(root) : CodeReportFilters.Location(root);
        Location.Text = _location;
        if (review)
            Title = UiText.Get("AI 代码审查排除规则");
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
            CodeReportConfig.Write(_root, _location, next);
            Filters = next;
            DialogResult = true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ErrorMessage.Text = error.Message;
        }
    }
}
