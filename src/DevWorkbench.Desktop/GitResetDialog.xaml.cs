using System.Windows;
using System.Windows.Input;

namespace DevWorkbench.Desktop;

internal sealed partial class GitResetDialog : WorkbenchDialog
{
    private sealed record ResetChoice(GitResetMode Mode, string Description, Key Key)
    {
        public string Label => Mode.ToString();
        public string Shortcut => Key.ToString();
    }

    private readonly ResetChoice[] _modes =
    [
        new(GitResetMode.Soft, UiText.Get("保留工作区和暂存区"), Key.S),
        new(GitResetMode.Mixed, UiText.Get("保留工作区，重置暂存区"), Key.M),
        new(GitResetMode.Hard, UiText.Get("丢弃本地未提交改动"), Key.H)
    ];

    internal GitResetMode Mode => (GitResetMode)ModePicker.SelectedValue;

    internal GitResetDialog(string branch, VcsCommit commit)
    {
        InitializeComponent();
        Description.Text = UiText.Format("将「{0}」的 HEAD 移到所选提交。", branch);
        BranchLabel.Text = branch;
        BranchLabel.ToolTip = branch;
        RevisionLabel.Text = $"{commit.Abbreviation}  {commit.Subject}";
        RevisionLabel.ToolTip = $"{commit.Id}  {commit.Subject}";
        ModePicker.ItemsSource = _modes;
        ModePicker.SelectedValue = GitResetMode.Mixed;
    }

    private void SelectModeByKey(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || _modes.FirstOrDefault(mode => mode.Key == e.Key) is not { } selection)
            return;
        ModePicker.SelectedItem = selection;
        ModePicker.IsDropDownOpen = false;
        e.Handled = true;
    }

    private void FocusCancel(object sender, RoutedEventArgs e) => Cancel.Focus();

    private void ResetBranch(object sender, RoutedEventArgs e) => DialogResult = true;
}
