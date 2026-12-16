using System.Windows;

namespace DevWorkbench.Desktop;

internal sealed partial class SvnUpdateDialog : WorkbenchDialog
{
    internal SvnUpdateDialog(string path, string? revision = null)
    {
        InitializeComponent();
        WorkingCopyPath.Text = path;
        if (revision is not null)
            UpdatePrompt.Text = UiText.Format("将工作副本更新到 {0}？", revision);
    }

    private void ConfirmUpdate(object sender, RoutedEventArgs e) => DialogResult = true;
}
