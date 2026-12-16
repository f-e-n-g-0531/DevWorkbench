using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

namespace DevWorkbench.Desktop;

public partial class VcsView
{
    private double _splitDiffPointerOffset;
    private double _oldDiffContentWidth;
    private double _newDiffContentWidth;

    private void SetUpSplitDiffDivider()
    {
        BindingOperations.SetBinding(SplitDiffDividerPosition, TranslateTransform.XProperty,
            new Binding(nameof(DataGridColumn.ActualWidth)) { Source = OldDiffColumn });
        SideBySide.LayoutUpdated += (_, _) => UpdateSplitDiffHorizontalRange();
    }

    private void BeginSplitDiffResize(object sender, DragStartedEventArgs e) =>
        _splitDiffPointerOffset = e.HorizontalOffset - SplitDiffDivider.ActualWidth / 2;

    private void DragSplitDiffDivider(object sender, DragDeltaEventArgs e)
    {
        var position = Mouse.GetPosition(SideBySide).X - _splitDiffPointerOffset;
        ResizeSplitDiffColumns(position - OldDiffLineNumberColumn.ActualWidth);
    }

    private void ResizeSplitDiffWithKeyboard(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Left or Key.Right))
            return;

        ResizeSplitDiffColumns(OldDiffColumn.ActualWidth + (e.Key == Key.Left ? -16 : 16));
        e.Handled = true;
    }

    private void ResizeSplitDiffColumns(double requestedWidth)
    {
        var totalWidth = OldDiffColumn.ActualWidth + NewDiffColumn.ActualWidth;
        if (totalWidth <= OldDiffColumn.MinWidth + NewDiffColumn.MinWidth)
            return;

        var oldWidth = Math.Clamp(requestedWidth, OldDiffColumn.MinWidth, totalWidth - NewDiffColumn.MinWidth);
        OldDiffColumn.Width = new DataGridLength(oldWidth / totalWidth, DataGridLengthUnitType.Star);
        NewDiffColumn.Width = new DataGridLength((totalWidth - oldWidth) / totalWidth, DataGridLengthUnitType.Star);
        UpdateHunkButton();
    }

    private void UpdateSplitDiffHorizontalRange()
    {
        var oldWidth = OldDiffColumn.ActualWidth;
        var newWidth = NewDiffColumn.ActualWidth;
        var hasViewport = SplitDiffDivider.Visibility == Visibility.Visible && oldWidth > 0 && newWidth > 0;
        var overflow = hasViewport ? Math.Max(0, Math.Max(_oldDiffContentWidth - oldWidth, _newDiffContentWidth - newWidth)) : 0;
        var pageWidth = hasViewport ? Math.Min(oldWidth, newWidth) : 0;
        if (SplitDiffHorizontalScroll.Maximum != overflow)
            SplitDiffHorizontalScroll.Maximum = overflow;
        if (SplitDiffHorizontalScroll.ViewportSize != pageWidth)
            SplitDiffHorizontalScroll.ViewportSize = SplitDiffHorizontalScroll.LargeChange = pageWidth;
        var visibility = overflow > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (SplitDiffHorizontalScroll.Visibility != visibility)
            SplitDiffHorizontalScroll.Visibility = visibility;
    }
}
