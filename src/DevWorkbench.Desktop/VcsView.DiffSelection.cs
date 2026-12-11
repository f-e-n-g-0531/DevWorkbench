using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private readonly record struct DiffTextPoint(int Row, int Offset);
    private sealed record DiffTextRange(string Side, DiffTextPoint Anchor, DiffTextPoint End)
    {
        public DiffTextPoint First => Anchor.Row <= End.Row ? Anchor : End;
        public DiffTextPoint Last => Anchor.Row <= End.Row ? End : Anchor;
    }

    private (string Side, DiffTextPoint Point)? _dragAnchor;
    private DiffTextRange? _diffTextRange;
    private readonly HashSet<DiffCodeTextBox> _realizedDiffCode = [];
    private readonly HashSet<DiffCodeTextBox> _highlightedCode = [];
    private DispatcherOperation? _diffHighlightRefresh;
    private DispatcherTimer? _diffDragScroll;

    private void SetUpDiffTextSelection()
    {
        SideBySide.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(BeginDiffTextSelection), handledEventsToo: true);
        SideBySide.AddHandler(Mouse.PreviewMouseMoveEvent, new MouseEventHandler(DragDiffTextSelection), handledEventsToo: true);
        SideBySide.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(EndDiffTextSelection), handledEventsToo: true);
        SideBySide.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(CopyDiffSelection), handledEventsToo: true);
        SideBySide.LostMouseCapture += LoseDiffTextCapture;
    }

    private void BeginDiffTextSelection(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;
        ResetDiffTextSelection();
        if (e.ClickCount != 1 || Keyboard.Modifiers != ModifierKeys.None
            || FindDiffTextBox(e.OriginalSource as DependencyObject) is not DiffCodeTextBox box)
            return;
        var index = DiffRowIndex(box);
        if (index < 0 || box is not { Tag: string side, DataContext: DiffLine line })
            return;

        // Capture extends dragging outside the grid. The selection inside it works without capture.
        e.Handled = true;
        var position = e.GetPosition(box);
        var cell = FindDiffGridCell(box);
        cell?.Focus();
        BeginDiffTextDrag(box, side, line, index, position);
        SideBySide.CaptureMouse();
    }

    private void BeginDiffTextDrag(DiffCodeTextBox box, string side, DiffLine line, int index, Point position)
    {
        SideBySide.SelectedItem = line;
        var point = new DiffTextPoint(index, TextOffset(box, position));
        _dragAnchor = (side, point);
        _diffTextRange = new(side, point, point);
        box.Select(point.Offset, 0);
    }

    private void DragDiffTextSelection(object sender, MouseEventArgs e)
    {
        if (_dragAnchor is not { } anchor)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            FinishDiffTextDrag();
            return;
        }
        var pointer = e.GetPosition(SideBySide);
        if (DiffScrollDirection(pointer) != 0)
        {
            _diffDragScroll ??= new DispatcherTimer(TimeSpan.FromMilliseconds(70), DispatcherPriority.Input,
                ScrollWhileSelectingDiff, Dispatcher);
            _diffDragScroll.Start();
            e.Handled = true;
            return;
        }
        _diffDragScroll?.Stop();
        if (UpdateDiffDragEnd(anchor, pointer))
            e.Handled = true;
    }

    private bool UpdateDiffDragEnd((string Side, DiffTextPoint Point) anchor, Point pointer)
    {
        var x = pointer.X >= SideBySide.ActualWidth ? Math.Max(0, SideBySide.ActualWidth - 20) : Math.Max(0, pointer.X);
        var gridHit = SideBySide.InputHitTest(new Point(x, pointer.Y)) as DependencyObject;
        var row = gridHit is null ? null : ItemsControl.ContainerFromElement(SideBySide, gridHit) as DataGridRow;
        if (row is null)
            return false;
        var index = row.GetIndex();
        if (index < 0)
            return false;
        var box = DiffCodeBoxes(row).FirstOrDefault(candidate => Equals(candidate.Tag, anchor.Side));
        if (box is null)
            return false;
        var end = new DiffTextPoint(index, TextOffset(box, SideBySide.TranslatePoint(pointer, box)));
        if (_diffTextRange?.End == end)
            return true;
        _diffTextRange = new(anchor.Side, anchor.Point, end);
        RefreshDiffTextHighlights();
        return true;
    }

    private int DiffScrollDirection(Point point) => point.Y < 0 ? -1 : point.Y >= SideBySide.ActualHeight ? 1 : 0;

    private void ScrollWhileSelectingDiff(object? sender, EventArgs e)
    {
        var pointer = Mouse.GetPosition(SideBySide);
        var direction = DiffScrollDirection(pointer);
        if (direction == 0 || _dragAnchor is not { } anchor || Mouse.LeftButton != MouseButtonState.Pressed
            || SideBySide.Template?.FindName("DG_ScrollViewer", SideBySide) is not ScrollViewer scroll)
        {
            _diffDragScroll?.Stop();
            return;
        }
        if (direction < 0)
            scroll.LineUp();
        else
            scroll.LineDown();
        // Hit the first or last realized row after scrolling.
        var y = direction < 0 ? (SideBySide.HeadersVisibility == DataGridHeadersVisibility.None ? 1 : 26)
            : Math.Max(0, SideBySide.ActualHeight - (scroll.ComputedHorizontalScrollBarVisibility == Visibility.Visible ? 19 : 2));
        UpdateDiffDragEnd(anchor, new Point(pointer.X, y));
    }

    private void EndDiffTextSelection(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || _dragAnchor is not { } anchor)
            return;
        UpdateDiffDragEnd(anchor, e.GetPosition(SideBySide));
        FinishDiffTextDrag();
        e.Handled = true;
    }

    private void LoseDiffTextCapture(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, SideBySide))
            _diffDragScroll?.Stop();
    }

    private void FinishDiffTextDrag()
    {
        _dragAnchor = null;
        _diffDragScroll?.Stop();
        if (SideBySide.IsMouseCaptured)
            SideBySide.ReleaseMouseCapture();
    }

    private void ResetDiffTextSelection()
    {
        if (_dragAnchor is not null)
            FinishDiffTextDrag();
        _diffTextRange = null;
        RefreshDiffTextHighlights();
    }

    private void LoadDiffCodeBox(object sender, RoutedEventArgs e)
    {
        if (sender is not DiffCodeTextBox box || !_realizedDiffCode.Add(box))
            return;
        box.Unloaded += UnloadDiffCodeBox;
        box.DataContextChanged += RecycleDiffCodeBox;
        HighlightDiffText(box);
    }

    private void UnloadDiffCodeBox(object sender, RoutedEventArgs e)
    {
        var box = (DiffCodeTextBox)sender;
        box.Unloaded -= UnloadDiffCodeBox;
        box.DataContextChanged -= RecycleDiffCodeBox;
        _realizedDiffCode.Remove(box);
        ClearDiffHighlight(box);
    }

    private void RecycleDiffCodeBox(object sender, DependencyPropertyChangedEventArgs e)
    {
        // A recycled row can change its data context without being unloaded. Wait for its text binding.
        if (_diffTextRange is not null && _diffHighlightRefresh?.Status != DispatcherOperationStatus.Pending)
            _diffHighlightRefresh = Dispatcher.InvokeAsync(RefreshDiffTextHighlights, DispatcherPriority.Loaded);
    }

    private void RefreshDiffTextHighlights()
    {
        if (_diffTextRange is null)
        {
            foreach (var box in _highlightedCode)
                box.Select(0, 0);
            _highlightedCode.Clear();
        }
        else
        {
            foreach (var box in _realizedDiffCode)
                HighlightDiffText(box);
        }
    }

    private void HighlightDiffText(DiffCodeTextBox box)
    {
        if (_diffTextRange is { } range && Equals(box.Tag, range.Side))
        {
            var index = DiffRowIndex(box);
            if (index >= range.First.Row && index <= range.Last.Row)
            {
                var (start, end) = RowSelection(range, index, box.SourceText.Length);
                if (box.SelectionStart != start || box.SelectionLength != end - start)
                    box.Select(start, end - start);
                _highlightedCode.Add(box);
                return;
            }
        }
        ClearDiffHighlight(box);
    }

    private void ClearDiffHighlight(DiffCodeTextBox box)
    {
        if (_highlightedCode.Remove(box))
            box.Select(0, 0);
    }

    private int DiffRowIndex(DependencyObject element) =>
        (ItemsControl.ContainerFromElement(SideBySide, element) as DataGridRow)?.GetIndex() ?? -1;

    private static DataGridCell? FindDiffGridCell(DependencyObject element)
    {
        for (DependencyObject? node = element; node is not null && node is not DataGridRow; node = VisualTreeHelper.GetParent(node))
            if (node is DataGridCell cell)
                return cell;
        return null;
    }

    private string? SelectedDiffText()
    {
        if (_diffTextRange is not { } range || range.Anchor == range.End)
            return null;
        var parts = new List<string>();
        for (var index = range.First.Row; index <= range.Last.Row; index++)
        {
            var line = (DiffLine)SideBySide.Items[index];
            if (line.Header || range.Side == "Before" && line.LeftNumber is null || range.Side == "After" && line.RightNumber is null)
                continue;
            var text = range.Side switch { "Before" => line.Left, "After" => line.Right, _ => line.InlineText };
            var (start, end) = RowSelection(range, index, text.Length);
            if (range.Side == "Inline")
                start = Math.Min(end, Math.Max(start, 2));
            parts.Add(text[start..end]);
        }
        return string.Join(Environment.NewLine, parts);
    }

    private static (int Start, int End) RowSelection(DiffTextRange range, int index, int length)
    {
        var start = index == range.First.Row ? Math.Min(range.First.Offset, length) : 0;
        var end = index == range.Last.Row ? Math.Min(range.Last.Offset, length) : length;
        return (Math.Min(start, end), Math.Max(start, end));
    }

    private static int TextOffset(DiffCodeTextBox box, Point point)
    {
        var index = box.GetCharacterIndexFromPoint(point, snapToText: true);
        if (index < 0)
            return 0;
        var leading = box.GetRectFromCharacterIndex(index);
        var trailing = box.GetRectFromCharacterIndex(index, trailingEdge: true);
        return Math.Min(box.SourceText.Length, point.X > (leading.X + trailing.X) / 2 ? index + 1 : index);
    }

    private static IEnumerable<DiffCodeTextBox> DiffCodeBoxes(DependencyObject root)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is DiffCodeTextBox box)
                yield return box;
            else
                foreach (var descendant in DiffCodeBoxes(child))
                    yield return descendant;
        }
    }
}
