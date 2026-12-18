using System.ComponentModel;

namespace DevWorkbench.Desktop;

internal sealed class ReportProject(VcsRepository repository, string path, bool included) : INotifyPropertyChanged
{
    private bool _included = included;
    private CodeReportRevision? _baseline;
    private CodeReportRevision? _target;

    internal VcsRepository Repository { get; } = repository;
    public string Path { get; } = path;
    public string DisplayName { get; internal set; } = repository.Name;
    public string FullPath => Repository.Path;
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
