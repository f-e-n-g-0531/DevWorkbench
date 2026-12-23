using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Xml;

namespace DevWorkbench.Desktop;

internal sealed class CommitFilePreview(VcsRepository repository, VcsCommit commit, VcsChange file, string? parent) : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public VcsChange File { get; } = file;
    internal VcsRepository Repository { get; } = repository;
    internal VcsCommit Commit { get; } = commit;
    internal string? Parent { get; } = parent;
    internal bool IsLoading { get; set; }

    private string? _preview;
    public string? Preview
    {
        get => _preview;
        internal set
        {
            _preview = value;
            PropertyChanged?.Invoke(this, new(nameof(Preview)));
        }
    }

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value)
                return;
            _isExpanded = value;
            PropertyChanged?.Invoke(this, new(nameof(IsExpanded)));
        }
    }
}

public partial class VcsView
{
    private readonly SemaphoreSlim _commitPreviewSlots = new(2);
    private CancellationTokenSource? _commitPreviewRequest;
    private bool _historyDetailMaximized;

    private async Task CancelCommitPreviewsAsync()
    {
        if (_commitPreviewRequest is not { } request)
            return;
        _commitPreviewRequest = null;
        using (request)
            await request.CancelAsync();
    }

    private void ToggleHistoryDetailSize(object sender, RoutedEventArgs e)
    {
        _historyDetailMaximized = !_historyDetailMaximized;
        UpdateHistoryPaneVisibility(HistoryView.IsChecked == true);
    }

    private async void ExpandCommitFile(object sender, RoutedEventArgs e)
    {
        if (!ReferenceEquals(sender, e.OriginalSource) || sender is not Expander { DataContext: CommitFilePreview row })
            return;
        await LoadCommitFilePreviewAsync(row);
    }

    private async void LoadExpandedCommitFile(object sender, RoutedEventArgs e)
    {
        if (sender is Expander { IsExpanded: true, DataContext: CommitFilePreview row })
            await LoadCommitFilePreviewAsync(row);
    }

    private async Task LoadCommitFilePreviewAsync(CommitFilePreview row)
    {
        if (_commitPreviewRequest is not { } request || row.IsLoading || row.Preview is not null
            || CommitChangedFiles.ItemsSource is not CommitFilePreview[] files || !files.Contains(row))
            return;
        row.IsLoading = true;
        row.Preview = UiText.Get("正在读取差异…");
        var encoding = CurrentDiffEncoding;
        var token = request.Token;
        try
        {
            await _commitPreviewSlots.WaitAsync(token);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(25));
                var text = await Task.Run(async () =>
                {
                    var patch = await PatchPreview.PatchAsync(row.Repository, row.File, row.Commit, timeout.Token, row.Parent);
                    return PatchPreview.DisplayPatch(patch, encoding, row.Repository.Kind, out _);
                }, timeout.Token);
                if (!token.IsCancellationRequested)
                    row.Preview = string.IsNullOrWhiteSpace(text) ? UiText.Get("此文件没有可显示的文本差异。") : text;
            }
            finally
            {
                _commitPreviewSlots.Release();
            }
        }
        catch (OperationCanceledException)
        {
            if (!token.IsCancellationRequested)
                row.Preview = UiText.Get("读取超时，请刷新重试。");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or XmlException)
        {
            if (!token.IsCancellationRequested)
                row.Preview = error.Message;
        }
        finally
        {
            row.IsLoading = false;
        }
    }

    private bool _commitFilesExpanded;

    private void SetCommitExpansionState(bool expanded)
    {
        _commitFilesExpanded = expanded;
        ExpandCommitFiles.SetBinding(ContentControl.ContentProperty, UiText.Bind(() => UiText.Get(expanded ? "全部折叠" : "全部展开")));
    }

    private void SetCommitFilesExpanded(object sender, RoutedEventArgs e)
    {
        if (CommitChangedFiles.ItemsSource is not CommitFilePreview[] files)
            return;
        var expand = !_commitFilesExpanded;
        foreach (var file in files)
            file.IsExpanded = expand;
        SetCommitExpansionState(expand);
    }

    private void OpenCommitFile(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: CommitFilePreview row })
            OpenSummaryFile(row.File);
    }

    private void CopyCommitIdentity(object sender, RoutedEventArgs e) => CopyContextText(CommitIdentity.Text);

    private void NavigateCommitParent(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ParentChoice parent })
            return;
        var row = CommitList.Items.OfType<HistoryRow>().FirstOrDefault(item => item.Commit.Id == parent.Id);
        if (row is not null)
        {
            CommitList.SelectedItems.Clear();
            CommitList.SelectedItem = row;
            CommitList.ScrollIntoView(row);
            return;
        }
        HistorySearchMode.SelectedIndex = 0;
        HistorySearchBox.Text = parent.Id;
        StartHistorySearch(parent.Id);
    }
}
