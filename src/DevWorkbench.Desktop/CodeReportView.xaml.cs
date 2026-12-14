using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Xml;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class CodeReportView : UserControl
{
    private WorkspaceRecord? _workspace;
    private DesktopSession? _session;
    private ReportProject[] _projects = [];
    private Dictionary<string, CodeReportSelection> _selections = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _request;
    private CodeReportSnapshot? _snapshot;
    private string _evidence = "";
    private CodeReportFilters _filters = new();
    private bool _invalidFilters;
    private string _releaseReport = "";

    public CodeReportView()
    {
        InitializeComponent();
        ReportStatus.SetText(() => UiText.Get("请先打开工作区。"));
        UpdateControls();
    }

    internal void RefreshLanguage()
    {
        foreach (var project in _projects)
            project.RefreshLabels();
    }

    internal void ShowWorkspace(WorkspaceRecord? workspace, DesktopSession session)
    {
        workspace = workspace is { Availability: WorkspaceAvailability.Available } ? workspace : null;
        if (_workspace?.Id == workspace?.Id && _workspace?.Path == workspace?.Path)
            return;

        Close();
        _workspace = workspace;
        _session = session;
        _selections.Clear();
        _filters = new();
        _invalidFilters = false;
        ExcludeAssets.IsChecked = true;
        SetProjects([]);
        ClearPreview();
        if (workspace is null)
        {
            ReportStatus.SetText(() => UiText.Get("请先打开工作区。"));
            UpdateControls();
        }
        else
            _ = ScanAsync();
    }

    internal void Close()
    {
        _ = _request?.CancelAsync();
        _request = null;
    }

    private async void ScanProjects(object sender, RoutedEventArgs e) => await ScanAsync();

    private Task ScanAsync()
    {
        if (_workspace is not { } workspace || _session is not { } session)
            return Task.CompletedTask;

        var depth = session.ReadRepositoryScanDepth();
        var restore = _projects.Length == 0;
        var reports = new WorkspaceCodeReports(workspace, session);
        return RunAsync(token =>
        {
            var repositories = VcsReader.Discover(workspace.Path, depth, token);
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
            (string Evidence, string Report) savedReport = ("", "");
            if (restore)
            {
                var ranges = new List<CodeReportRange>();
                foreach (var repository in repositories)
                {
                    var path = Path.GetRelativePath(workspace.Path, repository.Path);
                    if (selections.TryGetValue(CodeReportSelection.Key(repository.Kind, path), out var selection)
                        && selection is { Included: true, Baseline: { } baseline, Target: { } target })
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
                        savedReport = reports.Restore(WorkspaceCodeReports.Scope(ranges, filters));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    reportWarning = UiText.Format("无法恢复工作区报告。{0}", error.Message);
                }
            }
            return Task.FromResult((repositories, filters, warning, selections, savedReport, reportWarning));
        }, result =>
        {
            var (repositories, filters, warning, selections, savedReport, reportWarning) = result;
            _selections = selections;
            if (_filters.Enabled != filters.Enabled || !_filters.Extensions.SequenceEqual(filters.Extensions)
                || !_filters.Directories.SequenceEqual(filters.Directories) || warning is not null)
                ClearPreview();
            _filters = filters;
            _invalidFilters = warning is not null;
            ExcludeAssets.IsChecked = filters.Enabled;
            var existing = _projects.ToDictionary(project => project.Repository);
            var projects = repositories.Select(repository => repository with { Session = session })
                .Select(repository =>
                {
                    var path = Path.GetRelativePath(workspace.Path, repository.Path);
                    var key = CodeReportSelection.Key(repository.Kind, path);
                    if (existing.TryGetValue(repository, out var project))
                        return project;
                    return selections.TryGetValue(key, out var saved)
                        ? new ReportProject(repository, path, saved.Included) { Baseline = saved.Baseline, Target = saved.Target }
                        : new ReportProject(repository, path, repositories.Length == 1);
                })
                .ToArray();
            if (!_projects.SequenceEqual(projects))
                ClearPreview();
            SetProjects(projects);
            if (savedReport.Evidence.Length > 0)
            {
                (_evidence, _releaseReport) = savedReport;
                Preview.ShowReport(_evidence, raw: true);
                ReleasePreview.ShowReport(_releaseReport);
                Results.SelectedIndex = _releaseReport.Length > 0 ? 1 : 0;
                ReportStatus.SetText(() => reportWarning ?? UiText.Get("已恢复工作区报告。重新分析前请采集差异。"));
                return;
            }
            var count = projects.Length;
            ReportStatus.SetText(() => warning ?? reportWarning ?? (count == 0
                ? UiText.Format("在工作区扫描深度 {0} 内未找到 Git 或 SVN 仓库。", depth)
                : UiText.Format("找到 {0} 个项目。", count)));
        }, UiText.Get("正在扫描报告项目…"));
    }

    private void SetProjects(ReportProject[] projects)
    {
        foreach (var project in _projects)
            project.PropertyChanged -= ChangeInput;
        _projects = projects;
        foreach (var project in _projects)
            project.PropertyChanged += ChangeInput;
        Projects.ItemsSource = _projects;
    }

    private void ChangeInput(object? sender, EventArgs e)
    {
        if (e is PropertyChangedEventArgs { PropertyName: null })
            return;
        if (_evidence.Length > 0)
        {
            ClearPreview();
            ReportStatus.SetText(() => UiText.Get("比较范围已更改，请重新采集。"));
        }
        UpdateControls();
        if (sender is not ReportProject || _workspace is not { } workspace) return;
        try
        {
            foreach (var project in _projects)
            {
                var kind = project.Repository.Kind;
                var git = kind == RepositoryKind.Git;
                _selections[CodeReportSelection.Key(kind, project.Path)] = new(project.Included,
                    CodeReportSelection.Normalize(project.Baseline, git), CodeReportSelection.Normalize(project.Target, git));
            }
            CodeReportSelection.Save(workspace.Path, _selections);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            ReportStatus.Text = UiText.Format("代码报告项目选择未保存。{0}", error.Message);
        }
    }

    private void EditFilters(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace || _request is not null) return;
        var dialog = new CodeReportFilterDialog(workspace.Path, _filters) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true || _workspace != workspace) return;
        _filters = dialog.Filters;
        _invalidFilters = false;
        ReportStatus.SetText(() => UiText.Get("排除规则已保存到当前工作区。"));
        ChangeInput(sender, e);
    }

    private void ToggleFilters(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace) return;
        var next = _filters with { Enabled = ExcludeAssets.IsChecked == true };
        try
        {
            next.Save(workspace.Path);
            _filters = next;
            ChangeInput(sender, e);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ExcludeAssets.IsChecked = _filters.Enabled;
            ReportStatus.Text = error.Message;
        }
    }

    private void PickVersion(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ReportProject project, Tag: string side })
            return;

        var baseline = side == "A";
        var picker = new CodeReportVersionPicker(project.Repository, project.Path,
            UiText.Get(baseline ? "A · 基线" : "B · 目标"), baseline ? project.Baseline : project.Target)
        {
            Owner = Window.GetWindow(this)
        };
        if (picker.ShowDialog() != true || picker.SelectedVersion is not { } version)
            return;
        if (baseline)
            project.Baseline = version;
        else
            project.Target = version;
    }

    private async void GenerateReport(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace || _session is not { } session) return;
        var selected = _projects.Where(project => project.Included).ToArray();
        if (selected.Length == 0)
            return;
        if (selected.FirstOrDefault(project => project.Baseline is null || project.Target is null) is { } missing)
        {
            ReportStatus.Text = UiText.Format("请选择项目 {0} 的 A / B 版本。", missing.Path);
            Projects.SelectedItem = missing;
            Projects.ScrollIntoView(missing);
            return;
        }

        var ranges = selected.Select(project => new CodeReportRange(project.Repository, project.Path, project.Baseline!, project.Target!)).ToArray();
        var filters = _filters;
        var encoding = session.ReadDiffEncoding();
        var reports = new WorkspaceCodeReports(workspace, session);
        await RunAsync(async token =>
        {
            var snapshot = await VcsReader.CollectCodeReportAsync(ranges, encoding, filters, token);
            token.ThrowIfCancellationRequested();
            return (snapshot, warning: SaveReport(reports, snapshot, filters, null));
        }, result =>
        {
            var (snapshot, warning) = result;
            ClearPreview();
            _snapshot = snapshot;
            _evidence = snapshot.Markdown;
            Preview.ShowReport(_evidence, raw: true);
            Results.SelectedIndex = 0;
            var evidence = snapshot.Projects.SelectMany(project => project.Files).ToArray();
            ReportStatus.Text = warning ?? UiText.Format("{0} 个项目 · {1} 条文本证据 · {2} 条未采集正文",
                ranges.Length, evidence.Count(entry => entry.Diff is not null), evidence.Count(entry => entry.Diff is null));
        }, UiText.Get("正在采集版本差异…"));
    }

    private static string? SaveReport(WorkspaceCodeReports reports, CodeReportSnapshot snapshot,
        CodeReportFilters filters, string? report)
    {
        try
        {
            var scope = WorkspaceCodeReports.Scope(snapshot.Projects.Select(project => project.Range), filters);
            reports.Save(scope, snapshot.Markdown, report);
            return null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return UiText.Format("工作区保存失败，仍可导出 Markdown。{0}", error.Message);
        }
    }

    private async void AnalyzeReport(object sender, RoutedEventArgs e)
    {
        if (_snapshot is not { } snapshot || _workspace is not { } workspace || _session is not { } session || _request is not null)
            return;
        try
        {
            var settings = session.ReadAiReviewSettings();
            if (settings.ActiveProfile is not { IsConfigured: true, DefaultModel: { } model } profile)
                throw new InvalidDataException(UiText.Get("请先配置 AI 接口地址和模型。"));
            var language = UiText.Language == UiText.English ? "English" : "Simplified Chinese";
            var prompt = CodeReportAi.Prompt(language);
            CodeReportBatch[] batches = [];
            await RunAsync(token => Task.FromResult(CodeReportAi.Plan(snapshot, profile, model, prompt, token)),
                result => batches = result, UiText.Get("正在按模型容量拆分差异…"));
            if (batches.Length == 0 || !ReferenceEquals(_snapshot, snapshot))
                return;
            var projects = snapshot.Projects.Select(project => project.Range.Path).ToArray();
            var evidenceCount = batches.SelectMany(batch => batch.EvidenceIds).Distinct(StringComparer.Ordinal).Count();
            var scope = UiText.Format("发布报告 · {0} 个项目、{1} 条文本证据、{2} 次请求 · {3}",
                projects.Length, evidenceCount, batches.Length, string.Join("、", projects));
            var send = AiReviewConfirmation.Create(scope, settings, "") with { PayloadBytes = batches.Sum(batch => batch.RequestBytes) };
            var confirmation = new AiReviewConfirmDialog(send,
                UiText.Get("发送并生成报告")) { Owner = Window.GetWindow(this) };
            if (confirmation.ShowDialog() != true || !ReferenceEquals(_snapshot, snapshot))
                return;
            var completed = 0;
            var reports = new WorkspaceCodeReports(workspace, session);
            var filters = _filters;
            var progress = new Progress<int>(count =>
            {
                if (ReferenceEquals(_snapshot, snapshot) && _request is not null)
                    ReportStatus.Text = UiText.Format("已核对 {0} / {1} 批证据。", count, batches.Length);
            });
            await RunAsync(async token =>
            {
                var analyses = new CodeReportAnalysis[batches.Length];
                await Parallel.ForEachAsync(Enumerable.Range(0, batches.Length),
                    new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = token }, async (index, requestToken) =>
                    {
                        var batch = batches[index];
                        var analysis = await AiCodeReview.AnalyzeCodeReportAsync(profile, batch.Input, prompt, requestToken);
                        CodeReportAi.Validate(analysis, batch.EvidenceIds);
                        analyses[index] = analysis;
                        ((IProgress<int>)progress).Report(Interlocked.Increment(ref completed));
                    });
                var report = CodeReportAi.Render(snapshot, CodeReportAi.Combine(analyses));
                token.ThrowIfCancellationRequested();
                return (report, warning: SaveReport(reports, snapshot, filters, report));
            }, result =>
            {
                var (report, warning) = result;
                _releaseReport = report;
                ReleasePreview.ShowReport(report);
                Results.SelectedItem = ReleaseReportTab;
                ReportStatus.SetText(() => warning ?? UiText.Get("发布报告已生成。"));
            }, UiText.Get("正在生成发布报告…"), perRequestTimeout: true);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            ReportStatus.Text = error.Message;
        }
    }

    private async Task RunAsync<T>(Func<CancellationToken, Task<T>> read, Action<T> apply, string status,
        bool perRequestTimeout = false)
    {
        if (_request is not null)
            return;
        using var request = new CancellationTokenSource(perRequestTimeout ? Timeout.InfiniteTimeSpan : TimeSpan.FromMinutes(5));
        _request = request;
        ReportStatus.Text = status;
        UpdateControls();
        try
        {
            var result = await Task.Run(() => read(request.Token), request.Token);
            if (ReferenceEquals(_request, request))
            {
                request.Token.ThrowIfCancellationRequested();
                apply(result);
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(_request, request))
                ReportStatus.SetText(() => UiText.Get("操作已取消或超时。"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception
            or XmlException or HttpRequestException or AiReviewTimeoutException)
        {
            if (ReferenceEquals(_request, request))
                ReportStatus.Text = error.Message;
        }
        finally
        {
            if (ReferenceEquals(_request, request))
            {
                _request = null;
                UpdateControls();
            }
        }
    }

    private void CancelRequest(object sender, RoutedEventArgs e) => _ = _request?.CancelAsync();

    private void ShowReportHistory(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace || _session is not { } session)
            return;
        try
        {
            var files = new WorkspaceCodeReports(workspace, session).ListHistory();
            if (files.Length == 0)
            {
                ReportStatus.SetText(() => UiText.Get("当前工作区暂无已保存的报告。"));
                return;
            }
            var dialog = new WorkbenchDialog
            {
                Owner = Window.GetWindow(this), Title = UiText.Get("报告历史"), Width = 780, Height = 620,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false
            };
            var content = new DockPanel { Margin = new Thickness(14) };
            var reports = new ComboBox { ItemsSource = files.Select(file => file.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss")),
                Margin = new Thickness(0, 0, 0, 8) };
            DockPanel.SetDock(reports, Dock.Top);
            content.Children.Add(reports);
            var preview = new CodeReportReader();
            content.Children.Add(preview);
            reports.SelectionChanged += (_, _) =>
            {
                if (reports.SelectedIndex < 0)
                    return;
                try
                {
                    var selected = files[reports.SelectedIndex];
                    preview.ShowReport(WorkspaceCodeReports.Read(selected));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    preview.ShowReport(error.Message, raw: true);
                }
            };
            reports.SelectedIndex = 0;
            dialog.Content = content;
            dialog.ShowDialog();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ReportStatus.Text = error.Message;
        }
    }

    private async void ExportReport(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace || SelectedMarkdown() is not { Length: > 0 } markdown)
            return;

        var dialog = new WorkbenchPathPicker(WorkbenchPathPicker.Mode.SaveFile)
        {
            Filter = UiText.Get("Markdown 文件 (*.md)|*.md"),
            DefaultExt = ".md",
            FileName = $"code-report-{DateTime.Now:yyyy-MM-dd}.md"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;
        try
        {
            await File.WriteAllTextAsync(dialog.FileName, markdown, Encoding.UTF8);
            if (_workspace?.Id == workspace.Id)
                ReportStatus.Text = UiText.Format("已导出 {0}", Path.GetFileName(dialog.FileName));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (_workspace?.Id == workspace.Id)
                ReportStatus.Text = UiText.Format("无法导出报告。{0}", error.Message);
        }
    }

    private void UpdateControls()
    {
        var busy = _request is not null;
        Projects.IsEnabled = !busy;
        FilterButton.IsEnabled = !busy && _workspace is not null;
        ExcludeAssets.IsEnabled = FilterButton.IsEnabled && !_invalidFilters;
        ScanButton.IsEnabled = !busy && _workspace is not null;
        GenerateButton.IsEnabled = !busy && !_invalidFilters && _projects.Any(project => project.Included);
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        AnalyzeButton.IsEnabled = !busy && _snapshot?.Projects.Any(project => project.Files.Any(file => file.Diff is not null)) == true;
        HistoryButton.IsEnabled = !busy && _workspace is not null;
        ExportButton.IsEnabled = !busy && SelectedMarkdown().Length > 0;
    }

    private void ClearPreview()
    {
        _snapshot = null;
        _evidence = "";
        _releaseReport = "";
        Preview.ShowReport("");
        ReleasePreview.ShowReport("");
    }

    private string SelectedMarkdown() => Results.SelectedItem == ReleaseReportTab ? _releaseReport : _evidence;

    private void ChangeResultTab(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.Source, Results) && IsInitialized)
            UpdateControls();
    }

    private sealed class ReportProject(VcsRepository repository, string path, bool included) : INotifyPropertyChanged
    {
        private bool _included = included;
        private CodeReportRevision? _baseline;
        private CodeReportRevision? _target;

        internal VcsRepository Repository { get; } = repository;
        public string Path { get; } = path;
        public string DisplayName => Path == "." ? Repository.Name : Path;
        public string Kind => Repository.KindLabel;
        public bool Included { get => _included; set => Set(ref _included, value, nameof(Included)); }
        internal CodeReportRevision? Baseline { get => _baseline; set => Set(ref _baseline, value, nameof(BaselineLabel)); }
        internal CodeReportRevision? Target { get => _target; set => Set(ref _target, value, nameof(TargetLabel)); }
        public string BaselineLabel => Baseline?.Label ?? UiText.Get("选择版本…");
        public string TargetLabel => Target?.Label ?? UiText.Get("选择版本…");
        public event PropertyChangedEventHandler? PropertyChanged;
        internal void RefreshLabels() => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));

        private void Set<T>(ref T field, T value, string name)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
