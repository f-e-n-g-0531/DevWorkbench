using System.Windows;
using System.Windows.Automation;

namespace DevWorkbench.Desktop;

internal sealed partial class AiReviewConfirmDialog : WorkbenchDialog
{
    internal AiReviewConfirmDialog(AiReviewConfirmation confirmation, string? sendLabel = null)
    {
        InitializeComponent();
        AddressValue.Text = confirmation.ServiceAddress;
        AddressValue.ToolTip = confirmation.ServiceAddress;
        HostValue.Text = confirmation.ServiceHost;
        ModelValue.Text = confirmation.Model;
        RepositoryScopeValue.Text = confirmation.RepositoryScope;
        RangeValue.Text = confirmation.RangeHint;
        PayloadSizeValue.Text = confirmation.PayloadSize;
        if (sendLabel is not null)
            SendButton.Content = sendLabel;
    }

    private void UpdateConfirmation(object sender, RoutedEventArgs e)
    {
        if (SendButton is not null)
            SendButton.IsEnabled = SensitiveAcknowledgement.IsChecked == true;
    }

    private void InitializeDialog(object sender, RoutedEventArgs e)
    {
        CancelButton.Focus();
        AutomationProperties.SetName(SendButton, UiText.Format("{0}（未勾选时不可用）", SendButton.Content));
    }

    private void Send(object sender, RoutedEventArgs e)
    {
        if (SensitiveAcknowledgement.IsChecked == true)
            DialogResult = true;
    }
}
