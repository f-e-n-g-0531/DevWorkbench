using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class WorkspaceCodeReports(WorkspaceRecord workspace, DesktopSession session)
{
    private const string Pattern = "release-report-*.md";
    private readonly string _root = Path.Combine(workspace.Path, ".devworkbench", "code-reports");
    private string History => Path.Combine(_root, "history");
    private string Evidence => Path.Combine(_root, "evidence.md");
    private string Current => Path.Combine(_root, "current.md");
    private string State => Path.Combine(_root, "current.json");

    private sealed record ReportState(string Scope, string EvidenceHash, string? ReportHash);

    internal static string Scope(IEnumerable<CodeReportRange> ranges, CodeReportFilters filters)
    {
        var projects = ranges.Select(range => new
        {
            Key = CodeReportSelection.Key(range.Repository.Kind, range.Path),
            A = range.Baseline.Id, BranchA = range.Baseline.Scope,
            B = range.Target.Id, BranchB = range.Target.Scope
        }).OrderBy(project => project.Key, StringComparer.OrdinalIgnoreCase);
        return Hash(JsonSerializer.Serialize(new { projects, filters }));
    }

    private static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private void CheckFolders(bool create)
    {
        if (create && !Directory.Exists(workspace.Path)) throw new DirectoryNotFoundException(workspace.Path);
        foreach (var path in new[] { Path.GetDirectoryName(_root)!, _root, History })
        {
            var directory = new DirectoryInfo(path);
            if (!directory.Exists)
            {
                if (!create) return;
                directory.Create();
            }
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException(UiText.Get("无法保存到链接目录。"));
        }
    }

    internal void ImportHistory(CancellationToken token)
    {
        var legacy = new DirectoryInfo(session.LegacyCodeReportDirectory(workspace.Id));
        if (!legacy.Exists || legacy.Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        CheckFolders(true);
        foreach (var file in legacy.EnumerateFiles(Pattern))
        {
            token.ThrowIfCancellationRequested();
            var target = Path.Combine(History, file.Name);
            if (!file.Attributes.HasFlag(FileAttributes.ReparsePoint) && !File.Exists(target))
                file.CopyTo(target);
        }
    }

    internal FileInfo[] ListHistory()
    {
        CheckFolders(false);
        var folder = new DirectoryInfo(History);
        return folder.Exists ? folder.EnumerateFiles(Pattern)
            .Where(file => !file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            .OrderByDescending(file => file.Name, StringComparer.Ordinal).ToArray() : [];
    }

    internal static string Read(FileInfo file)
    {
        file.Refresh();
        if (file.Attributes.HasFlag(FileAttributes.ReparsePoint) || file.Length > 32 * 1024 * 1024)
            throw new InvalidDataException(UiText.Get("无法读取报告文件。"));
        return File.ReadAllText(file.FullName);
    }

    internal (string Evidence, string Report) Restore(string scope)
    {
        CheckFolders(false);
        if (!File.Exists(State)) return ("", "");
        var state = JsonSerializer.Deserialize<ReportState>(Read(new FileInfo(State)));
        if (state?.Scope != scope) return ("", "");
        var evidence = Read(new FileInfo(Evidence));
        var report = state.ReportHash is null ? "" : Read(new FileInfo(Current));
        if (Hash(evidence) != state.EvidenceHash || (state.ReportHash is not null && Hash(report) != state.ReportHash))
            throw new InvalidDataException(UiText.Get("无法读取报告文件。"));
        return (evidence, report);
    }

    internal void Save(string scope, string evidence, string? report)
    {
        CheckFolders(true);
        if (report is not null)
        {
            Write(Path.Combine(History, $"release-report-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.md"), report);
            Write(Current, report);
        }
        Write(Evidence, evidence);
        Write(State, JsonSerializer.Serialize(new ReportState(scope, Hash(evidence), report is null ? null : Hash(report))));
    }

    private static void Write(string path, string text)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $"{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, text);
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
