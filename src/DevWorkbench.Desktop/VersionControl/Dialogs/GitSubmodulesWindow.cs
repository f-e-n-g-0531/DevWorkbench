using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace DevWorkbench.Desktop;

internal sealed class GitSubmodulesWindow : WorkbenchDialog
{
    internal GitSubmodule? Selected { get; private set; }

    internal GitSubmodulesWindow(VcsRepository repository, GitSubmodule[] modules)
    {
        Title = UiText.Get("子模块");
        Width = 800;
        MinWidth = 590;
        Height = 440;
        MinHeight = 260;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new DockPanel { Margin = new(16) };
        Content = layout;

        var context = new TextBlock
        {
            Text = repository.Path, TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = repository.Path, Margin = new(0, 0, 0, 8)
        };
        context.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
        DockPanel.SetDock(context, Dock.Top);
        layout.Children.Add(context);

        var buttons = new DockPanel { Margin = new(0, 8, 0, 0), LastChildFill = false };
        var close = new Button { Content = UiText.Get("关闭"), IsCancel = true, Padding = new(12, 4, 12, 4) };
        var open = new Button { Content = UiText.Get("打开子模块仓库"), IsDefault = true, IsEnabled = false,
            Padding = new(12, 4, 12, 4), Margin = new(0, 0, 8, 0) };
        open.SetResourceReference(StyleProperty, "PrimaryButton");
        DockPanel.SetDock(close, Dock.Right);
        DockPanel.SetDock(open, Dock.Right);
        buttons.Children.Add(close);
        buttons.Children.Add(open);
        DockPanel.SetDock(buttons, Dock.Bottom);
        layout.Children.Add(buttons);

        var list = new DataGrid
        {
            AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
            CanUserReorderColumns = false, SelectionMode = DataGridSelectionMode.Single, ItemsSource = modules
        };
        AddColumn("子模块相对路径", nameof(GitSubmodule.Path), new(1, DataGridLengthUnitType.Star));
        AddColumn("子模块状态", nameof(GitSubmodule.Status), 145);
        AddColumn("父仓库记录", nameof(GitSubmodule.Recorded), 136);
        AddColumn("当前检出", nameof(GitSubmodule.CheckedOut), 136);
        if (modules.Length == 0)
        {
            layout.Children.Add(new TextBlock
            {
                Text = UiText.Get("当前仓库没有子模块。"), HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }
        else
        {
            layout.Children.Add(list);
            list.SelectionChanged += (_, _) => open.IsEnabled = list.SelectedItem is GitSubmodule { Directory: not null };
            list.MouseDoubleClick += (_, e) =>
            {
                if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(list, source) is DataGridRow)
                    Open();
            };
            list.SelectedIndex = 0;
        }
        open.Click += (_, _) => Open();

        void AddColumn(string label, string property, DataGridLength width) =>
            list.Columns.Add(new DataGridTextColumn { Header = UiText.Get(label), Binding = new Binding(property), Width = width });

        void Open()
        {
            if (list.SelectedItem is GitSubmodule { Directory: not null } module)
            {
                Selected = module;
                DialogResult = true;
            }
        }
    }
}
