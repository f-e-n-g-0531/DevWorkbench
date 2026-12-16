using System.Windows;
using System.Windows.Media;

namespace DevWorkbench.Desktop;

internal sealed partial class GitCreateTagDialog : WorkbenchDialog
{
    internal string TagName => TagInput.Text.Trim();
    internal string Message => MessageInput.Text.ReplaceLineEndings("\n");
    internal string? Remote => PushAfterCreate.IsChecked == true ? PushRemote.SelectedItem as string : null;

    internal GitCreateTagDialog(string sourceLabel, string sourceIcon, string[] remotes, string? preferredRemote)
    {
        InitializeComponent();
        SourceLabel.Text = sourceLabel;
        SourceIcon.Data = (Geometry)FindResource(sourceIcon);
        PushRemote.ItemsSource = remotes;
        PushRemote.SelectedItem = remotes.FirstOrDefault(remote => remote == preferredRemote)
            ?? remotes.FirstOrDefault(remote => remote == "origin") ?? remotes.FirstOrDefault();
        PushOptions.Visibility = remotes.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        PushAfterCreate.IsChecked = remotes.Length > 0;
    }

    private void FocusTagName(object sender, RoutedEventArgs e) => TagInput.Focus();

    private void UpdateConfirmation(object sender, RoutedEventArgs e)
    {
        if (Confirm is null)
            return;

        var push = PushAfterCreate.IsChecked == true;
        Confirm.Content = UiText.Get(push ? "创建并推送" : "创建");
        Confirm.IsEnabled = TagName.Length > 0 && (!push || Remote is not null);
    }

    private void CreateTag(object sender, RoutedEventArgs e) => DialogResult = true;
}
