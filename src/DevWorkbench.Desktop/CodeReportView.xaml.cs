using System.ComponentModel;
using System.IO;
using System.Text;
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
    private CancellationTokenSource? _request;
    private string _markdown = "";

    public CodeReportView()
    {
        InitializeComponent();
        ReportStatus.Text = UiText.Get("请先打开工作区。");
        UpdateControls();
    }

    internal void ShowWorkspace(WorkspaceRecord? workspace, DesktopSession session)
    {
        workspace = workspace is { Availability: WorkspaceAvailability.Available } ? workspace : null;
        if (_workspace?.Id == workspace?.Id && _workspace?.Path == workspace?.Path)
            return;

        Close();
        _workspace = workspace;
        _session = session;
        SetProjects([]);
        ClearPreview();
        if (workspace is null)
        {
            ReportStatus.Text = UiText.Get("请先打开工作区。");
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
        return RunAsync(token => Task.FromResult(VcsReader.Discover(workspace.Path, depth, token)), repositories =>
        {
            var existing = _projects.ToDictionary(project => project.Repository);
            var projects = repositories.Select(repository => repository with { Session = session })
                .Select(repository => existing.TryGetValue(repository, out var project) ? project
                    : new ReportProject(repository, Path.GetRelativePath(workspace.Path, repository.Path), repositories.Length == 1))
                .ToArray();
            if (!_projects.SequenceEqual(projects))
                ClearPreview();
            SetProjects(projects);
            ReportStatus.Text = projects.Length == 0
                ? UiText.Format("在工作区扫描深度 {0} 内未找到 Git 或 SVN 仓库。", depth)
                : UiText.Format("找到 {0} 个项目。", projects.Length);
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

    private void ChangeInput(object? sender, PropertyChangedEventArgs e)
    {
        if (_markdown.Length > 0)
        {
            ClearPreview();
            ReportStatus.Text = UiText.Get("比较范围已更改，请重新采集。");
        }
        UpdateControls();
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
        await RunAsync(token => VcsReader.BuildCodeReportAsync(ranges, token), markdown =>
        {
            const int previewLimit = 100_000;
            _markdown = markdown;
            Preview.Text = markdown.Length > previewLimit
                ? markdown[..previewLimit] + "\n\n" + UiText.Get("预览已截断，导出包含完整变更清单。")
                : markdown;
            Preview.ScrollToHome();
            ReportStatus.Text = UiText.Format("已采集 {0} 个项目的版本差异。", ranges.Length);
        }, UiText.Get("正在采集版本差异…"));
    }

    private async Task RunAsync<T>(Func<CancellationToken, Task<T>> read, Action<T> apply, string status)
    {
        if (_request is not null)
            return;
        using var request = new CancellationTokenSource(TimeSpan.FromMinutes(2));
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
                ReportStatus.Text = UiText.Get("采集已取消或超时。");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or Win32Exception or XmlException)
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

    private async void ExportReport(object sender, RoutedEventArgs e)
    {
        if (_workspace is not { } workspace || _markdown is not { Length: > 0 } markdown)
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
        ScanButton.IsEnabled = !busy && _workspace is not null;
        GenerateButton.IsEnabled = !busy && _projects.Any(project => project.Included);
        CancelButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ExportButton.IsEnabled = !busy && _markdown.Length > 0;
    }

    private void ClearPreview()
    {
        _markdown = "";
        Preview.Clear();
    }

    private sealed class ReportProject(VcsRepository repository, string path, bool included) : INotifyPropertyChanged
    {
        private bool _included = included;
        private CodeReportRevision? _baseline;
        private CodeReportRevision? _target;

        internal VcsRepository Repository { get; } = repository;
        public string Path { get; } = path;
        public string Kind => Repository.KindLabel;
        public bool Included { get => _included; set => Set(ref _included, value, nameof(Included)); }
        internal CodeReportRevision? Baseline { get => _baseline; set => Set(ref _baseline, value, nameof(BaselineLabel)); }
        internal CodeReportRevision? Target { get => _target; set => Set(ref _target, value, nameof(TargetLabel)); }
        public string BaselineLabel => Baseline?.Label ?? UiText.Get("选择版本…");
        public string TargetLabel => Target?.Label ?? UiText.Get("选择版本…");
        public event PropertyChangedEventHandler? PropertyChanged;

        private void Set<T>(ref T field, T value, string name)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
    }
}
