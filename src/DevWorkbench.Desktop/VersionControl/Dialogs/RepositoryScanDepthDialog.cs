using System.Globalization;
using System.Windows;
using System.Windows.Controls;

namespace DevWorkbench.Desktop;

internal sealed class RepositoryScanDepthDialog : WorkbenchDialog
{
    internal int Depth { get; private set; }

    internal RepositoryScanDepthDialog(string workspacePath, int depth)
    {
        Title = UiText.Get("仓库扫描深度");
        Width = 425;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var panel = new StackPanel { Margin = new(22) };
        Content = panel;
        panel.Children.Add(new TextBlock
        {
            Text = workspacePath, ToolTip = workspacePath, TextTrimming = TextTrimming.CharacterEllipsis,
            FontWeight = FontWeights.SemiBold, Margin = new(0, 0, 0, 8)
        });
        var description = new TextBlock
        {
            Text = UiText.Get("仅对当前工作区生效。0 只扫描根目录，默认值 1 包含一级子目录。"),
            TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 12)
        };
        description.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
        panel.Children.Add(description);
        var input = new TextBox
        {
            Text = depth.ToString(CultureInfo.InvariantCulture), MinHeight = 31, Margin = new(0, 0, 0, 14)
        };
        panel.Children.Add(new Label { Content = UiText.Get("深度"), Target = input, Padding = new(0, 0, 0, 4) });
        panel.Children.Add(input);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(new Button
        {
            Content = UiText.Get("取消"), IsCancel = true, MinWidth = 76, Margin = new(0, 0, 8, 0)
        });
        var save = new Button { Content = UiText.Get("保存"), IsDefault = true, MinWidth = 76, Padding = new(12, 4, 12, 4) };
        save.SetResourceReference(StyleProperty, "PrimaryButton");
        actions.Children.Add(save);
        panel.Children.Add(actions);

        input.TextChanged += (_, _) => save.IsEnabled = TryReadDepth(out _);
        save.Click += (_, _) =>
        {
            if (TryReadDepth(out var value))
            {
                Depth = value;
                DialogResult = true;
            }
        };
        Loaded += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };

        bool TryReadDepth(out int value) =>
            int.TryParse(input.Text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out value);
    }
}
