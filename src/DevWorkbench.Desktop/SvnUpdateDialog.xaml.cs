using System.Windows;

namespace DevWorkbench.Desktop;

internal sealed partial class SvnUpdateDialog : WorkbenchDialog
{
    internal SvnUpdateDialog(string path)
    {
        InitializeComponent();
        WorkingCopyPath.Text = path;
    }

    private void ConfirmUpdate(object sender, RoutedEventArgs e) => DialogResult = true;
}
