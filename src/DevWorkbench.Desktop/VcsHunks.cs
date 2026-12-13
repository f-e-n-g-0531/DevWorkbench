using System.IO;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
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
        if (!CanApplyHunk(file) || hunk < 0 || hunk >= starts.Length
            || lines.Count(line => line.StartsWith("diff --git ", StringComparison.Ordinal)) != 1)
            throw new InvalidDataException(UiText.Get("无法从当前差异中提取所选变更块。"));
        if (discard && (file.Area != ChangeArea.Working
            || lines.Take(starts[0]).Any(line => line.StartsWith("index ", StringComparison.Ordinal)
                && (line.EndsWith(" 120000", StringComparison.Ordinal) || line.EndsWith(" 160000", StringComparison.Ordinal)))))
            throw new InvalidDataException(UiText.Get("只能撤销普通文件的未暂存文本改动。"));

        // Keep only the file headers so a simultaneous mode change does not enter the index with the text.
        var headers = lines.Take(starts[0]).Where(line => line.StartsWith("diff --git ", StringComparison.Ordinal)
            || line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("+++ ", StringComparison.Ordinal));
        var end = hunk + 1 < starts.Length ? starts[hunk + 1] : lines.Length;
        var reverse = discard || file.Area == ChangeArea.Staged;
        var block = lines[starts[hunk]..end];
        var body = selection is null ? block : SelectLines(block, selection, reverse);
        var selected = string.Join('\n', headers.Concat(body)).TrimEnd('\n') + "\n";
        var temp = Path.Combine(Path.GetTempPath(), $"DevWorkbench-hunk-{Guid.NewGuid():N}.diff");
        try
        {
            await File.WriteAllBytesAsync(temp, System.Text.Encoding.Latin1.GetBytes(selected), token);
            string[] direction = reverse && selection is null ? ["--reverse"] : [];
            string[] destination = discard ? [] : ["--cached"];
            string[] context = options is { Context: 0 } ? ["--unidiff-zero"] : [];
            await CheckedAsync(repository, token, ["apply", .. destination, "--whitespace=nowarn", .. direction, .. context, "--", temp]);
        }
        finally
        {
            DeleteTemporaryFile(temp);
        }
    }

    private static string[] SelectLines(string[] block, DiffLine[] selection, bool reverse)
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
        var newStart = before == 0 ? start + 1 : after == 0 ? Math.Max(0, start - 1) : start;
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
    private void SelectDiffLine(object sender, SelectionChangedEventArgs e)
    {
        if (SideBySide.SelectedItem is DiffLine line && line.HunkIndex >= 0 && line.HunkIndex < _hunkHeaders.Length)
            _hunkPosition = line.HunkIndex;
        UpdateHunkButton();
        UpdateHunkNavigation();
    }

    private void UpdateHunkButton()
    {
        if (ApplyHunkButton is null || ApplyLinesButton is null || SideBySide is null)
            return;
        var available = _previewFile is { } file && VcsReader.CanApplyHunk(file) && _working?.Index is not null
            && RepositoryTabs.SelectedItem is VcsRepository { Kind: RepositoryKind.Git }
            && SideBySide.Visibility == Visibility.Visible && HistoryView.IsChecked != true && _previewPatch is { IsRaw: true };
        ApplyHunkButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        ApplyLinesButton.Visibility = ApplyHunkButton.Visibility;
        var details = SideBySide.SelectedItems.OfType<DiffLine>().ToArray();
        var singleHunk = details.Length > 0 && details[0].HunkIndex >= 0
            && details.All(line => line.HunkIndex == details[0].HunkIndex);
        ApplyHunkButton.IsEnabled = available && !_writing && !_refreshingPreview && !_loadedDiffOptions.IgnoreWhitespace && singleHunk;
        ApplyLinesButton.IsEnabled = ApplyHunkButton.IsEnabled && details.Any(line => line.Added || line.Removed);
        var staged = _previewFile?.Area == ChangeArea.Staged;
        ApplyHunkButton.Content = staged ? UiText.Get("取消暂存此块") : UiText.Get("暂存此块");
        ApplyLinesButton.Content = staged ? UiText.Get("取消暂存所选行") : UiText.Get("暂存所选行");
    }

    private async void ApplyHunk(object sender, RoutedEventArgs e) => await ApplyDiffSelection(linesOnly: false);
    private async void ApplyLines(object sender, RoutedEventArgs e) => await ApplyDiffSelection(linesOnly: true);

    private async Task ApplyDiffSelection(bool linesOnly, bool discard = false)
    {
        if (!(linesOnly ? ApplyLinesButton : ApplyHunkButton).IsEnabled
            || _previewFile is not { } file || _working?.Index is not { } index
            || RepositoryTabs.SelectedItem is not VcsRepository repository || SideBySide.SelectedItem is not DiffLine line)
            return;
        if (_previewPatch is not { } preview)
            return;
        var selection = linesOnly ? SideBySide.SelectedItems.OfType<DiffLine>().ToArray() : null;
        var options = _loadedDiffOptions;
        var target = linesOnly ? UiText.Get("所选行") : UiText.Get("所选变更块");
        if (discard && (file.Area != ChangeArea.Working || WorkbenchMessage.Show(Window.GetWindow(this),
            UiText.Format("要撤销「{0}」中的{1}吗？这些改动将恢复为暂存区版本。", file.DisplayName, target),
            UiText.Get("撤销未暂存改动"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes))
            return;

        var operation = discard ? UiText.Get("撤销") : file.Area == ChangeArea.Staged ? UiText.Get("取消暂存") : UiText.Get("暂存");
        await RunWriteAsync(repository, $"{operation}{target}", async token =>
        {
            await VcsReader.ApplyHunkAsync(repository, file, preview, line.HunkIndex, index, token, selection, discard, options);
            if (discard)
                return UiText.Format("已撤销{0}的未暂存改动。", target);
            return file.Area == ChangeArea.Staged ? UiText.Format("已取消暂存{0}。", target) : UiText.Format("已暂存{0}。", target);
        });
    }
}
