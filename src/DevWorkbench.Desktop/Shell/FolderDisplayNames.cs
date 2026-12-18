using System.IO;

namespace DevWorkbench.Desktop;

internal sealed class FolderDisplayNames
{
    private readonly Dictionary<string, string> _names = new(StringComparer.OrdinalIgnoreCase);

    internal FolderDisplayNames(IEnumerable<string> paths)
    {
        var pending = new List<(string Path, string Folder)>();
        foreach (var path in paths)
        {
            var folder = Path.TrimEndingDirectorySeparator(path);
            if (_names.TryAdd(folder, Leaf(folder)))
                pending.Add((folder, folder));
        }

        // Only paths that still share a suffix need another parent.
        while (pending.Count > 0)
        {
            var groups = pending.ToLookup(item => _names[item.Path], StringComparer.OrdinalIgnoreCase);
            pending = [];
            foreach (var group in groups.Where(group => group.Count() > 1))
            {
                foreach (var (path, folder) in group)
                {
                    if (Path.GetDirectoryName(folder) is not { Length: > 0 } parent)
                        continue;
                    _names[path] = Path.Combine(Leaf(parent), _names[path]);
                    pending.Add((path, parent));
                }
            }
        }
    }

    internal string this[string path] => _names.TryGetValue(Path.TrimEndingDirectorySeparator(path), out var name)
        ? name : Leaf(path);

    internal static string Leaf(string path)
    {
        var folder = Path.TrimEndingDirectorySeparator(path);
        var name = Path.GetFileName(folder);
        return name.Length == 0 ? folder : name;
    }
}
