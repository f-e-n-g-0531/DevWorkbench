using System.Windows;

namespace DevWorkbench.Desktop;

internal sealed partial class VcsOperationLogWindow : WorkbenchDialog
{
    private readonly VcsOperationLog _log;

    internal VcsOperationLogWindow(VcsOperationLog log)
    {
        _log = log;
        InitializeComponent();
        _log.Changed += Refresh;
        Refresh();
    }

    protected override void OnClosed(EventArgs e)
    {
        _log.Changed -= Refresh;
        base.OnClosed(e);
    }

    private void RefreshOnActivation(object? sender, EventArgs e) => Refresh();

    internal void ShowLatest()
    {
        if (!Operations.HasItems) return;
        Operations.SelectedIndex = 0;
        Operations.ScrollIntoView(Operations.SelectedItem);
    }

    private void Refresh()
    {
        var previous = Operations.SelectedIndex > 0 ? Operations.SelectedItem as VcsOperationEntry : null;
        var entries = _log.Read();
        Operations.ItemsSource = entries;
        Operations.SelectedItem = previous is null ? entries.FirstOrDefault()
            : entries.FirstOrDefault(entry => entry == previous) ?? entries.FirstOrDefault();
        EmptyMessage.Visibility = entries.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        StorageError.Text = _log.Error ?? "";
        StorageError.Visibility = StorageError.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
