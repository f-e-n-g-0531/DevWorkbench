using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static partial class VcsReader
{
    internal static bool IsImage(string path) => Path.GetExtension(path).ToLowerInvariant()
        is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".tif" or ".tiff" or ".ico";

    internal static async Task<(byte[]? Before, byte[]? After)> GitImagesAsync(VcsRepository repository, VcsChange file,
        VcsCommit? commit, string? parent, CancellationToken token, bool toWorkingTree = false)
    {
        await RequireGitRootAsync(repository, token);
        var oldPath = file.OldPath ?? file.Path;
        return file.Area switch
        {
            ChangeArea.History when toWorkingTree =>
                (file.Status == "A" ? null : await Blob($"{parent}:{oldPath}"),
                    file.Status == "D" ? null : await Worktree()),
            ChangeArea.History when commit is not null =>
                (file.Status == "A" || (parent ?? commit.FirstParent) is not { } id ? null : await Blob($"{id}:{oldPath}"),
                    file.Status == "D" ? null : await Blob($"{commit.Id}:{file.Path}")),
            ChangeArea.Staged => (file.Status == "A" ? null : await Blob($"HEAD:{oldPath}"),
                file.Status == "D" ? null : await Blob($":{file.Path}")),
            ChangeArea.Working => (file.Status == "A" ? null : await Blob($":{oldPath}"),
                file.Status == "D" ? null : await Worktree()),
            ChangeArea.Untracked => (null, await Worktree()),
            _ => throw new InvalidDataException(UiText.Get("当前变更类型无法预览图片。"))
        };

        async Task<byte[]> Blob(string spec)
        {
            var result = await RunAsync(repository, token, ["cat-file", "blob", spec], null, binary: true);
            if (result.ExitCode != 0)
                throw new IOException(result.Error.Trim());
            return Encoding.Latin1.GetBytes(result.Output);
        }

        async Task<byte[]> Worktree()
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.Path));
            var path = Path.GetFullPath(file.Path, root);
            var relative = Path.GetRelativePath(root, path);
            if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
                throw new InvalidDataException(UiText.Get("图片路径超出当前仓库。"));
            for (var candidate = path; !candidate.Equals(root, StringComparison.OrdinalIgnoreCase); candidate = Path.GetDirectoryName(candidate)!)
                if (File.GetAttributes(candidate).HasFlag(FileAttributes.ReparsePoint))
                    throw new InvalidDataException(UiText.Get("图片路径包含符号链接。"));
            await using var input = File.OpenRead(path);
            const int limit = 12 * 1024 * 1024;
            if (input.Length > limit)
                throw new InvalidDataException(UiText.Get("图片超过 12 MiB 预览上限。"));
            var bytes = new byte[(int)input.Length + 1];
            var count = await input.ReadAtLeastAsync(bytes, bytes.Length, false, token);
            if (count == bytes.Length)
                throw new InvalidDataException(UiText.Get("图片内容已变化，请重新打开。"));
            return bytes[..count];
        }
    }
}

internal sealed class ImageComparisonWindow : WorkbenchDialog
{
    internal ImageComparisonWindow(string path, BitmapSource? before, BitmapSource? after)
    {
        Title = UiText.Format("图片差异 · {0}", path);
        Width = 890;
        Height = 600;
        MinWidth = 500;
        MinHeight = 335;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var sideBySide = new Grid();
        sideBySide.ColumnDefinitions.Add(new());
        sideBySide.ColumnDefinitions.Add(new());
        sideBySide.Children.Add(CreateSide(UiText.Get("之前"), before));
        var right = CreateSide(UiText.Get("之后"), after);
        Grid.SetColumn(right, 1);
        sideBySide.Children.Add(right);
        var tabs = new TabControl { Margin = new(12) };
        tabs.Items.Add(new TabItem { Header = UiText.Get("并排"), Content = sideBySide });

        if (before is not null && after is not null)
        {
            var overlay = new Grid();
            overlay.SetResourceReference(Panel.BackgroundProperty, "WorkbenchChrome");
            var back = new Image { Source = before, Stretch = Stretch.Uniform, Margin = new(8) };
            var front = new Image { Source = after, Stretch = Stretch.Uniform, Opacity = .5, Margin = new(8) };
            overlay.Children.Add(back);
            overlay.Children.Add(front);
            var blend = new Slider { Minimum = 0, Maximum = 1, Value = .5, Margin = new(15, 8, 15, 5) };
            blend.ValueChanged += (_, eventArgs) => front.Opacity = eventArgs.NewValue;
            var panel = new DockPanel();
            DockPanel.SetDock(blend, Dock.Top);
            panel.Children.Add(blend);
            panel.Children.Add(overlay);
            tabs.Items.Add(new TabItem { Header = UiText.Get("叠加"), Content = panel });
        }
        var focus = new Button { Content = UiText.Get("专注对比"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new(12, 8, 12, 0) };
        focus.Click += (_, _) => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        StateChanged += (_, _) => focus.Content = WindowState == WindowState.Maximized ? UiText.Get("退出专注") : UiText.Get("专注对比");
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || WindowState != WindowState.Maximized)
                return;
            WindowState = WindowState.Normal;
            e.Handled = true;
        };

        var layout = new DockPanel();
        DockPanel.SetDock(focus, Dock.Top);
        layout.Children.Add(focus);
        layout.Children.Add(tabs);
        Content = layout;
    }

    internal static BitmapSource? Decode(byte[]? data)
    {
        if (data is null)
            return null;
        using var buffer = new MemoryStream(data);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.DecodePixelWidth = 1800;
        image.StreamSource = buffer;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static DockPanel CreateSide(string label, BitmapSource? source)
    {
        var panel = new DockPanel { Margin = new(7) };
        panel.SetResourceReference(Panel.BackgroundProperty, "WorkbenchChrome");
        var header = new TextBlock { Text = label, Padding = new Thickness(6, 4, 6, 4) };
        DockPanel.SetDock(header, Dock.Top);
        panel.Children.Add(header);
        panel.Children.Add(source is null
            ? new TextBlock { Text = UiText.Get("此侧没有文件"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
            : new Image { Source = source, Stretch = Stretch.Uniform, Margin = new(8) });
        return panel;
    }
}

public partial class VcsView
{
    private void UpdateImageButton()
    {
        if (ShowImageButton is null)
            return;
        var available = _previewFile is { Area: not ChangeArea.Conflict } file && VcsReader.IsImage(file.Path)
            && RepositoryTabs.SelectedItem is VcsRepository { Kind: RepositoryKind.Git };
        ShowImageButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        ShowImageButton.IsEnabled = available && !_writing && !_openingGitAction;
    }

    private async void CompareImage(object sender, RoutedEventArgs e)
    {
        if (!ShowImageButton.IsEnabled || _previewFile is not { } file
            || RepositoryTabs.SelectedItem is not VcsRepository repository)
            return;
        var commit = HistoryView.IsChecked == true ? (CommitList.SelectedItem as HistoryRow)?.Commit : null;
        var parent = ComparisonParent.SelectedItem as ParentChoice;
        var pair = ActiveComparison;
        _openingGitAction = true;
        UpdateImageButton();
        NotifyRepositoryMenuChanged();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
            var bytes = await VcsReader.GitImagesAsync(repository, file,
                pair is null || pair.ToWorkingTree ? commit : VcsReader.AsCommit(pair.To),
                pair?.From ?? parent?.Id, timeout.Token, toWorkingTree: pair?.ToWorkingTree == true);
            var before = ImageComparisonWindow.Decode(bytes.Before);
            var after = ImageComparisonWindow.Decode(bytes.After);
            if (!_closed && Equals(RepositoryTabs.SelectedItem, repository) && _previewFile == file
                && ActiveComparison == pair)
                new ImageComparisonWindow(file.Label, before, after) { Owner = Window.GetWindow(this) }.ShowDialog();
        }
        catch (OperationCanceledException)
        {
            RecordOperation(repository, UiText.Get("图片对比"), UiText.Get("读取图片超时。"), VcsOperationResult.TimedOut);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or Win32Exception or NotSupportedException or FormatException)
        {
            RecordOperation(repository, UiText.Get("图片对比"), UiText.Format("无法预览图片。{0}", error.Message), VcsOperationResult.Failed);
        }
        finally
        {
            _openingGitAction = false;
            UpdateImageButton();
            NotifyRepositoryMenuChanged();
        }
    }
}
