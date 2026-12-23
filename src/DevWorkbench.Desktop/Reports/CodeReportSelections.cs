using System.Globalization;
using System.IO;
using System.Text.Json;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record CodeReportSelection(bool Included, CodeReportRevision? Baseline, CodeReportRevision? Target)
{
    internal static string Key(RepositoryKind kind, string path) => $"{kind}:{path.Replace('\\', '/')}";

    private static string Location(string root) => Path.Combine(root, ".devworkbench", "code-report-projects.json");

    internal static Dictionary<string, CodeReportSelection> Load(string root)
    {
        var result = new Dictionary<string, CodeReportSelection>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, CodeReportSelection>>(File.ReadAllText(Location(root)))
                ?? throw new InvalidDataException();
            foreach (var (key, value) in saved)
            {
                if (value is null) throw new InvalidDataException();
                var git = key.StartsWith("Git:", StringComparison.OrdinalIgnoreCase);
                result[key] = new(value.Included, Normalize(value.Baseline, git), Normalize(value.Target, git));
            }
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { }
        return result;
    }

    internal static void Save(string root, Dictionary<string, CodeReportSelection> selections) =>
        WorkspaceConfigFile.Write(root, Location(root), selections);

    // Keep SVN targets relative to the active repository, including the original peg revision.
    internal static CodeReportRevision? Normalize(CodeReportRevision? revision, bool git)
    {
        if (revision is null) return null;
        if (revision.Id is not { Length: > 0 } id || revision.Label is null || revision.Scope is null || revision.Caption is null)
            throw new InvalidDataException();
        if (git)
        {
            if (id.Length is not (40 or 64) || !id.All(char.IsAsciiHexDigit))
                throw new InvalidDataException();
            return revision with { SvnTarget = null };
        }

        var target = revision.SvnTarget ?? "";
        var peg = target.LastIndexOf('@');
        if (!long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out _) || peg < 0
            || !long.TryParse(target.AsSpan(peg + 1), NumberStyles.None, CultureInfo.InvariantCulture, out _)
            || revision.Scope.Split('/', '\\').Any(part => part is "." or ".."))
            throw new InvalidDataException();
        return revision with { SvnTarget = VcsHistoryFiles.SvnChild("^/", revision.Scope) + target[peg..] };
    }
}
