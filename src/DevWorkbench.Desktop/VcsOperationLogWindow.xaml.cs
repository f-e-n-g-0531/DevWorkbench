using System.Windows;

namespace DevWorkbench.Desktop;

internal sealed partial class VcsOperationLogWindow : WorkbenchDialog
{
    private readonly DesktopSession _session;

    internal VcsOperationLogWindow(DesktopSession session)
    {
        _session = session;
        InitializeComponent();
        _session.VcsOperationsChanged += Refresh;
        Refresh();
    }

    protected override void OnClosed(EventArgs e)
    {
        _session.VcsOperationsChanged -= Refresh;
        base.OnClosed(e);
    }

    private void RefreshOnActivation(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        var previous = Operations.SelectedIndex > 0 ? Operations.SelectedItem as VcsOperationEntry : null;
        var entries = _session.ReadVcsOperations();
        Operations.ItemsSource = entries;
        Operations.SelectedItem = previous is null ? entries.FirstOrDefault()
            : entries.FirstOrDefault(entry => entry == previous) ?? entries.FirstOrDefault();
        EmptyMessage.Visibility = entries.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        StorageError.Text = _session.OperationLogError ?? "";
        StorageError.Visibility = StorageError.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
