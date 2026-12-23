using System.ComponentModel;
using System.IO;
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
    private readonly CheckBox _forceLocal = new() { Margin = new(0, 10, 0, 0) };
    private readonly TextBlock _mergeStatus = new() { Margin = new(0, 10, 0, 0), TextWrapping = TextWrapping.Wrap };
    private readonly Button _confirm = new() { IsDefault = true, MinWidth = 70 };
    private CancellationTokenSource? _check;
    private bool _unmerged;

    internal GitBranchDeletion? Choice => _branches.SelectedItem as GitBranchDeletion;
    internal bool DeleteUpstream => _deleteUpstream.IsChecked == true;
    internal bool ForceLocal => _forceLocal.IsChecked == true;

    internal GitDeleteBranchDialog(VcsRepository repository, GitBranchDeletion[] choices, bool fixedBranch)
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
        AutomationProperties.SetAutomationId(_mergeStatus, "GitBranchMergeStatus");
        AutomationProperties.SetLiveSetting(_mergeStatus, AutomationLiveSetting.Polite);
        panel.Children.Add(_mergeStatus);
        AutomationProperties.SetAutomationId(_forceLocal, "GitForceDeleteLocal");
        _forceLocal.Content = UiText.Get("强制删除本地分支");
        _forceLocal.Checked += (_, _) => UpdateConfirm();
        _forceLocal.Unchecked += (_, _) => UpdateConfirm();
        panel.Children.Add(_forceLocal);
        var warning = new TextBlock
        {
            Text = UiText.Get("强制删除会跳过合并检查，分支独有的提交可能难以找回。"),
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 4, 0, 0)
        };
        warning.SetResourceReference(ForegroundProperty, "WorkbenchWarning");
        panel.Children.Add(warning);
        AutomationProperties.SetAutomationId(_deleteUpstream, "GitActionOption");
        _deleteUpstream.Content = _upstreamLabel;
        panel.Children.Add(_deleteUpstream);
        _branches.SelectionChanged += async (_, _) => await UpdateSelectionAsync(repository);
        Closed += (_, _) => { _check?.Cancel(); _check = null; };
        _branches.ItemsSource = choices;
        _branches.SelectedIndex = 0;

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 14, 0, 0) };
        panel.Children.Add(buttons);
        AutomationProperties.SetAutomationId(_confirm, "GitActionConfirm");
        _confirm.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(_confirm);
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

    private async Task UpdateSelectionAsync(VcsRepository repository)
    {
        _check?.Cancel();
        _check = null;
        _forceLocal.IsChecked = false;
        var upstream = Choice?.Upstream;
        _deleteUpstream.IsChecked = false;
        _deleteUpstream.Visibility = upstream is null ? Visibility.Collapsed : Visibility.Visible;
        _upstreamLabel.Text = upstream is null ? "" : UiText.Format("同时删除远端分支 {0}", upstream.Target.Label);
        _confirm.Content = UiText.Get("删除");
        _confirm.IsEnabled = false;
        if (Choice is not { } choice)
            return;

        using var check = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        _check = check;
        _mergeStatus.Text = UiText.Get("正在检查合并状态…");
        _mergeStatus.SetResourceReference(ForegroundProperty, "WorkbenchMuted");
        int? count;
        try
        {
            count = await GitBranches.UnmergedCommitCountAsync(repository, choice, check.Token);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            count = null;
        }
        if (_check != check)
            return;
        _check = null;
        _unmerged = count > 0;
        _mergeStatus.Text = count switch
        {
            null => UiText.Get("无法确认合并状态。普通删除时 Git 会再次检查。"),
            0 => UiText.Format("所有提交均已合入 {0}。", choice.ComparisonRef!.Label),
            _ => UiText.Format("有 {0} 个提交尚未合入 {1}。如确定要删除，请勾选“强制删除本地分支”。", count, choice.ComparisonRef!.Label)
        };
        _mergeStatus.SetResourceReference(ForegroundProperty, count == 0 ? "WorkbenchMuted" : "WorkbenchWarning");
        UpdateConfirm();
    }

    private void UpdateConfirm()
    {
        _confirm.Content = UiText.Get(ForceLocal ? "强制删除" : "删除");
        _confirm.IsEnabled = Choice is not null && _check is null && (!_unmerged || ForceLocal);
    }
}
