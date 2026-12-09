using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class WorkspacePickerWindow : Window
{
    internal WorkspaceRecord? Selected => _results.SelectedItem as WorkspaceRecord;
    private readonly ListBox _results;

    internal WorkspacePickerWindow(WorkspaceRecord[] workspaces, DesktopSession session)
    {
        Title = "快速打开工作区";
        Width = 680;
        Height = 450;
        MinWidth = 420;
        MinHeight = 260;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var query = new TextBox { Padding = new(6, 4, 6, 4), Margin = new(0, 0, 0, 8) };
        var groups = new Dictionary<Guid, string>();
        foreach (var workspace in workspaces)
        {
            try { groups[workspace.Id] = session.ReadWorkspaceGroup(workspace.Id); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { groups[workspace.Id] = ""; }
        }
        var groupList = new ComboBox { MinWidth = 145, Margin = new(0, 0, 0, 8) };
        var groupName = new TextBox { MinWidth = 120, Margin = new(0, 0, 6, 0) };
        var saveGroup = new Button { Content = "保存分组", Padding = new(7, 2, 7, 2), Margin = new(0, 0, 6, 0) };
        var summarize = new Button { Content = "仓库统计", Padding = new(7, 2, 7, 2) };
        var summary = new TextBox { IsReadOnly = true, MaxHeight = 100, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed };
        var metadata = new StackPanel { Margin = new(0, 8, 0, 0) };
        var groupActions = new WrapPanel();
        groupActions.Children.Add(groupName);
        groupActions.Children.Add(saveGroup);
        groupActions.Children.Add(summarize);
        metadata.Children.Add(groupActions);
        metadata.Children.Add(summary);
        var closed = new CancellationTokenSource();
        Closed += (_, _) => closed.Cancel();
        var entries = new ListCollectionView(workspaces);
        _results = new ListBox
        {
            ItemsSource = entries, DisplayMemberPath = nameof(WorkspaceRecord.Path),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = 100
        };
        var state = new TextBlock { Foreground = System.Windows.Media.Brushes.DimGray, Margin = new(0, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center };
        var confirm = new Button { Content = "打开", IsDefault = true, MinWidth = 75 };
        var cancel = new Button { Content = "取消", IsCancel = true, MinWidth = 75, Margin = new(8, 0, 0, 0) };
        var actions = new DockPanel { Margin = new(0, 10, 0, 0) };
        DockPanel.SetDock(cancel, Dock.Right);
        DockPanel.SetDock(confirm, Dock.Right);
        actions.Children.Add(cancel);
        actions.Children.Add(confirm);
        actions.Children.Add(state);
        var panel = new DockPanel { Margin = new(15) };
        DockPanel.SetDock(query, Dock.Top);
        DockPanel.SetDock(groupList, Dock.Top);
        DockPanel.SetDock(actions, Dock.Bottom);
        DockPanel.SetDock(metadata, Dock.Bottom);
        panel.Children.Add(query);
        panel.Children.Add(groupList);
        panel.Children.Add(actions);
        panel.Children.Add(metadata);
        panel.Children.Add(_results);
        Content = panel;
        AutomationProperties.SetName(query, "按路径过滤工作区");
        AutomationProperties.SetAutomationId(query, "WorkspaceQuickFilter");
        AutomationProperties.SetAutomationId(_results, "WorkspaceQuickResults");
        AutomationProperties.SetAutomationId(confirm, "WorkspaceQuickOpen");
        AutomationProperties.SetName(groupList, "筛选工作区分组");
        AutomationProperties.SetName(groupName, "选中工作区的分组名称");
        AutomationProperties.SetAutomationId(groupName, "WorkspaceGroupName");
        AutomationProperties.SetAutomationId(saveGroup, "SaveWorkspaceGroup");
        AutomationProperties.SetAutomationId(summarize, "SummarizeWorkspace");
        AutomationProperties.SetAutomationId(summary, "WorkspaceRepositorySummary");

        query.TextChanged += (_, _) => Filter();
        groupList.SelectionChanged += (_, _) => Filter();
        _results.SelectionChanged += (_, _) => UpdateSelection();
        _results.MouseDoubleClick += (_, _) => Open();
        confirm.Click += (_, _) => Open();
        Loaded += (_, _) => query.Focus();
        saveGroup.Click += (_, _) =>
        {
            if (Selected is not { } workspace)
                return;
            try
            {
                var name = groupName.Text.Trim();
                session.RememberWorkspaceGroup(workspace.Id, name);
                groups[workspace.Id] = name;
                LoadGroups();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                state.Text = error.Message;
            }
        };
        summarize.Click += async (_, _) =>
        {
            if (Selected is not { Availability: WorkspaceAvailability.Available } workspace)
                return;

            summary.Visibility = Visibility.Visible;
            summary.Text = "正在读取仓库统计…";
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(closed.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            try
            {
                var repos = await Task.Run(() => VcsReader.Discover(workspace.Path, timeout.Token), timeout.Token);
                var statistics = new List<string>();
                foreach (var repo in repos)
                    statistics.Add(await VcsReader.RepositorySummaryAsync(repo, timeout.Token));
                if (!closed.IsCancellationRequested && Selected?.Id == workspace.Id)
                    summary.Text = statistics.Count == 0 ? "该工作区没有仓库。" : string.Join("\n", statistics);
            }
            catch (OperationCanceledException) when (closed.IsCancellationRequested) { }
            catch (OperationCanceledException) { summary.Text = "读取统计超时。"; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException
                or Win32Exception or System.Xml.XmlException) { summary.Text = error.Message; }
        };
        LoadGroups();

        void LoadGroups()
        {
            groupList.ItemsSource = new[] { "" }.Concat(groups.Values.Where(name => name.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
                .Select(name => new GroupFilter(name, name.Length > 0 ? name : "全部分组")).ToArray();
            groupList.SelectedIndex = 0;
        }

        void Filter()
        {
            var filter = query.Text.Trim();
            var group = (groupList.SelectedItem as GroupFilter)?.Name ?? "";
            entries.Filter = item => item is WorkspaceRecord workspace
                && workspace.Path.Contains(filter, StringComparison.OrdinalIgnoreCase)
                && (group.Length == 0 || group.Equals(groups[workspace.Id], StringComparison.OrdinalIgnoreCase));
            _results.SelectedIndex = _results.HasItems ? 0 : -1;
            UpdateSelection();
        }

        void Open()
        {
            if (Selected is not null)
                DialogResult = true;
        }

        void UpdateSelection()
        {
            confirm.IsEnabled = Selected is not null;
            saveGroup.IsEnabled = Selected is not null;
            summarize.IsEnabled = Selected?.Availability == WorkspaceAvailability.Available;
            groupName.Text = Selected is { } workspace ? groups[workspace.Id] : "";
            summary.Visibility = Visibility.Collapsed;
            state.Text = Selected?.Availability switch
            {
                WorkspaceAvailability.Available => "",
                WorkspaceAvailability.Missing => "目录缺失",
                WorkspaceAvailability.Replaced => "目录已被替换",
                WorkspaceAvailability.Inaccessible => "目录无法访问",
                _ => "没有匹配的工作区"
            };
        }
    }

    private sealed record GroupFilter(string Name, string Label)
    {
        public override string ToString() => Label;
    }
}
