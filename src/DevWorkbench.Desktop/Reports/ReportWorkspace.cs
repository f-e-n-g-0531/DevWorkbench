using System.IO;
using System.Text.Json;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record ReportScan(VcsRepository[] Repositories, CodeReportFilters Filters, string? FilterWarning,
    Dictionary<string, CodeReportSelection> Selections, WorkspaceCodeReports.SavedReport? Saved, string? ReportWarning);

internal sealed class ReportWorkspace(RepositoryPreferences preferences, RepositoryCredentials credentials,
    AiSettingsStore aiSettings, string dataRoot)
{
    internal int ScanDepth(Guid id) => preferences.ReadRepositoryScanDepth(id);
    internal DiffEncoding Encoding => preferences.ReadDiffEncoding();
    internal AiReviewSettings ReadAiSettings() => aiSettings.Read();
    internal WorkspaceCodeReports Reports(WorkspaceRecord workspace) => new(workspace, dataRoot);

    internal ReportScan Scan(WorkspaceRecord workspace, int depth, DiffEncoding encoding, bool restore, CancellationToken token)
    {
        var reports = Reports(workspace);
        var repositories = VcsReader.Discover(workspace.Path, depth, token)
            .Select(repository => repository with { Credentials = credentials }).ToArray();
        CodeReportFilters filters;
        string? warning = null;
        try { filters = CodeReportFilters.Load(workspace.Path); }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            filters = new();
            warning = UiText.Format("无法读取排除规则，请重新配置。{0}", error.Message);
        }
        Dictionary<string, CodeReportSelection> selections;
        try { selections = CodeReportSelection.Load(workspace.Path); }
        catch (Exception error) when (error is JsonException or InvalidDataException or IOException or UnauthorizedAccessException)
        {
            throw new InvalidDataException(UiText.Format("无法读取代码报告项目配置。{0}", error.Message), error);
        }
        string? reportWarning = null;
        WorkspaceCodeReports.SavedReport? savedReport = null;
        if (restore)
        {
            var ranges = new List<CodeReportRange>();
            foreach (var repository in repositories)
            {
                var path = Path.GetRelativePath(workspace.Path, repository.Path);
                if (!selections.TryGetValue(CodeReportSelection.Key(repository.Kind, path), out var selection))
                    continue;
                if (!selection.Included) continue;
                if (selection is not { Baseline: { } baseline, Target: { } target })
                {
                    ranges.Clear();
                    break;
                }
                ranges.Add(new(repository, path, baseline, target));
            }
            try
            {
                reports.ImportHistory(token);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                reportWarning = UiText.Format("旧报告历史迁移未完成。{0}", error.Message);
            }
            try
            {
                if (warning is null && ranges.Count > 0)
                    savedReport = reports.Restore(ranges, filters, encoding, token);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
            {
                reportWarning = UiText.Format("无法恢复工作区报告。{0}", error.Message);
            }
        }
        return new(repositories, filters, warning, selections, savedReport, reportWarning);
    }
}
