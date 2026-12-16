using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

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
    internal (int Start, int Length) DiffSelection { get; private set; }

    internal void SetDiffSelection(int start, int length)
    {
        if (DiffSelection == (start, length))
            return;
        DiffSelection = (start, length);
        (Template?.FindName("TextViewport", this) as DiffTextViewport)?.InvalidateVisual();
    }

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
        nameof(Offset), typeof(double), typeof(DiffTextViewport), new FrameworkPropertyMetadata(0d,
            FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public double Offset
    {
        get => (double)GetValue(OffsetProperty);
        set => SetValue(OffsetProperty, value);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (TemplatedParent is not DiffCodeTextBox box || box.DiffSelection.Length == 0
            || box.SelectionBrush is not { } brush || box.LineCount <= 0)
            return;

        var (start, length) = box.DiffSelection;
        var end = Math.Min(start + length, box.SourceText.Length);
        if (start >= end)
            return;
        var firstLine = box.GetLineIndexFromCharacterIndex(start);
        var lastLine = box.GetLineIndexFromCharacterIndex(end - 1);
        if (firstLine < 0 || lastLine < firstLine)
            return;

        drawingContext.PushOpacity(0.38);
        var viewport = new Rect(RenderSize);
        for (var index = firstLine; index <= lastLine; index++)
        {
            var lineStart = box.GetCharacterIndexFromLineIndex(index);
            var first = box.GetRectFromCharacterIndex(Math.Max(start, lineStart));
            var last = box.GetRectFromCharacterIndex(Math.Min(end, lineStart + box.GetLineLength(index)) - 1, trailingEdge: true);
            if (first.IsEmpty || last.IsEmpty)
                continue;
            var a = box.TranslatePoint(first.Location, this);
            var b = box.TranslatePoint(new Point(last.X, last.Bottom), this);
            var selection = new Rect(a, b);
            selection.Intersect(viewport);
            if (!selection.IsEmpty)
                drawingContext.DrawRectangle(brush, null, selection);
        }
        drawingContext.Pop();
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
