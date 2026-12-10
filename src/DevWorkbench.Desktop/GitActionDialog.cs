using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace DevWorkbench.Desktop;

internal sealed class GitActionDialog : WorkbenchDialog
{
    private readonly ComboBox _choices = new();
    private readonly TextBox _input = new();
    private readonly TextBox _extra = new();
    private readonly CheckBox _option = new();
    private readonly Button _confirm = new() { Content = UiText.Get("执行"), IsDefault = true, MinWidth = 76, Padding = new(12, 4, 12, 4) };

    internal GitChoice? Choice => _choices.SelectedItem as GitChoice;
    internal string Input => _input.Text.Trim();
    internal string Extra => _extra.Text.Trim();
    internal bool Option => _option.IsChecked == true;

    internal GitActionDialog(string title, string context, GitChoice[]? choices, string? preferred,
        string? inputLabel, string? extraLabel, string? optionLabel, bool inputRequired, string? initialInput = null)
    {
        Title = title;
        _confirm.SetResourceReference(StyleProperty, "PrimaryButton");
        _choices.SetResourceReference(StyleProperty, "CompactComboBox");
        Width = 475;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new(22) };
        Content = panel;
        if (context.Length > 0)
        {
            var summary = new TextBlock { Text = context, TextWrapping = TextWrapping.Wrap, Margin = new(0, 0, 0, 14) };
            summary.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
            panel.Children.Add(summary);
        }
        if (choices is not null)
        {
            _choices.ItemsSource = choices;
            _choices.SelectedItem = choices.FirstOrDefault(item => item.Value == preferred) ?? choices.FirstOrDefault();
            AddField(UiText.Get("目标"), _choices, "GitActionChoice");
        }
        if (inputLabel is not null)
        {
            _input.Text = initialInput ?? "";
            AddField(inputLabel, _input, "GitActionInput");
        }
        if (extraLabel is not null)
            AddField(extraLabel, _extra, "GitActionExtra");
        if (optionLabel is not null)
        {
            _option.Content = optionLabel;
            _option.Margin = new(0, 2, 0, 12);
            AutomationProperties.SetAutomationId(_option, "GitActionOption");
            panel.Children.Add(_option);
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = UiText.Get("取消"), IsCancel = true, MinWidth = 76, Margin = new(0, 0, 8, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(_confirm);
        panel.Children.Add(buttons);
        AutomationProperties.SetAutomationId(_confirm, "GitActionConfirm");
        _confirm.Click += (_, _) => DialogResult = true;
        _choices.SelectionChanged += (_, _) => UpdateConfirm();
        _input.TextChanged += (_, _) => UpdateConfirm();
        _extra.TextChanged += (_, _) => UpdateConfirm();
        Loaded += (_, _) =>
        {
            if (inputLabel is not null)
            {
                _input.Focus();
                _input.SelectAll();
            }
            else if (choices is not null)
                _choices.Focus();
            else
                _confirm.Focus();
        };
        UpdateConfirm();

        void AddField(string label, Control field, string automationId)
        {
            panel.Children.Add(new Label { Content = label, Target = field, Padding = new(0, 0, 0, 4) });
            AutomationProperties.SetAutomationId(field, automationId);
            field.MinHeight = 31;
            field.Margin = new(0, 0, 0, 10);
            panel.Children.Add(field);
        }

        void UpdateConfirm() => _confirm.IsEnabled = (choices is null || Choice is not null)
            && (!inputRequired || Input.Length > 0) && (extraLabel is null || Extra.Length > 0);
    }
}
