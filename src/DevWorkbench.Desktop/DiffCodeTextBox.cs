using System.Windows;
using System.Windows.Controls;

namespace DevWorkbench.Desktop;

public sealed class DiffCodeTextBox : TextBox
{
    public static readonly DependencyProperty SourceTextProperty = DependencyProperty.Register(
        nameof(SourceText), typeof(string), typeof(DiffCodeTextBox), new PropertyMetadata("", RefreshText));
    public static readonly DependencyProperty ShowWhitespaceProperty = DependencyProperty.Register(
        nameof(ShowWhitespace), typeof(bool), typeof(DiffCodeTextBox), new PropertyMetadata(false, RefreshText));

    public string SourceText
    {
        get => (string)GetValue(SourceTextProperty);
        set => SetValue(SourceTextProperty, value);
    }

    public bool ShowWhitespace
    {
        get => (bool)GetValue(ShowWhitespaceProperty);
        set => SetValue(ShowWhitespaceProperty, value);
    }

    internal string SelectedSourceText => SourceText.Substring(SelectionStart, SelectionLength);

    internal static string MarkWhitespace(string text) => text.Replace(' ', '·').Replace('\t', '→');

    private static void RefreshText(DependencyObject sender, DependencyPropertyChangedEventArgs e)
    {
        var box = (DiffCodeTextBox)sender;
        box.Text = box.ShowWhitespace ? MarkWhitespace(box.SourceText) : box.SourceText;
    }
}
