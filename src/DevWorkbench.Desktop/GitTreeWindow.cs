using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed record GitTreeFile(string Path, string ObjectId, bool IsSubmodule);

internal static partial class VcsReader
{
    internal static async Task<GitTreeFile[]> GitTreeAsync(VcsRepository repository, string commit, CancellationToken token)
    {
        var text = await CheckedAsync(repository, token, "ls-tree", "-r", "-z", commit);
        return text.Split('\0', StringSplitOptions.RemoveEmptyEntries).Select(entry =>
        {
            var fields = entry.Split('\t', 2);
            var header = fields[0].Split(' ');
            return new GitTreeFile(fields[1], header[2], header[1] != "blob");
        }).ToArray();
    }

    internal static async Task<string> GitFileInspectionAsync(VcsRepository repository, string commit,
        GitTreeFile file, int mode, CancellationToken token)
    {
        if (file.IsSubmodule)
            return UiText.Format("子模块提交 {0}", file.ObjectId);
        if (mode == 1)
            return await CheckedAsync(repository, token, "blame", "--date=short", commit, "--", file.Path);
        if (mode == 2)
            return await CheckedAsync(repository, token, "log", "--max-count=100", "--format=%h  %as  %an  %s",
                "--follow", "--no-notes", commit, "--", file.Path);

        var text = await CheckedAsync(repository, token, "cat-file", "blob", file.ObjectId);
        return text.Contains('\0') || text.Contains('\uFFFD') ? UiText.Get("文件无法以 UTF-8 文本预览。") : text;
    }
}

internal sealed class GitTreeWindow : WorkbenchDialog
{
    internal GitTreeWindow(VcsRepository repository, VcsCommit commit)
    {
        Title = UiText.Format("提交文件树 · {0}", commit.Abbreviation);
        Width = 885;
        Height = 610;
        MinWidth = 500;
        MinHeight = 320;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new GitTreeView(repository, commit);
    }
}

internal sealed class GitTreeView : UserControl
{
    private readonly VcsRepository _repository;
    private readonly string _commit;
    private readonly TreeView _tree = new();
    private readonly TextBox _preview = new()
    {
        IsReadOnly = true, FontFamily = new FontFamily("Consolas"), FontSize = 13,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly ComboBox _mode = new()
    {
        ItemsSource = new[] { UiText.Get("文件内容"), UiText.Get("逐行追踪"), UiText.Get("文件历史") }, SelectedIndex = 0, Width = 145, IsEnabled = false
    };
    private CancellationTokenSource? _request;
    private string? _fileToSelect;

    internal GitTreeView(VcsRepository repository, VcsCommit commit)
    {
        _repository = repository;
        _commit = commit.Id;
        _mode.SetResourceReference(StyleProperty, "CompactComboBox");
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new() { Width = new(266) });
        grid.ColumnDefinitions.Add(new() { Width = new(5) });
        grid.ColumnDefinitions.Add(new() { Width = new(1, GridUnitType.Star) });
        grid.Children.Add(_tree);
        var divider = new GridSplitter { Width = 5, HorizontalAlignment = HorizontalAlignment.Stretch };
        Grid.SetColumn(divider, 1);
        grid.Children.Add(divider);
        var content = new DockPanel();
        _mode.Margin = new(6, 4, 6, 4);
        _mode.HorizontalAlignment = HorizontalAlignment.Left;
        DockPanel.SetDock(_mode, Dock.Top);
        content.Children.Add(_mode);
        content.Children.Add(_preview);
        Grid.SetColumn(content, 2);
        grid.Children.Add(content);
        Content = grid;
        AutomationProperties.SetAutomationId(_tree, "GitTree");
        AutomationProperties.SetAutomationId(_mode, "GitTreeMode");
        AutomationProperties.SetAutomationId(_preview, "GitTreeText");
        _tree.SelectedItemChanged += (_, _) => Preview();
        _mode.SelectionChanged += (_, _) => Preview();
        Loaded += (_, _) => { if (!_tree.HasItems) ReadTree(); };
        Unloaded += (_, _) => { _request?.Cancel(); _request = null; };
    }

    private async void ReadTree()
    {
        _preview.Text = UiText.Get("正在读取提交文件树…");
        await LoadAsync(token => VcsReader.GitTreeAsync(_repository, _commit, token), files =>
        {
            var root = new Dictionary<string, TreeViewItem>(StringComparer.Ordinal);
            foreach (var file in files)
            {
                var paths = file.Path.Split('/');
                var parent = _tree.Items;
                var path = "";
                for (var i = 0; i < paths.Length - 1; i++)
                {
                    path += paths[i] + "/";
                    if (!root.TryGetValue(path, out var item))
                    {
                        item = new TreeViewItem { Header = paths[i] };
                        root.Add(path, item);
                        parent.Add(item);
                    }
                    parent = item.Items;
                }
                parent.Add(new TreeViewItem { Header = paths[^1], Tag = file, ToolTip = file.Path });
            }
            _preview.Text = files.Length == 0 ? UiText.Get("此提交的文件树为空。") : UiText.Get("选择文件以查看内容。");
            _mode.IsEnabled = files.Length > 0;
            if (_fileToSelect is { } pathToSelect)
                SelectFile(pathToSelect);
        });
    }

    internal void SelectFile(string path)
    {
        _fileToSelect = path;
        if (!_tree.HasItems)
            return;
        _fileToSelect = null;
        var segments = path.Split('/');
        var items = _tree.Items;
        for (var i = 0; i < segments.Length; i++)
        {
            var item = items.OfType<TreeViewItem>().FirstOrDefault(node => Equals(node.Header, segments[i]));
            if (item is null)
                return;
            if (i == segments.Length - 1)
            {
                item.IsSelected = true;
                item.BringIntoView();
                return;
            }
            item.IsExpanded = true;
            items = item.Items;
        }
    }

    private async void Preview()
    {
        if (!_tree.HasItems)
            return;
        if (_tree.SelectedItem is not TreeViewItem { Tag: GitTreeFile file })
        {
            var pending = _request;
            _request = null;
            pending?.Cancel();
            _preview.Text = UiText.Get("选择文件以查看内容。");
            return;
        }
        var mode = _mode.SelectedIndex;
        _preview.Text = UiText.Get("正在读取…");
        await LoadAsync(token => VcsReader.GitFileInspectionAsync(_repository, _commit, file, mode, token), text =>
        {
            _preview.Text = text;
            _preview.ScrollToHome();
        });
    }

    private async Task LoadAsync<T>(Func<CancellationToken, Task<T>> load, Action<T> display)
    {
        _request?.Cancel();
        using var request = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        _request = request;
        try
        {
            var value = await load(request.Token);
            if (IsLoaded && ReferenceEquals(_request, request) && !request.IsCancellationRequested)
                display(value);
        }
        catch (OperationCanceledException)
        {
            if (IsLoaded && ReferenceEquals(_request, request))
                _preview.Text = UiText.Get("读取超时。");
        }
        catch (Exception error) when (error is IOException or InvalidDataException or Win32Exception)
        {
            if (IsLoaded && ReferenceEquals(_request, request))
                _preview.Text = error.Message;
        }
        finally
        {
            if (ReferenceEquals(_request, request))
                _request = null;
        }
    }
}
