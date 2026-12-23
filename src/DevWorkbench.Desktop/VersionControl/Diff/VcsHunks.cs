using System.IO;
using System.Globalization;
using System.Text.RegularExpressions;

namespace DevWorkbench.Desktop;

internal static class VcsHunks
{
    internal static bool CanApplyHunk(VcsChange file) => file is
        { Status: "M", OldPath: null, Area: ChangeArea.Working or ChangeArea.Staged };

    internal static async Task ApplyHunkAsync(VcsRepository repository, VcsChange file, VcsPatch preview, int hunk,
        GitIndexState expected, CancellationToken token, DiffLine[]? selection = null, bool discard = false, DiffOptions? options = null)
    {
        await GitRepositoryState.RequireRootAsync(repository, token);
        var working = await VcsReader.WorkingAsync(repository, token);
        if (working.Index != expected || !working.Changes.Contains(file))
            throw new InvalidDataException(UiText.Get("分支或文件状态已变化，请检查刷新后的差异。"));
        var patch = await PatchPreview.PatchAsync(repository, file, null, token, options: options);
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
            RepositoryCommand.DeleteTemporaryFile(temp);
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
