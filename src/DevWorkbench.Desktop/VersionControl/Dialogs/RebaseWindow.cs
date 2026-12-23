using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;

namespace DevWorkbench.Desktop;

internal sealed class RebaseWindow : WorkbenchDialog
{
    private readonly ObservableCollection<RebasePlanRow> _rows;
    internal RebaseStep[] Steps => _rows.Select(row => new RebaseStep(row.Commit.Id, row.Action, row.Message)).ToArray();

    internal RebaseWindow(RebasePlan plan)
    {
        Title = UiText.Get("交互式变基");
        Width = 745;
        Height = 480;
        MinWidth = 520;
        MinHeight = 335;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        _rows = new(plan.Commits.Select(commit => new RebasePlanRow(commit)));
        var grid = new DataGrid
        {
            ItemsSource = _rows, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
            CanUserSortColumns = false, CanUserReorderColumns = false, SelectionMode = DataGridSelectionMode.Single,
            Margin = new(0, 9, 0, 9)
        };
        grid.Columns.Add(new DataGridComboBoxColumn
        {
            Header = UiText.Get("动作"), Width = 115, ItemsSource = new[] { "pick", "reword", "edit", "squash", "fixup", "drop" },
            SelectedItemBinding = new Binding(nameof(RebasePlanRow.Action)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }
        });
        grid.Columns.Add(new DataGridTextColumn { Header = UiText.Get("提交"), Width = 100, IsReadOnly = true, Binding = new Binding("Abbreviation") });
        grid.Columns.Add(new DataGridTextColumn { Header = UiText.Get("说明"), Width = new(1, DataGridLengthUnitType.Star),
            IsReadOnly = true, Binding = new Binding("Commit.Subject") });
        grid.Columns.Add(new DataGridTextColumn { Header = UiText.Get("新提交说明（reword）"), Width = new(1, DataGridLengthUnitType.Star),
            Binding = new Binding(nameof(RebasePlanRow.Message)) { UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged } });

        var panel = new DockPanel { Margin = new(15) };
        var start = plan.Base is { } baseCommit ? baseCommit[..10] : UiText.Get("（根提交）");
        var label = new TextBlock { Text = UiText.Format("{0} · 基于 {1} 重排 {2} 条提交", plan.Branch, start, plan.Commits.Length) };
        panel.Children.Add(label);
        DockPanel.SetDock(label, Dock.Top);
        var buttons = new DockPanel();
        DockPanel.SetDock(buttons, Dock.Bottom);
        var up = new Button { Content = UiText.Get("上移"), Padding = new(8, 3, 8, 3), Margin = new(0, 0, 6, 0) };
        var down = new Button { Content = UiText.Get("下移"), Padding = new(8, 3, 8, 3) };
        var apply = new Button { Content = UiText.Get("开始变基"), Padding = new(8, 3, 8, 3), IsDefault = true };
        apply.SetResourceReference(StyleProperty, "PrimaryButton");
        var cancel = new Button { Content = UiText.Get("取消"), Padding = new(8, 3, 8, 3), IsCancel = true, Margin = new(8, 0, 0, 0) };
        DockPanel.SetDock(cancel, Dock.Right);
        DockPanel.SetDock(apply, Dock.Right);
        DockPanel.SetDock(up, Dock.Left);
        DockPanel.SetDock(down, Dock.Left);
        buttons.Children.Add(cancel);
        buttons.Children.Add(apply);
        buttons.Children.Add(up);
        buttons.Children.Add(down);
        buttons.Children.Add(new TextBlock());
        AutomationProperties.SetAutomationId(grid, "RebasePlan");
        up.Click += (_, _) => Move(-1);
        down.Click += (_, _) => Move(1);
        apply.Click += (_, _) =>
        {
            grid.CommitEdit(DataGridEditingUnit.Cell, true);
            grid.CommitEdit(DataGridEditingUnit.Row, true);
            DialogResult = true;
        };
        panel.Children.Add(buttons);
        panel.Children.Add(grid);
        Content = panel;

        void Move(int offset)
        {
            var from = grid.SelectedIndex;
            var to = from + offset;
            if (from < 0 || to < 0 || to >= _rows.Count)
                return;
            grid.CommitEdit(DataGridEditingUnit.Cell, true);
            _rows.Move(from, to);
            grid.SelectedIndex = to;
            grid.ScrollIntoView(_rows[to]);
        }
    }

    private sealed class RebasePlanRow(RebaseCommit commit)
    {
        public RebaseCommit Commit { get; } = commit;
        public string Abbreviation => Commit.Id[..10];
        public string Action { get; set; } = "pick";
        public string Message { get; set; } = "";
    }
}

internal sealed class RewordCommitDialog : WorkbenchDialog
{
    private readonly TextBox _message;
    internal string Message => _message.Text;

    internal RewordCommitDialog(string summary, string message)
    {
        Title = UiText.Get("修改提交说明");
        Width = 560;
        SizeToContent = SizeToContent.Height;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new(20) };
        Content = panel;
        panel.Children.Add(new TextBlock { Text = summary, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 9) });
        _message = new TextBox
        {
            Text = message, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 110, MaxHeight = 280,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new(7)
        };
        AutomationProperties.SetName(_message, UiText.Get("说明"));
        panel.Children.Add(_message);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new(0, 12, 0, 0) };
        var apply = new Button { Content = UiText.Get("开始变基"), IsDefault = true, IsEnabled = !string.IsNullOrWhiteSpace(message) };
        apply.SetResourceReference(StyleProperty, "PrimaryButton");
        _message.TextChanged += (_, _) => apply.IsEnabled = !string.IsNullOrWhiteSpace(Message);
        apply.Click += (_, _) => DialogResult = true;
        buttons.Children.Add(apply);
        buttons.Children.Add(new Button { Content = UiText.Get("取消"), IsCancel = true, Margin = new(8, 0, 0, 0) });
        panel.Children.Add(buttons);
        Loaded += (_, _) => _message.Focus();
    }
}
