using System.Windows;
using System.Windows.Media;

namespace DevWorkbench.Desktop;

internal sealed partial class GitCreateBranchDialog : WorkbenchDialog
{
    internal string BranchName => BranchInput.Text.Trim();
    internal bool Checkout => CheckoutAfterCreate.IsChecked == true;

    internal GitCreateBranchDialog(string sourceLabel, string sourceIcon)
    {
        InitializeComponent();
        SourceLabel.Text = sourceLabel;
        SourceIcon.Data = (Geometry)FindResource(sourceIcon);
    }

    private void FocusBranchName(object sender, RoutedEventArgs e) => BranchInput.Focus();

    private void UpdateConfirmation(object sender, RoutedEventArgs e)
    {
        if (Confirm is null)
            return;

        Confirm.Content = UiText.Get(Checkout ? "创建并检出" : "创建");
        Confirm.IsEnabled = BranchName.Length > 0;
    }

    private void CreateBranch(object sender, RoutedEventArgs e) => DialogResult = true;
}
