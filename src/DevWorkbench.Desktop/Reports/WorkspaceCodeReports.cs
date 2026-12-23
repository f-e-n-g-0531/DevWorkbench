using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class WorkspaceCodeReports(WorkspaceRecord workspace, string dataRoot)
{
    private const string Pattern = "release-report-*.md";
    private readonly string _root = Path.Combine(workspace.Path, ".devworkbench", "code-reports");
    private string History => Path.Combine(_root, "history");
    private string Evidence => Path.Combine(_root, "evidence.md");
    private string Current => Path.Combine(_root, "current.md");
    private string State => Path.Combine(_root, "current.json");

    private sealed record ReportState(string Scope, string EvidenceHash, string? ReportHash, string? InputHash = null, Guid? Generation = null);
    internal sealed record SavedReport(string Evidence, string Report, CodeReportSnapshot? Snapshot, string? Warning);

    internal static string InputHash(IEnumerable<CodeReportRange> ranges, DiffFilters filters, DiffEncoding encoding)
    {
        var targets = ranges.Where(range => range.Repository.Kind == RepositoryKind.Svn)
            .OrderBy(range => range.Path, StringComparer.OrdinalIgnoreCase)
            .Select(range => new
            {
                range.Path,
                A = CodeReportSelection.Normalize(range.Baseline, false)?.SvnTarget,
                B = CodeReportSelection.Normalize(range.Target, false)?.SvnTarget
            });
        return Hash(JsonSerializer.Serialize(new { scope = Scope(ranges, filters), encoding, targets }));
    }

    internal static string Scope(IEnumerable<CodeReportRange> ranges, DiffFilters filters)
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
        var legacy = new DirectoryInfo(Path.Combine(dataRoot, "code-reports", workspace.Id.ToString("N")));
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

    internal SavedReport? Restore(IReadOnlyList<CodeReportRange> ranges, DiffFilters filters,
        DiffEncoding encoding, CancellationToken token)
    {
        CheckFolders(false);
        if (!File.Exists(State)) return null;
        // Keep this generation alive by denying replacement of its manifest while reading.
        using var reader = File.Open(State, FileMode.Open, FileAccess.Read, FileShare.Read);
        var state = JsonSerializer.Deserialize<ReportState>(Read(new FileInfo(State)));
        if (state is null || state.Scope != Scope(ranges, filters)
            || (state.InputHash is not null && state.InputHash != InputHash(ranges, filters, encoding)))
            return null;
        var evidence = Read(new FileInfo(Versioned(Evidence, state.Generation)));
        if (Hash(evidence) != state.EvidenceHash)
            throw new InvalidDataException(UiText.Get("无法读取报告文件。"));
        var report = "";
        string? warning = null;
        if (state.ReportHash is not null)
        {
            try
            {
                var saved = Read(new FileInfo(Versioned(Current, state.Generation)));
                if (Hash(saved) != state.ReportHash)
                    throw new InvalidDataException(UiText.Get("无法读取报告文件。"));
                report = saved;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                warning = UiText.Format("无法恢复工作区报告。{0}", error.Message);
            }
        }
        CodeReportSnapshot? snapshot = null;
        try { snapshot = new CodeReportEvidenceReader(evidence).Read(ranges, encoding, token); }
        catch (InvalidDataException) { warning = UiText.Get("已恢复预览，差异格式不兼容，请重新采集。"); }
        // Older reports may have collected a rename whose other path was excluded.
        if (snapshot?.Projects.Any(project => project.Files.Any(entry =>
                entry.Diff is not null && filters.Excludes(entry.File))) == true)
            return null;
        return new(evidence, report, snapshot, warning);
    }

    internal string? TrySave(CodeReportSnapshot snapshot, DiffFilters filters, string? report)
    {
        try
        {
            Save(snapshot, filters, report);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return UiText.Format("工作区保存失败，仍可导出 Markdown。{0}", error.Message);
        }
    }

    private void Save(CodeReportSnapshot snapshot, DiffFilters filters, string? report)
    {
        var ranges = snapshot.Projects.Select(project => project.Range).ToArray();
        var generation = Guid.NewGuid();
        var state = new ReportState(Scope(ranges, filters), Hash(snapshot.Markdown),
            report is null ? null : Hash(report), InputHash(ranges, filters, snapshot.Encoding), generation);
        CheckFolders(true);
        // Serialize the manifest swap and cleanup across desktop instances.
        using var writer = new FileStream(Path.Combine(_root, "current.lock"), FileMode.OpenOrCreate,
            FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var nextReport = Versioned(Current, generation);
        var nextEvidence = Versioned(Evidence, generation);
        var history = Path.Combine(History, $"release-report-{DateTime.UtcNow:yyyyMMdd-HHmmssfff}-{generation:N}.md");
        try
        {
            Write(nextEvidence, snapshot.Markdown);
            if (report is not null)
            {
                Write(nextReport, report);
                Write(history, report);
            }
            Write(State, JsonSerializer.Serialize(state));
        }
        catch
        {
            Remove(history);
            Remove(nextReport);
            Remove(nextEvidence);
            throw;
        }

        // Keep only the active generation. Concurrent readers hold a shared lock.
        foreach (var prefix in new[] { "current", "evidence" })
        {
            try
            {
                foreach (var file in Directory.EnumerateFiles(_root, prefix + "-*.md"))
                    if (file != nextReport && file != nextEvidence &&
                        Guid.TryParseExact(Path.GetFileNameWithoutExtension(file)[(prefix.Length + 1)..], "N", out _))
                        Remove(file);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string Versioned(string path, Guid? generation) => generation is { } id
        ? Path.Combine(Path.GetDirectoryName(path)!, $"{Path.GetFileNameWithoutExtension(path)}-{id:N}.md")
        : path;

    private static void Remove(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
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
