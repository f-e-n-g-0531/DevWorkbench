using System.Windows;
using System.Windows.Controls;

namespace DevWorkbench.Desktop;

internal sealed class WorkbenchMessage : WorkbenchDialog
{
    private MessageBoxResult _result;

    private WorkbenchMessage(Window? owner, string message, string title, MessageBoxButton buttons,
        MessageBoxImage image, MessageBoxResult defaultResult)
    {
        if (owner is { IsVisible: true })
            Owner = owner;
        Title = title;
        ShowInTaskbar = false;
        WindowStartupLocation = Owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Width = 500;
        SizeToContent = SizeToContent.Height;
        var choices = buttons switch
        {
            MessageBoxButton.YesNo => new[] { MessageBoxResult.Yes, MessageBoxResult.No },
            MessageBoxButton.OKCancel => new[] { MessageBoxResult.OK, MessageBoxResult.Cancel },
            _ => new[] { MessageBoxResult.OK }
        };
        _result = choices[^1];
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var root = new DockPanel { Margin = new Thickness(20) };
        DockPanel.SetDock(actions, Dock.Bottom);
        root.Children.Add(actions);
        var body = new DockPanel { Margin = new Thickness(0, 0, 0, 19) };
        var symbol = new TextBlock
        {
            Text = image is MessageBoxImage.Error or MessageBoxImage.Warning ? "!" : "?",
            FontWeight = FontWeights.SemiBold, FontSize = 21, Width = 24,
            Margin = new Thickness(0, 0, 12, 0), TextAlignment = TextAlignment.Center
        };
        symbol.SetResourceReference(TextBlock.ForegroundProperty,
            image is MessageBoxImage.Error or MessageBoxImage.Warning ? "WorkbenchWarning" : "WorkbenchAccent");
        body.Children.Add(symbol);
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
        body.Children.Add(new ScrollViewer { Content = text, MaxHeight = 310, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        root.Children.Add(body);
        Content = root;

        foreach (var choice in choices)
        {
            var button = new Button
            {
                Content = UiText.Get(choice switch
                {
                    MessageBoxResult.Yes => "是", MessageBoxResult.No => "否",
                    MessageBoxResult.Cancel => "取消", _ => "确定"
                }),
                MinWidth = 82, Margin = new Thickness(8, 0, 0, 0),
                IsDefault = choice == (defaultResult == MessageBoxResult.None ? choices[0] : defaultResult),
                IsCancel = choice == choices[^1]
            };
            if (button.IsDefault)
            {
                button.SetResourceReference(StyleProperty, "PrimaryButton");
                Loaded += (_, _) => button.Focus();
            }
            button.Click += (_, _) => { _result = choice; DialogResult = true; };
            actions.Children.Add(button);
        }
    }

    internal static MessageBoxResult Show(Window? owner, string message, string title, MessageBoxButton buttons,
        MessageBoxImage image, MessageBoxResult defaultResult = MessageBoxResult.None)
    {
        var dialog = new WorkbenchMessage(owner, message, title, buttons, image, defaultResult);
        dialog.ShowDialog();
        return dialog._result;
    }

    internal static MessageBoxResult Show(string message, string title, MessageBoxButton buttons, MessageBoxImage image) =>
        Show(null, message, title, buttons, image);
}
