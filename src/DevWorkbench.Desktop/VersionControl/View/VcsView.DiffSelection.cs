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
    private bool _selectDiffWordOnClick;
    private DiffTextRange? _diffTextRange;
    private readonly HashSet<DiffCodeTextBox> _highlightedCode = [];
    private DispatcherOperation? _diffHighlightRefresh;
    private DispatcherTimer? _diffDragScroll;
    private int _diffRowAnchor = -1;

    private void SetUpDiffTextSelection()
    {
        SideBySide.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler(BeginDiffTextSelection), handledEventsToo: true);
        DiffTextSurface.AddHandler(Mouse.PreviewMouseMoveEvent, new MouseEventHandler(DragDiffTextSelection), handledEventsToo: true);
        DiffTextSurface.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler(EndDiffTextSelection), handledEventsToo: true);
        SideBySide.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler(HandleDiffSelectionShortcut), handledEventsToo: true);
        DiffTextSurface.LostMouseCapture += LoseDiffTextCapture;
        var copy = new CommandBinding(ApplicationCommands.Copy);
        copy.CanExecute += CanCopy;
        copy.PreviewCanExecute += CanCopy;
        copy.PreviewExecuted += (_, e) =>
        {
            CopyFormattedDiff(e.OriginalSource as DependencyObject);
            e.Handled = true;
        };
        SideBySide.CommandBindings.Add(copy);

        void CanCopy(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = HasDiffTextSelection || SideBySide.SelectedItems.Count > 0;
            e.Handled = true;
        }
    }

    private bool HasDiffTextSelection => _diffTextRange is { } range && range.Anchor != range.End;

    private bool IsDiffTextRowSelected(int index) => HasDiffTextSelection && _diffTextRange is { } range
        && index >= range.First.Row && index <= range.Last.Row;

    private void BeginDiffTextSelection(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;
        var hit = e.OriginalSource as DependencyObject;
        var pointer = e.GetPosition(SideBySide);
        var row = FindDiffRow(hit, pointer.Y, allowNearest: false);
        if (row?.Item is not DiffLine line || row.GetIndex() < 0)
            return;

        var index = row.GetIndex();
        var modifiers = Keyboard.Modifiers;
        var cell = hit is null ? null : FindDiffGridCell(hit);
        ResetDiffTextSelection();
        if (modifiers is ModifierKeys.Control or ModifierKeys.Shift)
        {
            e.Handled = true;
            if (cell?.Focus() != true)
                SideBySide.Focus();
            SelectDiffRows(index, extend: modifiers == ModifierKeys.Shift);
            return;
        }

        if (modifiers != ModifierKeys.None)
            return;
        _diffRowAnchor = index;
        var box = FindDiffTextBox(hit) as DiffCodeTextBox
            ?? DiffCodeBoxes(row).FirstOrDefault(candidate => candidate.IsVisible
                && new Rect(candidate.RenderSize).Contains(SideBySide.TranslatePoint(pointer, candidate)));
        if (box?.Tag is not string side)
            return;

        e.Handled = true;
        var position = e.GetPosition(box);
        if (cell?.Focus() != true)
            SideBySide.Focus();
        _selectDiffWordOnClick = e.ClickCount > 1;
        BeginDiffTextDrag(box, side, line, index, position);
        DiffTextSurface.CaptureMouse();
    }

    private void SelectDiffRows(int index, bool extend)
    {
        if (extend)
        {
            if (_diffRowAnchor < 0)
                _diffRowAnchor = SideBySide.SelectedIndex >= 0 ? SideBySide.SelectedIndex : index;
            var first = Math.Min(index, _diffRowAnchor);
            var last = Math.Max(index, _diffRowAnchor);
            SideBySide.SelectRowRange(first, last);
        }
        else
        {
            var item = SideBySide.Items[index];
            if (SideBySide.SelectedItems.Contains(item))
                SideBySide.SelectedItems.Remove(item);
            else
                SideBySide.SelectedItems.Add(item);
            _diffRowAnchor = index;
        }
    }

    private void SelectAllDiffRows()
    {
        ResetDiffTextSelection();
        SideBySide.SelectAll();
    }

    private void BeginDiffTextDrag(DiffCodeTextBox box, string side, DiffLine line, int index, Point position)
    {
        SideBySide.SelectedItem = line;
        var point = new DiffTextPoint(index, TextOffset(box, position));
        _dragAnchor = (side, point);
        _diffTextRange = new(side, point, point);
        box.Select(point.Offset, 0);
        UpdateHunkButton();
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
        UpdateDiffDragEnd(anchor, pointer);
        e.Handled = true;
    }

    private void UpdateDiffDragEnd((string Side, DiffTextPoint Point) anchor, Point pointer)
    {
        var x = pointer.X >= SideBySide.ActualWidth ? Math.Max(0, SideBySide.ActualWidth - 20) : Math.Max(0, pointer.X);
        var gridHit = SideBySide.InputHitTest(new Point(x, pointer.Y)) as DependencyObject;
        var row = FindDiffRow(gridHit, pointer.Y, allowNearest: true);
        if (row is null)
            return;
        var index = row.GetIndex();
        if (index < 0)
            return;
        var box = DiffCodeBoxes(row).FirstOrDefault(candidate => Equals(candidate.Tag, anchor.Side));
        if (box is null)
            return;
        var position = SideBySide.TranslatePoint(pointer, box);
        var offset = position.Y < 0 ? 0 : position.Y >= box.ActualHeight ? box.SourceText.Length : TextOffset(box, position);
        var end = new DiffTextPoint(index, offset);
        if (_diffTextRange?.End == end)
            return;
        _diffTextRange = new(anchor.Side, anchor.Point, end);
        RefreshDiffTextHighlights();
    }

    private DataGridRow? FindDiffRow(DependencyObject? hit, double y, bool allowNearest)
    {
        if (hit is not null && ItemsControl.ContainerFromElement(SideBySide, hit) is DataGridRow hitRow)
            return hitRow;
        if (y < 0 || y >= SideBySide.ActualHeight || FindDiffRowsPresenter(SideBySide) is not { } rowsHost)
            return null;

        DataGridRow? nearest = null;
        var distance = double.PositiveInfinity;
        foreach (var row in rowsHost.Children.OfType<DataGridRow>())
        {
            var top = row.TranslatePoint(new Point(), SideBySide).Y;
            var bottom = top + row.ActualHeight;
            if (bottom <= 0 || top >= SideBySide.ActualHeight)
                continue;
            if (y >= top && y < bottom)
                return row;
            if (!allowNearest)
                continue;
            var gap = Math.Max(0, Math.Max(top - y, y - bottom));
            if (gap < distance)
            {
                distance = gap;
                nearest = row;
            }
        }
        return nearest;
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
        if (_selectDiffWordOnClick && _diffTextRange is { } range && range.Anchor == range.End)
            SelectDiffWord(range);
        FinishDiffTextDrag();
        e.Handled = true;
    }

    private void SelectDiffWord(DiffTextRange range)
    {
        var line = (DiffLine)SideBySide.Items[range.Anchor.Row];
        var text = DiffSideText(line, range.Side);
        if (text.Length == 0)
            return;

        var start = Math.Min(range.Anchor.Offset, text.Length - 1);
        if (start > 0 && !IsWordCharacter(text[start]) && IsWordCharacter(text[start - 1]))
            start--;
        var end = start + 1;
        if (IsWordCharacter(text[start]))
        {
            while (start > 0 && IsWordCharacter(text[start - 1]))
                start--;
            while (end < text.Length && IsWordCharacter(text[end]))
                end++;
        }
        _diffTextRange = new(range.Side, new(range.Anchor.Row, start), new(range.Anchor.Row, end));
        RefreshDiffTextHighlights();

        static bool IsWordCharacter(char character) => char.IsLetterOrDigit(character) || character == '_';
    }

    private void LoseDiffTextCapture(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, DiffTextSurface))
            FinishDiffTextDrag();
    }

    private void FinishDiffTextDrag()
    {
        _dragAnchor = null;
        _diffDragScroll?.Stop();
        if (DiffTextSurface.IsMouseCaptured)
            DiffTextSurface.ReleaseMouseCapture();
        UpdateHunkButton();
    }

    private void ResetDiffTextSelection()
    {
        if (_dragAnchor is not null)
            FinishDiffTextDrag();
        _diffTextRange = null;
        RefreshDiffTextHighlights();
        UpdateHunkButton();
    }

    private void LoadDiffCodeBox(object sender, RoutedEventArgs e)
    {
        if (sender is not DiffCodeTextBox box)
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
                box.SetDiffSelection(0, 0);
            _highlightedCode.Clear();
        }
        else
        {
            // Rows can receive input as soon as they are arranged, before their Loaded events.
            foreach (var box in DiffCodeBoxes((DependencyObject?)FindDiffRowsPresenter(SideBySide) ?? SideBySide))
                HighlightDiffText(box);
        }
    }

    private void HighlightDiffText(DiffCodeTextBox box)
    {
        if (_diffTextRange is { } range && Equals(box.Tag, range.Side) && box.DataContext is DiffLine line
            && CanSelectDiffText(line, range.Side))
        {
            var index = DiffRowIndex(box);
            if (index >= range.First.Row && index <= range.Last.Row)
            {
                var (start, end) = DiffContentSelection(range, index, box.SourceText.Length);
                box.SetDiffSelection(start, end - start);
                _highlightedCode.Add(box);
                return;
            }
        }
        ClearDiffHighlight(box);
    }

    private void ClearDiffHighlight(DiffCodeTextBox box)
    {
        if (_highlightedCode.Remove(box))
            box.SetDiffSelection(0, 0);
    }

    private int DiffRowIndex(DependencyObject element) =>
        (ItemsControl.ContainerFromElement(SideBySide, element) as DataGridRow)?.GetIndex() ?? -1;

    private static DataGridCell? FindDiffGridCell(DependencyObject element)
    {
        for (DependencyObject? node = element; node is not null && node is not DataGridRow;
            node = node is Visual ? VisualTreeHelper.GetParent(node) : (node as FrameworkContentElement)?.Parent)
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
            if (!CanSelectDiffText(line, range.Side))
                continue;
            var text = DiffSideText(line, range.Side);
            var (start, end) = DiffContentSelection(range, index, text.Length);
            parts.Add(text[start..end]);
        }
        return string.Join(Environment.NewLine, parts);
    }

    private static bool CanSelectDiffText(DiffLine line, string side) =>
        !line.Header && (side != "Before" || line.LeftNumber is not null) && (side != "After" || line.RightNumber is not null);

    private static (int Start, int End) DiffContentSelection(DiffTextRange range, int index, int length)
    {
        var (start, end) = RowSelection(range, index, length);
        return (range.Side == "Inline" ? Math.Min(end, Math.Max(start, 2)) : start, end);
    }

    private static string DiffSideText(DiffLine line, string side) =>
        side switch { "Before" => line.DisplayLeft, "After" => line.DisplayRight, _ => line.InlineText };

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
