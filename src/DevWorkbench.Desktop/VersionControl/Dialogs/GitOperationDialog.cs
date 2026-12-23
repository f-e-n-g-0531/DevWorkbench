using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace DevWorkbench.Desktop;

internal sealed class GitOperationDialog : WorkbenchDialog
{
    private sealed record PushDestination(GitRemoteBranch Branch, bool IsDefault)
    {
        public string Label => IsDefault ? UiText.Format("默认 ({0})", Branch.Label) : Branch.Label;
    }

    internal GitRemoteRequest? Request { get; private set; }
    internal string Message => _message.Text.Trim();
    internal bool IncludeNewFiles => _includeNewFiles.IsChecked == true;

    private readonly TextBox _message = new() { Tag = UiText.Get("贮藏说明（可选）"), Padding = new(7, 4, 7, 4) };
    private readonly CheckBox _includeNewFiles = new() { Content = UiText.Get("包含新文件"), IsChecked = true };

    internal GitOperationDialog(GitAction action, GitRepositoryState state, GitLocalBranch? branch = null,
        GitRemoteBranch? remoteBranch = null)
    {
        var (title, description, iconResource) = action switch
        {
            GitAction.Fetch => (UiText.Get("获取"), UiText.Get("从远端仓库获取最新变更"), "IconFetch"),
            GitAction.Pull => (UiText.Get("拉取"), UiText.Get("把远端分支的变更整合到当前本地分支"), "IconPull"),
            GitAction.Push => (UiText.Get("推送"), UiText.Get("将本地分支推送到远端仓库"), "IconPush"),
            GitAction.SaveStash => (UiText.Get("保存贮藏"), UiText.Get("将工作区的本地改动保存到新的贮藏"), "IconStash"),
            _ => throw new InvalidDataException(UiText.Get("不支持此 Git 操作。"))
        };
        Title = title;
        Width = action == GitAction.SaveStash ? 570 : 520;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var surface = new Border { BorderThickness = new(1), CornerRadius = new(8) };
        surface.SetResourceReference(Border.BackgroundProperty, "WorkbenchSidebar");
        surface.SetResourceReference(Border.BorderBrushProperty, "WorkbenchLine");
        var layout = new Grid();
        surface.Child = layout;
        Content = surface;

        var body = new Grid { Margin = new(23, 24, 20, 18) };
        body.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        body.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        layout.Children.Add(body);

        var icon = new WorkbenchIcon
        {
            Data = (Geometry)FindResource(iconResource), Width = 24, Height = 24,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        var emblem = new Border
        {
            Width = 51, Height = 51, CornerRadius = new(26), BorderThickness = new(1),
            Margin = new(0, 3, 18, 0), VerticalAlignment = VerticalAlignment.Top, Child = icon
        };
        emblem.SetResourceReference(Border.BackgroundProperty, "WorkbenchSelected");
        emblem.SetResourceReference(Border.BorderBrushProperty, "WorkbenchAccent");
        body.Children.Add(emblem);

        var panel = new StackPanel();
        Grid.SetColumn(panel, 1);
        body.Children.Add(panel);
        var heading = new StackPanel { Margin = new(0, 0, 12, 11), Background = Brushes.Transparent };
        heading.Children.Add(new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold });
        var detail = new TextBlock { Text = description, Margin = new(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
        heading.Children.Add(detail);
        heading.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                DragMove();
        };
        panel.Children.Add(heading);

        var close = new Button
        {
            Content = (Geometry)FindResource("IconClose"), ContentTemplate = (DataTemplate)FindResource("IconOnlyContent"),
            Padding = new(5, 0, 5, 0), Margin = new(0, 4, 5, 0),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, ToolTip = UiText.Get("关闭")
        };
        close.SetResourceReference(StyleProperty, "ToolbarButton");
        AutomationProperties.SetName(close, UiText.Get("关闭"));
        close.Click += (_, _) => DialogResult = false;
        layout.Children.Add(close);

        var form = new Grid();
        form.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        form.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        panel.Children.Add(form);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 13, 0, 0)
        };
        var confirm = new Button { Content = title, IsDefault = true, MinWidth = 64 };
        confirm.SetResourceReference(StyleProperty, "PrimaryButton");
        AutomationProperties.SetAutomationId(confirm, "GitActionConfirm");
        buttons.Children.Add(confirm);
        buttons.Children.Add(new Button { Content = UiText.Get("取消"), IsCancel = true, MinWidth = 64, Margin = new(8, 0, 0, 0) });
        panel.Children.Add(buttons);

        var primary = Combo("GitActionChoice");
        var secondary = Combo("GitActionBranch");
        var defaultRemote = state.Remotes.Contains(state.UpstreamRemote, StringComparer.Ordinal)
            ? state.UpstreamRemote : state.Remotes.FirstOrDefault(remote => remote == "origin") ?? state.Remotes.FirstOrDefault();
        switch (action)
        {
            case GitAction.Fetch:
            {
                var all = new CheckBox { Content = UiText.Get("获取所有远端"), IsChecked = true };
                AddField(primary, UiText.Get("远端"));
                AddOption(all, "GitActionOption");
                primary.ItemsSource = state.Remotes;
                primary.SelectedItem = defaultRemote;
                all.Checked += (_, _) => primary.IsEnabled = false;
                all.Unchecked += (_, _) => primary.IsEnabled = true;
                primary.IsEnabled = false;
                confirm.IsEnabled = state.Remotes.Length > 0;
                confirm.Click += (_, _) =>
                {
                    var selectedRemote = primary.SelectedItem as string;
                    if (all.IsChecked != true && selectedRemote is null)
                        return;
                    Request = new GitFetchRequest(all.IsChecked == true ? null : selectedRemote);
                    DialogResult = true;
                };
                Loaded += (_, _) => all.Focus();
                break;
            }
            case GitAction.Pull:
            {
                var strategy = new ComboBox
                {
                    ItemsSource = new[] { UiText.Get("仅快进"), UiText.Get("合并"), UiText.Get("变基") },
                    SelectedIndex = 0
                };
                var autostash = new CheckBox { Content = UiText.Get("临时贮藏并重新应用本地变更"), IsChecked = true };
                AddField(primary, UiText.Get("远端"));
                secondary.DisplayMemberPath = nameof(GitRemoteBranch.Label);
                AddField(secondary, UiText.Get("分支"));
                AddField(new TextBlock { Text = state.Branch, VerticalAlignment = VerticalAlignment.Center }, UiText.Get("拉取到"));
                AutomationProperties.SetAutomationId(strategy, "GitActionOption");
                AddField(strategy, UiText.Get("拉取策略"));
                AddOption(autostash, "GitPullAutostash");
                primary.SelectionChanged += (_, _) => SelectPullBranches();
                secondary.SelectionChanged += (_, _) => confirm.IsEnabled = secondary.SelectedItem is GitRemoteBranch;
                primary.ItemsSource = state.Remotes;
                primary.SelectedItem = remoteBranch?.Remote ?? defaultRemote;
                primary.IsEnabled = remoteBranch is null;
                secondary.IsEnabled = remoteBranch is null;
                confirm.IsEnabled = secondary.SelectedItem is GitRemoteBranch;
                confirm.Click += (_, _) =>
                {
                    if (secondary.SelectedItem is not GitRemoteBranch source)
                        return;
                    Request = new GitPullRequest(source, (GitPullStrategy)strategy.SelectedIndex, autostash.IsChecked == true);
                    DialogResult = true;
                };
                Loaded += (_, _) => primary.Focus();
                break;
            }
            case GitAction.Push:
            {
                var tags = new CheckBox { Content = UiText.Get("推送所有标签") };
                var force = new CheckBox { Content = UiText.Get("强制推送（带租约）") };
                primary.DisplayMemberPath = nameof(GitLocalBranch.Name);
                secondary.DisplayMemberPath = nameof(PushDestination.Label);
                AddField(primary, UiText.Get("分支"));
                AddField(secondary, UiText.Get("推送到"));
                AddOption(tags, "GitActionOption");
                AddOption(force, "GitPushForce");
                primary.SelectionChanged += (_, _) => SelectPushTargets();
                secondary.SelectionChanged += (_, _) => confirm.IsEnabled = secondary.SelectedItem is PushDestination;
                primary.ItemsSource = branch is null ? state.LocalBranches : new[] { branch };
                primary.SelectedItem = branch ?? state.CurrentBranch ?? state.LocalBranches.FirstOrDefault();
                primary.IsEnabled = branch is null;
                secondary.IsEnabled = remoteBranch is null;
                confirm.IsEnabled = secondary.SelectedItem is PushDestination;
                confirm.Click += (_, _) =>
                {
                    if (primary.SelectedItem is not GitLocalBranch source || secondary.SelectedItem is not PushDestination target)
                        return;
                    Request = new GitPushRequest(source, target.Branch, tags.IsChecked == true, force.IsChecked == true);
                    DialogResult = true;
                };
                Loaded += (_, _) => primary.Focus();
                break;
            }
            case GitAction.SaveStash:
                _message.SetResourceReference(StyleProperty, "HintTextBox");
                AutomationProperties.SetAutomationId(_message, "GitActionInput");
                AddField(_message, UiText.Get("说明"));
                AddOption(_includeNewFiles, "GitActionOption");
                var hint = new TextBlock { Text = UiText.Get("勾选后，刚创建的文件也会随本次贮藏保存。"), Margin = new(20, 0, 0, 0) };
                hint.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
                AddField(hint);
                confirm.Click += (_, _) => DialogResult = true;
                Loaded += (_, _) => _message.Focus();
                break;
        }

        ComboBox Combo(string id)
        {
            var combo = new ComboBox { MinHeight = 27, MaxDropDownHeight = 280 };
            combo.SetResourceReference(StyleProperty, "CompactComboBox");
            AutomationProperties.SetAutomationId(combo, id);
            return combo;
        }

        void AddOption(CheckBox option, string id)
        {
            AutomationProperties.SetAutomationId(option, id);
            option.MinHeight = 20;
            AddField(option);
        }

        void AddField(UIElement field, string? text = null)
        {
            var row = form.RowDefinitions.Count;
            form.RowDefinitions.Add(new() { Height = GridLength.Auto });
            if (text is not null)
            {
                var label = new Label
                {
                    Content = text, Target = field, HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Center, Padding = new(0), Margin = new(0, 0, 8, 4)
                };
                Grid.SetRow(label, row);
                form.Children.Add(label);
            }
            if (field is FrameworkElement element && field is not TextBlock)
                element.Margin = new(0, 0, 0, 4);
            Grid.SetRow(field, row);
            Grid.SetColumn(field, 1);
            form.Children.Add(field);
        }

        void SelectPullBranches()
        {
            if (remoteBranch is not null)
            {
                secondary.ItemsSource = new[] { remoteBranch };
                secondary.SelectedItem = remoteBranch;
                return;
            }
            if (primary.SelectedItem is not string remote)
                return;
            var options = state.RemoteBranches(remote).ToList();
            var upstream = state.CurrentBranch;
            var tracked = upstream?.UpstreamRemote == remote && IsBranchRef(upstream.UpstreamRef);
            var preferred = tracked ? upstream!.UpstreamRef : $"refs/heads/{state.Branch}";
            if (options.All(branch => branch.Ref != preferred) && (tracked || options.Count == 0 && state.UsesDefaultFetch(remote)))
                options.Add(new(remote, preferred));
            secondary.ItemsSource = options;
            secondary.SelectedItem = options.FirstOrDefault(branch => branch.Ref == preferred);
        }

        void SelectPushTargets()
        {
            if (remoteBranch is not null)
            {
                secondary.ItemsSource = new[] { new PushDestination(remoteBranch, false) };
                secondary.SelectedIndex = 0;
                return;
            }
            if (primary.SelectedItem is not GitLocalBranch source)
                return;
            var localRef = $"refs/heads/{source.Name}";
            var tracked = state.Remotes.Contains(source.UpstreamRemote, StringComparer.Ordinal) && IsBranchRef(source.UpstreamRef);
            var preferredRemote = tracked ? source.UpstreamRemote : defaultRemote;
            var preferredRef = tracked ? source.UpstreamRef : localRef;
            var targets = new List<PushDestination>();
            foreach (var remote in state.Remotes)
            {
                var branches = state.RemoteBranches(remote).ToList();
                // A same-name destination on a remapped remote may create a new branch.
                var canDefault = tracked || state.UsesDefaultFetch(remote) || branches.Any(branch => branch.Ref == localRef);
                if (branches.All(branch => branch.Ref != localRef))
                    branches.Add(new(remote, localRef));
                if (remote == preferredRemote && branches.All(branch => branch.Ref != preferredRef))
                    branches.Add(new(remote, preferredRef));
                targets.AddRange(branches.Select(branch => new PushDestination(branch, canDefault && remote == preferredRemote && branch.Ref == preferredRef)));
            }
            secondary.ItemsSource = targets.OrderByDescending(target => target.IsDefault).ToArray();
            secondary.SelectedItem = targets.FirstOrDefault(target => target.IsDefault);
        }

        static bool IsBranchRef(string name) => name.StartsWith("refs/heads/", StringComparison.Ordinal);
    }
}
