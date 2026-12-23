using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class RevisionPickerWindow : WorkbenchDialog
{
    private readonly ComboBox _from = new() { IsEditable = true, MinHeight = 29 };
    private readonly ComboBox _to = new() { IsEditable = true, MinHeight = 29 };

    internal string From => _from.Text.Trim();
    internal string To => _to.Text.Trim();

    internal RevisionPickerWindow(VcsRepository repository, string start, string target, string[] choices)
    {
        Title = UiText.Get("比较版本");
        _from.SetResourceReference(StyleProperty, "CompactComboBox");
        _to.SetResourceReference(StyleProperty, "CompactComboBox");
        Width = 510;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new(18) };
        Content = panel;
        _from.ItemsSource = _to.ItemsSource = choices;
        _from.Text = start;
        _to.Text = target;
        AutomationProperties.SetAutomationId(_from, "RevisionFrom");
        AutomationProperties.SetAutomationId(_to, "RevisionTo");
        var type = repository.Kind == RepositoryKind.Git ? UiText.Get("提交、分支或标签") : UiText.Get("修订号");
        panel.Children.Add(new Label { Content = UiText.Format("基准{0}", type), Target = _from });
        panel.Children.Add(_from);
        panel.Children.Add(new Label { Content = UiText.Format("目标{0}", type), Target = _to, Margin = new(0, 6, 0, 0) });
        panel.Children.Add(_to);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new(0, 15, 0, 0) };
        var swap = new Button { Content = UiText.Get("交换"), Padding = new(12, 4, 12, 4), Margin = new(0, 0, 8, 0) };
        AutomationProperties.SetAutomationId(swap, "SwapRevisions");
        swap.Click += (_, _) => (_from.Text, _to.Text) = (_to.Text, _from.Text);
        buttons.Children.Add(swap);
        buttons.Children.Add(new Button { Content = UiText.Get("取消"), IsCancel = true, Padding = new(12, 4, 12, 4), Margin = new(0, 0, 8, 0) });
        var compare = new Button { Content = UiText.Get("比较"), IsDefault = true, Padding = new(12, 4, 12, 4) };
        compare.SetResourceReference(StyleProperty, "PrimaryButton");
        AutomationProperties.SetAutomationId(compare, "CompareRevisions");
        compare.Click += (_, _) => { if (From.Length > 0 && To.Length > 0) DialogResult = true; };
        buttons.Children.Add(compare);
        panel.Children.Add(buttons);
    }
}
