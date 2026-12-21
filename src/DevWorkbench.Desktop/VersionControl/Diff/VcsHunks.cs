using System.IO;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static partial class VcsReader
{
    internal static bool CanApplyHunk(VcsChange file) => file is
        { Status: "M", OldPath: null, Area: ChangeArea.Working or ChangeArea.Staged };

    internal static async Task ApplyHunkAsync(VcsRepository repository, VcsChange file, VcsPatch preview, int hunk,
        GitIndexState expected, CancellationToken token, DiffLine[]? selection = null, bool discard = false, DiffOptions? options = null)
    {
        await RequireGitRootAsync(repository, token);
        var working = await WorkingAsync(repository, token);
        if (working.Index != expected || !working.Changes.Contains(file))
            throw new InvalidDataException(UiText.Get("分支或文件状态已变化，请检查刷新后的差异。"));
        var patch = await PatchAsync(repository, file, null, token, options: options);
        if (patch != preview)
            throw new InvalidDataException(UiText.Get("文件差异已变化，请重新选择变更块。"));
        var lines = patch.Content.Split('\n');
        var starts = Enumerable.Range(0, lines.Length).Where(i => lines[i].StartsWith("@@ ", StringComparison.Ordinal)).ToArray();
        if (!CanApplyHunk(file) || starts.Length == 0
            || (selection is null && (hunk < 0 || hunk >= starts.Length))
            || (selection is not null && (selection.Length == 0 || selection.Any(line =>
                line.HunkIndex < 0 || line.HunkIndex >= starts.Length || !(line.Added || line.Removed))))
            || lines.Count(line => line.StartsWith("diff --git ", StringComparison.Ordinal)) != 1)
            throw new InvalidDataException(UiText.Get("无法从当前差异中提取所选变更块。"));
        if (discard && (file.Area != ChangeArea.Working
            || lines.Take(starts[0]).Any(line => line.StartsWith("index ", StringComparison.Ordinal)
                && (line.EndsWith(" 120000", StringComparison.Ordinal) || line.EndsWith(" 160000", StringComparison.Ordinal)))))
            throw new InvalidDataException(UiText.Get("只能撤销普通文件的未暂存文本改动。"));

        // Keep only the file headers so a simultaneous mode change does not enter the index with the text.
        var headers = lines.Take(starts[0]).Where(line => line.StartsWith("diff --git ", StringComparison.Ordinal)
            || line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("+++ ", StringComparison.Ordinal));
        var reverse = discard || file.Area == ChangeArea.Staged;
        var body = selection is null ? Block(hunk) : SelectedBlocks();
        var selected = string.Join('\n', headers.Concat(body)).TrimEnd('\n') + "\n";
        var temp = Path.Combine(Path.GetTempPath(), $"DevWorkbench-hunk-{Guid.NewGuid():N}.diff");
        try
        {
            await File.WriteAllBytesAsync(temp, System.Text.Encoding.Latin1.GetBytes(selected), token);
            string[] direction = reverse && selection is null ? ["--reverse"] : [];
            string[] destination = discard ? [] : ["--cached"];
            string[] context = options is { Context: 0 } ? ["--unidiff-zero"] : [];
            await RepositoryCommand.CheckedAsync(repository, token, ["apply", .. destination, "--whitespace=nowarn", .. direction, .. context, "--", temp]);
        }
        finally
        {
            DeleteTemporaryFile(temp);
        }

        string[] Block(int index) => lines[starts[index]..(index + 1 < starts.Length ? starts[index + 1] : lines.Length)];

        IEnumerable<string> SelectedBlocks()
        {
            var offset = 0;
            foreach (var group in selection!.GroupBy(line => line.HunkIndex).OrderBy(group => group.Key))
            {
                var block = SelectLines(Block(group.Key), group, reverse, offset, out var lengthDelta);
                offset += lengthDelta;
                foreach (var line in block)
                    yield return line;
            }
        }
    }

    private static string[] SelectLines(string[] block, IEnumerable<DiffLine> selection, bool reverse,
        int precedingDelta, out int lengthDelta)
    {
        var header = Regex.Match(block[0], @"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@");
        if (!header.Success)
            throw new InvalidDataException(UiText.Get("无法定位所选差异行。"));

        var left = int.Parse(header.Groups[1].Value, CultureInfo.InvariantCulture);
        var right = int.Parse(header.Groups[2].Value, CultureInfo.InvariantCulture);
        var start = reverse ? right : left;
        var removed = selection.Where(line => line.Removed).Select(line => line.LeftNumber).ToHashSet();
        var added = selection.Where(line => line.Added).Select(line => line.RightNumber).ToHashSet();
        var leftChunk = new List<(string Text, bool Chosen)>();
        var rightChunk = new List<(string Text, bool Chosen)>();
        var body = new List<string>();
        var before = 0;
        var after = 0;
        for (var i = 1; i < block.Length; i++)
        {
            var line = block[i];
            if (line.Length == 0)
                continue;
            var marker = line[0];
            var text = line[1..];
            if (i + 1 < block.Length && block[i + 1].StartsWith('\\'))
                text += "\n" + block[++i];
            switch (marker)
            {
                case '-':
                    leftChunk.Add((text, removed.Contains(left++)));
                    break;
                case '+':
                    rightChunk.Add((text, added.Contains(right++)));
                    break;
                case ' ':
                    FlushChunk();
                    body.Add(line[..1] + text);
                    left++;
                    right++;
                    before++;
                    after++;
                    break;
            }
        }
        FlushChunk();
        // Each output hunk starts after the edits actually included in earlier hunks.
        var newStart = start + precedingDelta + (before == 0 ? 1 : 0) - (after == 0 ? 1 : 0);
        lengthDelta = after - before;
        return [$"@@ -{start},{before} +{newStart},{after} @@", .. body];

        void FlushChunk()
        {
            var source = reverse ? rightChunk : leftChunk;
            var target = reverse ? leftChunk : rightChunk;
            var insertions = new List<string>();
            for (var i = 0; i < Math.Max(source.Count, target.Count); i++)
            {
                if (i < source.Count)
                {
                    var line = source[i];
                    before++;
                    if (line.Chosen)
                    {
                        body.Add("-" + line.Text);
                    }
                    else
                    {
                        body.AddRange(insertions);
                        insertions.Clear();
                        body.Add(" " + line.Text);
                        after++;
                    }
                }
                if (i < target.Count && target[i].Chosen)
                {
                    insertions.Add("+" + target[i].Text);
                    after++;
                }
            }
            body.AddRange(insertions);
            leftChunk.Clear();
            rightChunk.Clear();
        }
    }
}

public partial class VcsView
{
    private sealed record DiffActionSelection(int Hunk, DiffLine[] Changes);
    private DispatcherOperation? _diffActionRefresh;

    private void SetUpDiffActions()
    {
        DiffActionOverlay.SizeChanged += (_, _) => UpdateHunkButton();
        SideBySide.Loaded += (_, _) => UpdateHunkButton();
        SideBySide.LoadingRow += (_, _) => UpdateHunkButton();
        SideBySide.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, DiffScrollViewer()))
                UpdateHunkButton();
        }));
    }

    private void SelectDiffLine(object sender, SelectionChangedEventArgs e)
    {
        if (_diffTextRange is not null && _dragAnchor is null)
            ResetDiffTextSelection();
        if (SideBySide.SelectedItem is DiffLine line && line.HunkIndex >= 0 && line.HunkIndex < _hunkHeaders.Length)
            _hunkPosition = line.HunkIndex;
        UpdateHunkButton();
        UpdateHunkNavigation();
    }

    private void UpdateHunkButton()
    {
        if (DiffActionOverlay is not null && _diffActionRefresh?.Status != DispatcherOperationStatus.Pending)
            _diffActionRefresh = Dispatcher.InvokeAsync(PositionDiffActions, DispatcherPriority.Loaded);
    }

    private ScrollViewer? DiffScrollViewer() =>
        SideBySide.Template?.FindName("DG_ScrollViewer", SideBySide) as ScrollViewer;

    private DiffActionSelection? SelectedDiffActions()
    {
        if (_closed || _writing || _refreshingPreview || _loadedDiffOptions.IgnoreWhitespace
            || _dragAnchor is not null || !SideBySide.IsVisible || HistoryView.IsChecked == true
            || _previewFile is not { } file || !VcsReader.CanApplyHunk(file) || _working?.Index is null
            || RepositoryTabs.SelectedItem is not VcsRepository { Kind: RepositoryKind.Git }
            || _previewPatch is not { IsRaw: true })
            return null;

        var text = HasDiffTextSelection ? _diffTextRange : null;
        var selected = text is not null
            ? Enumerable.Range(text.First.Row, text.Last.Row - text.First.Row + 1)
                .Select(index => (DiffLine)SideBySide.Items[index]).ToArray()
            : SideBySide.SelectedItems.OfType<DiffLine>().ToArray();
        if (selected.Length == 0 || selected[0].HunkIndex < 0)
            return null;

        var hunk = selected.All(line => line.HunkIndex == selected[0].HunkIndex) ? selected[0].HunkIndex : -1;
        var changes = selected.Select(line => text?.Side switch
            {
                "Before" when line.Added => line with { Added = false },
                "After" when line.Removed => line with { Removed = false },
                _ => line
            }).Where(line => line.Added || line.Removed).ToArray();
        return changes.Length == 0 && (text is not null || hunk < 0) ? null : new(hunk, changes);
    }

    private void PositionDiffActions()
    {
        if (SelectedDiffActions() is not { } selection
            || DiffScrollViewer() is not { } scroll
            || scroll.Template?.FindName("PART_ScrollContentPresenter", scroll) is not ScrollContentPresenter viewport
            || FindDiffRowsPresenter(viewport) is not { } rowsHost)
        {
            HideDiffActions();
            return;
        }

        var bounds = viewport.TransformToVisual(DiffActionOverlay).TransformBounds(new Rect(viewport.RenderSize));
        var text = HasDiffTextSelection ? _diffTextRange : null;
        var linesOnly = selection.Changes.Length > 0;
        var visibleRows = new List<(int Index, double Top, double Bottom)>();
        foreach (var row in rowsHost.Children.OfType<DataGridRow>())
        {
            var index = row.GetIndex();
            if (index < 0 || row.Item is not DiffLine line)
                continue;
            var selected = text is not null ? IsDiffTextRowSelected(index) : row.IsSelected;
            if (linesOnly ? !selected : line.HunkIndex != selection.Hunk)
                continue;

            var top = row.TranslatePoint(new Point(), DiffActionOverlay).Y;
            var bottom = top + row.ActualHeight;
            if (bottom > bounds.Top && top < bounds.Bottom)
                visibleRows.Add((index, Math.Max(top, bounds.Top), Math.Min(bottom, bounds.Bottom)));
        }
        if (visibleRows.Count == 0 || bounds.Width <= 0 || bounds.Height <= 0)
        {
            HideDiffActions();
            return;
        }

        visibleRows.Sort((first, second) => first.Index.CompareTo(second.Index));
        var first = visibleRows[0];
        var outlineLeft = bounds.Left;
        var outlineRight = bounds.Right;
        if (linesOnly && NewDiffColumn.Visibility == Visibility.Visible && text is { Side: "Before" or "After" })
        {
            var divider = Math.Min(bounds.Right, bounds.Left + OldDiffLineNumberColumn.ActualWidth + OldDiffColumn.ActualWidth);
            if (text.Side == "Before")
                outlineRight = divider;
            else
                outlineLeft = divider;
        }
        var outline = new StreamGeometry();
        using (var drawing = outline.Open())
        {
            var start = first;
            var previous = first;
            foreach (var row in visibleRows)
            {
                if (row.Index > previous.Index + 1)
                {
                    DrawEdge(start.Top);
                    DrawEdge(previous.Bottom);
                    start = row;
                }
                previous = row;
            }
            DrawEdge(start.Top);
            DrawEdge(previous.Bottom);

            void DrawEdge(double y)
            {
                drawing.BeginFigure(new Point(outlineLeft, y), isFilled: false, isClosed: false);
                drawing.LineTo(new Point(outlineRight, y), isStroked: true, isSmoothJoin: false);
            }
        }
        outline.Freeze();
        DiffActionOutline.Data = outline;
        DiffActionOutline.Visibility = Visibility.Visible;

        var staged = _previewFile?.Area == ChangeArea.Staged;
        var action = staged ? UiText.Get("取消暂存") : UiText.Get("暂存");
        ApplyLinesButton.Content = ApplyHunkButton.Content = action;
        ApplyLinesButton.ToolTip = UiText.Get(staged ? "取消暂存所选行" : "暂存所选行");
        ApplyHunkButton.ToolTip = UiText.Get(staged ? "取消暂存此块" : "暂存此块");
        DiscardDiffButton.ToolTip = UiText.Get(linesOnly ? "撤销所选行…" : "撤销变更块…");
        ApplyLinesButton.Visibility = linesOnly ? Visibility.Visible : Visibility.Collapsed;
        ApplyHunkButton.Visibility = linesOnly ? Visibility.Collapsed : Visibility.Visible;
        DiscardDiffButton.Visibility = staged ? Visibility.Collapsed : Visibility.Visible;
        DiffActionButtons.Visibility = Visibility.Visible;
        DiffActionButtons.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = DiffActionButtons.DesiredSize;
        const double rightInset = 8;
        var right = Math.Max(outlineRight, bounds.Left + size.Width + rightInset);
        Canvas.SetLeft(DiffActionButtons, Math.Max(bounds.Left, Math.Min(bounds.Right, right) - size.Width - rightInset));
        Canvas.SetTop(DiffActionButtons, Math.Clamp(first.Top + (first.Bottom - first.Top - size.Height) / 2,
            bounds.Top, Math.Max(bounds.Top, bounds.Bottom - size.Height)));
    }

    private void HideDiffActions()
    {
        DiffActionOutline.Visibility = Visibility.Collapsed;
        DiffActionButtons.Visibility = Visibility.Collapsed;
    }

    private static DataGridRowsPresenter? FindDiffRowsPresenter(DependencyObject element)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(element); index++)
        {
            var child = VisualTreeHelper.GetChild(element, index);
            if ((child as DataGridRowsPresenter ?? FindDiffRowsPresenter(child)) is { } presenter)
                return presenter;
        }
        return null;
    }

    private async void ApplyHunk(object sender, RoutedEventArgs e) => await ApplyDiffSelection(linesOnly: false);
    private async void ApplyLines(object sender, RoutedEventArgs e) => await ApplyDiffSelection(linesOnly: true);
    private async void DiscardDiffSelection(object sender, RoutedEventArgs e) =>
        await ApplyDiffSelection(linesOnly: ApplyLinesButton.Visibility == Visibility.Visible, discard: true);

    private async Task ApplyDiffSelection(bool linesOnly, bool discard = false)
    {
        if (SelectedDiffActions() is not { } action || (linesOnly ? action.Changes.Length == 0 : action.Hunk < 0)
            || _previewFile is not { } file || _working?.Index is not { } index
            || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;
        if (_previewPatch is not { } preview)
            return;
        var selection = linesOnly ? action.Changes : null;
        var options = _loadedDiffOptions;
        var target = linesOnly ? UiText.Get("所选行") : UiText.Get("所选变更块");
        if (discard && (file.Area != ChangeArea.Working || WorkbenchMessage.Show(Window.GetWindow(this),
            UiText.Format("要撤销「{0}」中的{1}吗？这些改动将恢复为暂存区版本。", file.DisplayName, target),
            UiText.Get("撤销未暂存改动"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes))
            return;

        var operation = discard ? UiText.Get("撤销") : file.Area == ChangeArea.Staged ? UiText.Get("取消暂存") : UiText.Get("暂存");
        await RunWriteAsync(repository, $"{operation}{target}", async token =>
        {
            await VcsReader.ApplyHunkAsync(repository, file, preview, action.Hunk, index, token, selection, discard, options);
            if (discard)
                return UiText.Format("已撤销{0}的未暂存改动。", target);
            return file.Area == ChangeArea.Staged ? UiText.Format("已取消暂存{0}。", target) : UiText.Format("已暂存{0}。", target);
        }, workingOnly: !discard);
    }
}
