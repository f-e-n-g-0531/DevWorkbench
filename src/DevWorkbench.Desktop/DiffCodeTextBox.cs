using System.Windows;
using System.Windows.Controls;

namespace DevWorkbench.Desktop;

public sealed class DiffCodeTextBox : TextBox
{
    public static readonly DependencyProperty SourceTextProperty = DependencyProperty.Register(
        nameof(SourceText), typeof(string), typeof(DiffCodeTextBox), new PropertyMetadata("", RefreshText));
    public static readonly DependencyProperty ShowWhitespaceProperty = DependencyProperty.Register(
        nameof(ShowWhitespace), typeof(bool), typeof(DiffCodeTextBox), new PropertyMetadata(false, RefreshText));

    public DiffCodeTextBox()
    {
        // A local null stops the text editor from opening its own menu over the grid's menu.
        ContextMenu = null;
    }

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

public sealed class DiffTextViewport : Decorator
{
    public static readonly DependencyProperty OffsetProperty = DependencyProperty.Register(
        nameof(Offset), typeof(double), typeof(DiffTextViewport), new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double Offset
    {
        get => (double)GetValue(OffsetProperty);
        set => SetValue(OffsetProperty, value);
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (Child is null)
            return new Size();

        // Measure the skipped text as well so every row scrolls by the same amount.
        Child.Measure(new Size(constraint.Width + Offset, constraint.Height));
        return new Size(Math.Max(0, Child.DesiredSize.Width - Offset), Child.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        Child?.Arrange(new Rect(-Offset, 0, size.Width + Offset, size.Height));
        return size;
    }
}
