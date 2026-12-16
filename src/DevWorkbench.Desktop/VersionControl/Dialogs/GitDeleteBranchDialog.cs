using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace DevWorkbench.Desktop;

internal sealed class GitDeleteBranchDialog : WorkbenchDialog
{
    private readonly ComboBox _branches = new() { DisplayMemberPath = nameof(GitBranchDeletion.Label) };
    private readonly CheckBox _deleteUpstream = new() { Margin = new(0, 7, 0, 0) };
    private readonly TextBlock _upstreamLabel = new() { TextWrapping = TextWrapping.Wrap };

    internal GitBranchDeletion? Choice => _branches.SelectedItem as GitBranchDeletion;
    internal bool DeleteUpstream => _deleteUpstream.IsChecked == true;

    internal GitDeleteBranchDialog(GitBranchDeletion[] choices, bool fixedBranch)
    {
        Title = UiText.Get("删除分支");
        Width = 500;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var surface = new DockPanel { Margin = new(22) };
        Content = surface;
        var icon = new WorkbenchIcon
        {
            Data = (Geometry)FindResource("IconBranch"),
            Width = 24, Height = 24, HorizontalAlignment = HorizontalAlignment.Center
        };
        icon.SetResourceReference(ForegroundProperty, "WorkbenchAccent");
        var emblem = new Border
        {
            Child = icon, Width = 44, Height = 44, CornerRadius = new(22),
            Margin = new(0, 0, 16, 0), VerticalAlignment = VerticalAlignment.Top
        };
        emblem.SetResourceReference(Border.BackgroundProperty, "WorkbenchSelected");
        DockPanel.SetDock(emblem, Dock.Left);
        surface.Children.Add(emblem);

        var panel = new StackPanel();
        surface.Children.Add(panel);
        var description = new TextBlock
        {
            Text = UiText.Get("从仓库中删除本地分支。"),
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 12)
        };
        description.SetResourceReference(ForegroundProperty, "WorkbenchMuted");
        panel.Children.Add(description);

        var branchField = new DockPanel();
        panel.Children.Add(branchField);
        var label = new Label { Content = UiText.Get("分支"), Padding = new(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(label, Dock.Left);
        branchField.Children.Add(label);
        if (fixedBranch)
            branchField.Children.Add(new TextBlock { Text = choices[0].Label, TextWrapping = TextWrapping.Wrap });
        else
        {
            _branches.MinHeight = 28;
            _branches.SetResourceReference(StyleProperty, "CompactComboBox");
            AutomationProperties.SetAutomationId(_branches, "GitActionChoice");
            label.Target = _branches;
            branchField.Children.Add(_branches);
        }
        AutomationProperties.SetAutomationId(_deleteUpstream, "GitActionOption");
        _deleteUpstream.Content = _upstreamLabel;
        panel.Children.Add(_deleteUpstream);
        _branches.SelectionChanged += (_, _) => UpdateUpstreamOption();
        _branches.ItemsSource = choices;
        _branches.SelectedIndex = 0;
        UpdateUpstreamOption();

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 14, 0, 0) };
        panel.Children.Add(buttons);
        var confirm = new Button { Content = UiText.Get("删除"), IsDefault = true, MinWidth = 70 };
        AutomationProperties.SetAutomationId(confirm, "GitActionConfirm");
        confirm.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(confirm);
        var cancel = new Button { Content = UiText.Get("取消"), IsCancel = true, MinWidth = 70, Margin = new(8, 0, 0, 0) };
        buttons.Children.Add(cancel);
        Loaded += (_, _) =>
        {
            if (fixedBranch)
                cancel.Focus();
            else
                _branches.Focus();
        };
    }

    private void UpdateUpstreamOption()
    {
        var upstream = Choice?.Upstream;
        _deleteUpstream.IsChecked = false;
        _deleteUpstream.Visibility = upstream is null ? Visibility.Collapsed : Visibility.Visible;
        _upstreamLabel.Text = upstream is null ? "" : UiText.Format("同时删除远端分支 {0}", upstream.Target.Label);
    }
}
