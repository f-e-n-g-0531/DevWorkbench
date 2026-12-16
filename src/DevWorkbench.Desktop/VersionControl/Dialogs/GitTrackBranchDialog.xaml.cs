using System.Windows;
using System.Windows.Controls;

namespace DevWorkbench.Desktop;

internal sealed partial class GitTrackBranchDialog : WorkbenchDialog
{
    private readonly string[] _remotes;
    private readonly GitRemoteBranch? _fixedSource;

    internal VcsReference? Source => RemoteBranchPicker.SelectedItem as VcsReference;
    internal string BranchName => BranchInput.Text.Trim();

    internal GitTrackBranchDialog(VcsReference[] branches, string[] remotes, GitRemoteBranch? fixedSource)
    {
        _remotes = remotes;
        _fixedSource = fixedSource;
        InitializeComponent();
        if (fixedSource is not null)
        {
            SourceLabel.Text = fixedSource.Label;
            FixedSource.Visibility = Visibility.Visible;
            RemoteBranchPicker.Visibility = Visibility.Collapsed;
        }
        RemoteBranchPicker.ItemsSource = branches;
        RemoteBranchPicker.SelectedIndex = 0;
    }

    private void SelectRemoteBranch(object sender, SelectionChangedEventArgs e)
    {
        if (BranchInput is null)
            return;

        var label = Source?.Label ?? "";
        var remote = _remotes.Where(name => label.StartsWith(name + "/", StringComparison.Ordinal))
            .MaxBy(name => name.Length);
        var prefixLength = remote is null ? label.IndexOf('/') + 1 : remote.Length + 1;
        BranchInput.Text = _fixedSource?.Name ?? label[prefixLength..];
        UpdateConfirmation(sender, e);
    }

    private void FocusBranchName(object sender, RoutedEventArgs e)
    {
        BranchInput.Focus();
        BranchInput.SelectAll();
    }

    private void UpdateConfirmation(object sender, RoutedEventArgs e)
    {
        if (Confirm is not null)
            Confirm.IsEnabled = Source is not null && BranchName.Length > 0;
    }

    private void TrackBranch(object sender, RoutedEventArgs e) => DialogResult = true;
}
