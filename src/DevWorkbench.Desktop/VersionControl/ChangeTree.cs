namespace DevWorkbench.Desktop;

internal sealed record ChangeFolder(string Path, string Name, int Indent, bool Expanded, bool Staged);
internal sealed record ChangeTreeProjection(VcsChange[] Matches, object[] Working, object[] Staged);

// One index per status/commit snapshot. Filtering and folding project it without changing action scope.
internal sealed class ChangeTree
{
    private readonly Branch _working;
    private readonly Branch _staged;
    internal VcsChange[] Files { get; }

    internal ChangeTree(VcsChange[] files)
    {
        Files = files;
        var sorted = files.OrderBy(file => file.Path, StringComparer.OrdinalIgnoreCase)
            .ToLookup(file => file.Area == ChangeArea.Staged);
        _working = new(sorted[false].ToArray(), false);
        _staged = new(sorted[true].ToArray(), true);
    }

    internal VcsChange[] InFolders(string[] folders, bool staged)
    {
        var paths = folders.ToHashSet(StringComparer.Ordinal);
        var prefixes = paths.Select(path => path + "/").ToArray();
        return (staged ? _staged : _working).Files.Where(file => paths.Contains(file.Path.TrimEnd('/'))
            || prefixes.Any(prefix => file.Path.StartsWith(prefix, StringComparison.Ordinal))).ToArray();
    }

    internal ChangeTreeProjection Project(string query, HashSet<(string Path, bool Staged)> collapsed,
        CancellationToken token = default)
    {
        var filter = query.Trim();
        VcsChange[] matches;
        if (filter.Length == 0)
            matches = Files;
        else
        {
            var found = new List<VcsChange>();
            for (var i = 0; i < Files.Length; i++)
            {
                if ((i & 511) == 0)
                    token.ThrowIfCancellationRequested();
                var file = Files[i];
                if (file.Path.Contains(filter, StringComparison.OrdinalIgnoreCase)
                    || file.OldPath?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)
                    found.Add(file);
            }
            matches = found.ToArray();
        }
        HashSet<VcsChange>? included = filter.Length == 0 ? null : new(matches, ReferenceEqualityComparer.Instance);
        return new(matches, _working.Rows(included, collapsed, token), _staged.Rows(included, collapsed, token));
    }

    private sealed class Branch
    {
        internal VcsChange[] Files { get; }
        private readonly object[] _rows;
        private readonly Dictionary<int, int> _subtreeEnds = new();

        internal Branch(VcsChange[] files, bool staged)
        {
            Files = files;
            var rows = new List<object>(files.Length);
            AddChildren("", files, 0);
            _rows = rows.ToArray();

            void AddChildren(string prefix, IEnumerable<VcsChange> children, int depth)
            {
                foreach (var group in children.GroupBy(file =>
                {
                    var path = file.Path.AsSpan().TrimEnd('/');
                    var slash = path[prefix.Length..].IndexOf('/');
                    return slash < 0 ? "" : file.Path[..(prefix.Length + slash + 1)];
                }, StringComparer.Ordinal))
                {
                    if (group.Key.Length == 0)
                    {
                        rows.AddRange(group);
                        continue;
                    }
                    var start = rows.Count;
                    rows.Add(new ChangeFolder(group.Key, group.Key[prefix.Length..^1], Math.Min(depth, 16) * 13 + 4, true, staged));
                    AddChildren(group.Key, group, depth + 1);
                    _subtreeEnds[start] = rows.Count;
                }
            }
        }

        internal object[] Rows(HashSet<VcsChange>? included, HashSet<(string Path, bool Staged)> collapsed,
            CancellationToken token)
        {
            if (included is null && collapsed.Count == 0)
                return _rows;

            var visible = new List<object>();
            Append(0, _rows.Length);
            return visible.ToArray();

            void Append(int start, int end)
            {
                for (var i = start; i < end; i++)
                {
                    if ((i & 511) == 0)
                        token.ThrowIfCancellationRequested();
                    if (_rows[i] is VcsChange file)
                    {
                        if (included is null || included.Contains(file))
                            visible.Add(file);
                        continue;
                    }
                    var folder = (ChangeFolder)_rows[i];
                    var next = _subtreeEnds[i];
                    if (included is null && collapsed.Contains((folder.Path, folder.Staged)))
                        visible.Add(folder with { Expanded = false });
                    else
                    {
                        var header = visible.Count;
                        visible.Add(folder);
                        Append(i + 1, next);
                        if (visible.Count == header + 1)
                            visible.RemoveAt(header);
                    }
                    i = next - 1;
                }
            }
        }
    }
}
