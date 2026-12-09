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

    internal static async Task ApplyHunkAsync(VcsRepository repository, VcsChange file, string preview, int hunk,
        GitIndexState expected, CancellationToken token, DiffLine[]? selection = null)
    {
        await RequireGitRootAsync(repository, token);
        var working = await WorkingAsync(repository, token);
        if (working.Index != expected || !working.Changes.Contains(file))
            throw new InvalidDataException("分支或文件状态已变化，请检查刷新后的差异。");
        var patch = await PatchAsync(repository, file, null, token);
        if (patch != preview)
            throw new InvalidDataException("文件差异已变化，请重新选择变更块。");
        if (patch.Contains('\uFFFD'))
            throw new InvalidDataException("文本编码无法无损转换。可以按文件暂存。");

        var lines = patch.Split('\n');
        var starts = Enumerable.Range(0, lines.Length).Where(i => lines[i].StartsWith("@@ ", StringComparison.Ordinal)).ToArray();
        if (!CanApplyHunk(file) || hunk < 0 || hunk >= starts.Length
            || lines.Count(line => line.StartsWith("diff --git ", StringComparison.Ordinal)) != 1)
            throw new InvalidDataException("无法从当前差异中提取所选变更块。");

        // Keep only the file headers so a simultaneous mode change does not enter the index with the text.
        var headers = lines.Take(starts[0]).Where(line => line.StartsWith("diff --git ", StringComparison.Ordinal)
            || line.StartsWith("--- ", StringComparison.Ordinal) || line.StartsWith("+++ ", StringComparison.Ordinal));
        var end = hunk + 1 < starts.Length ? starts[hunk + 1] : lines.Length;
        var reverse = file.Area == ChangeArea.Staged;
        var block = lines[starts[hunk]..end];
        var body = selection is null ? block : SelectLines(block, selection, reverse);
        var selected = string.Join('\n', headers.Concat(body)).TrimEnd('\n') + "\n";
        var temp = Path.Combine(Path.GetTempPath(), $"DevWorkbench-hunk-{Guid.NewGuid():N}.diff");
        try
        {
            await File.WriteAllTextAsync(temp, selected, token);
            string[] direction = reverse && selection is null ? ["--reverse"] : [];
            await CheckedAsync(repository, token, ["apply", "--cached", "--whitespace=nowarn", .. direction, "--", temp]);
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
            throw new InvalidDataException("无法定位所选差异行。");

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
            && Repositories.SelectedItem is VcsRepository { Kind: RepositoryKind.Git }
            && SideBySide.Visibility == Visibility.Visible && HistoryView.IsChecked != true;
        ApplyHunkButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        ApplyLinesButton.Visibility = ApplyHunkButton.Visibility;
        var details = SideBySide.SelectedItems.OfType<DiffLine>().ToArray();
        var singleHunk = details.Length > 0 && details[0].HunkIndex >= 0
            && details.All(line => line.HunkIndex == details[0].HunkIndex);
        ApplyHunkButton.IsEnabled = available && !_writing && singleHunk;
        ApplyLinesButton.IsEnabled = ApplyHunkButton.IsEnabled && details.Any(line => line.Added || line.Removed);
        var staged = _previewFile?.Area == ChangeArea.Staged;
        ApplyHunkButton.Content = staged ? "取消暂存此块" : "暂存此块";
        ApplyLinesButton.Content = staged ? "取消暂存所选行" : "暂存所选行";
    }

    private async void ApplyHunk(object sender, RoutedEventArgs e) => await ApplyDiffSelection(linesOnly: false);
    private async void ApplyLines(object sender, RoutedEventArgs e) => await ApplyDiffSelection(linesOnly: true);

    private async Task ApplyDiffSelection(bool linesOnly)
    {
        if (!(linesOnly ? ApplyLinesButton : ApplyHunkButton).IsEnabled
            || _previewFile is not { } file || _working?.Index is not { } index
            || Repositories.SelectedItem is not VcsRepository repository || SideBySide.SelectedItem is not DiffLine line)
            return;
        var preview = RawDiff.Text;
        var selection = linesOnly ? SideBySide.SelectedItems.OfType<DiffLine>().ToArray() : null;
        await RunWriteAsync(repository, async token =>
        {
            await VcsReader.ApplyHunkAsync(repository, file, preview, line.HunkIndex, index, token, selection);
            var target = linesOnly ? "所选行" : "所选变更块";
            return file.Area == ChangeArea.Staged ? $"已取消暂存{target}。" : $"已暂存{target}。";
        });
    }
}
