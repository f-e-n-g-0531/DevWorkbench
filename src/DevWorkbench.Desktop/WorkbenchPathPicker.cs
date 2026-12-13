using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace DevWorkbench.Desktop;

internal sealed class WorkbenchPathPicker : WorkbenchDialog
{
    internal enum Mode { Folder, OpenFile, SaveFile }

    private readonly Mode _mode;
    private readonly TextBox _location = new();
    private readonly TextBox _name = new();
    private readonly ListBox _entries = new() { DisplayMemberPath = nameof(Entry.Label) };
    private readonly ComboBox _types = new() { DisplayMemberPath = nameof(FileType.Label) };
    private readonly TextBlock _error = new() { TextWrapping = TextWrapping.Wrap };
    private string _directory = "";
    private int _navigation;

    internal string? InitialDirectory { get; set; }
    internal string FileName { get; set; } = "";
    internal string FolderName { get; private set; } = "";
    internal string Filter { get; set; } = "";
    internal string DefaultExt { get; set; } = "";

    internal WorkbenchPathPicker(Mode mode)
    {
        _mode = mode;
        Title = UiText.Get(mode == Mode.SaveFile ? "保存" : "打开");
        Width = 700; Height = 505; MinWidth = 450; MinHeight = 340;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(16) };
        Content = root;
        var toolbar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        Add(root, toolbar, Dock.Top);
        var places = new ComboBox { Width = 145, Margin = new Thickness(0, 0, 8, 0), DisplayMemberPath = nameof(Entry.Label) };
        AutomationProperties.SetName(places, UiText.Get("常用位置"));
        Add(toolbar, places, Dock.Left);
        Add(toolbar, Command("前往", async () => await NavigateAsync(_location.Text)), Dock.Right);
        Add(toolbar, Command("上一级", async () =>
        {
            if (_directory.Length > 0 && Path.GetDirectoryName(_directory) is { } parent)
                await NavigateAsync(parent);
        }), Dock.Right);
        AutomationProperties.SetName(_location, UiText.Get("当前位置"));
        toolbar.Children.Add(_location);
        _location.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await NavigateAsync(_location.Text);
        };

        var footer = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        Add(root, footer, Dock.Bottom);
        if (mode != Mode.Folder)
            footer.Children.Add(Field("文件名", _name));
        if (mode == Mode.SaveFile || mode == Mode.OpenFile)
            footer.Children.Add(Field("文件类型", _types));
        _error.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchWarning");
        footer.Children.Add(_error);
        var actions = new DockPanel { Margin = new Thickness(0, 10, 0, 0), LastChildFill = false };
        footer.Children.Add(actions);
        if (mode != Mode.OpenFile)
            Add(actions, Command("新建文件夹", NewFolderAsync), Dock.Left);
        var cancel = new Button { Content = UiText.Get("取消"), IsCancel = true, MinWidth = 86 };
        Add(actions, cancel, Dock.Right);
        var accept = Command(mode switch { Mode.Folder => "选择文件夹", Mode.SaveFile => "保存", _ => "打开" }, AcceptAsync);
        accept.IsDefault = true;
        accept.MinWidth = 86;
        accept.SetResourceReference(StyleProperty, "PrimaryButton");
        AutomationProperties.SetAutomationId(accept, "PathPickerAccept");
        Add(actions, accept, Dock.Right);

        AutomationProperties.SetAutomationId(_location, "PathPickerLocation");
        AutomationProperties.SetAutomationId(_name, "PathPickerFileName");
        AutomationProperties.SetName(_entries, UiText.Get("文件和文件夹"));
        root.Children.Add(_entries);
        _entries.SelectionChanged += (_, _) =>
        {
            if (_entries.SelectedItem is Entry { IsDirectory: false } file) _name.Text = Path.GetFileName(file.Path);
        };
        _entries.MouseDoubleClick += async (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(_entries, source) is ListBoxItem)
                await OpenEntryAsync();
        };
        _entries.PreviewKeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter || _entries.SelectedItem is not Entry) return;
            e.Handled = true;
            await OpenEntryAsync();
        };
        Loaded += async (_, _) =>
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            places.ItemsSource = new[] { new Entry(home, UiText.Get("用户目录"), true), new Entry(desktop, UiText.Get("桌面"), true) }
                .Where(entry => entry.Path.Length > 0).Concat(Directory.GetLogicalDrives().Select(path => new Entry(path, path, true)));
            places.SelectionChanged += async (_, _) =>
            {
                if (places.SelectedItem is not Entry place) return;
                places.SelectedIndex = -1;
                await NavigateAsync(place.Path);
            };
            _name.Text = FileName;
            var parts = Filter.Split('|');
            _types.ItemsSource = parts.Chunk(2).Where(pair => pair.Length == 2).Select(pair => new FileType(pair[0], pair[1])).ToArray();
            _types.SelectedIndex = 0;
            _types.Visibility = _types.HasItems ? Visibility.Visible : Visibility.Collapsed;
            _types.SelectionChanged += async (_, _) => await NavigateAsync(_directory);
            _location.Text = InitialDirectory ?? (home.Length == 0 ? Environment.CurrentDirectory : home);
            await NavigateAsync(_location.Text);
        };
        Closed += (_, _) => _navigation++;
    }

    internal bool? ShowDialog(Window? owner)
    {
        if (owner is { IsVisible: true }) Owner = owner;
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        return ShowDialog();
    }

    private async Task NavigateAsync(string path)
    {
        var request = ++_navigation;
        var previousInput = _location.Text;
        try
        {
            var directory = Resolve(path);
            var patterns = (_types.SelectedItem as FileType)?.Pattern.Split(';') ?? ["*"];
            var entries = await Task.Run(() => new DirectoryInfo(directory)
                .EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = FileAttributes.System })
                .Where(item => item is DirectoryInfo || (_mode != Mode.Folder && patterns.Any(pattern =>
                    System.IO.Enumeration.FileSystemName.MatchesWin32Expression(pattern == "*.*" ? "*" : pattern, item.Name))))
                .OrderByDescending(item => item is DirectoryInfo).ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
                .Select(item => new Entry(item.FullName, item is DirectoryInfo ? item.Name + Path.DirectorySeparatorChar : item.Name, item is DirectoryInfo)).ToArray());
            if (request != _navigation) return;
            _directory = directory;
            if (_location.Text == previousInput) _location.Text = directory;
            _entries.ItemsSource = entries;
            _error.Text = "";
        }
        catch (Exception error) when (IsPathError(error))
        {
            if (request == _navigation) _error.Text = error.Message;
        }
    }

    private Task OpenEntryAsync() => _entries.SelectedItem is Entry { IsDirectory: true } folder
        ? NavigateAsync(folder.Path) : AcceptAsync();

    private async Task AcceptAsync()
    {
        try
        {
            if (_mode == Mode.Folder)
            {
                var candidate = string.Equals(_location.Text, _directory, StringComparison.OrdinalIgnoreCase)
                    && _entries.SelectedItem is Entry folder ? folder.Path : _location.Text;
                FolderName = Resolve(candidate);
                if (!Directory.Exists(FolderName)) throw new DirectoryNotFoundException(UiText.Get("找不到该文件夹。"));
            }
            else
            {
                var path = Resolve(_name.Text, Resolve(_location.Text));
                if (Directory.Exists(path)) { await NavigateAsync(path); return; }
                if (_mode == Mode.OpenFile && !File.Exists(path)) throw new FileNotFoundException(UiText.Get("找不到该文件。"));
                if (_mode == Mode.SaveFile)
                {
                    var extension = Path.GetExtension((_types.SelectedItem as FileType)?.Pattern.Split(';')[0] ?? "");
                    if (extension is ".*" or "") extension = DefaultExt;
                    if (!Path.HasExtension(path) && extension.Length > 0) path = Path.ChangeExtension(path, extension);
                    if (!Directory.Exists(Path.GetDirectoryName(path))) throw new DirectoryNotFoundException(UiText.Get("找不到该文件夹。"));
                    if (File.Exists(path) && WorkbenchMessage.Show(this, UiText.Format("文件已存在，是否覆盖？\n{0}", path), Title,
                            MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                }
                FileName = path;
            }
            DialogResult = true;
        }
        catch (Exception error) when (IsPathError(error)) { _error.Text = error.Message; }
    }

    private async Task NewFolderAsync()
    {
        try
        {
            var parent = Resolve(_location.Text);
            var name = new TextBox { MinWidth = 280 };
            var dialog = new WorkbenchDialog { Title = UiText.Get("新建文件夹"), Owner = this, ShowInTaskbar = false,
                SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(Field("文件夹名称", name));
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var create = new Button { Content = UiText.Get("确定"), IsDefault = true, MinWidth = 80, Margin = new Thickness(0, 0, 8, 0) };
            create.Click += (_, _) => dialog.DialogResult = true;
            actions.Children.Add(create);
            actions.Children.Add(new Button { Content = UiText.Get("取消"), IsCancel = true, MinWidth = 80 });
            panel.Children.Add(actions);
            dialog.Content = panel;
            dialog.Loaded += (_, _) => name.Focus();
            if (dialog.ShowDialog() != true) return;
            var leaf = name.Text.Trim();
            if (leaf is "" or "." or ".." || leaf.EndsWith('.') || leaf.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new ArgumentException(UiText.Get("请输入有效的文件夹名称。"));
            var directory = Path.Combine(parent, leaf);
            Directory.CreateDirectory(directory);
            await NavigateAsync(directory);
        }
        catch (Exception error) when (IsPathError(error)) { _error.Text = error.Message; }
    }

    private string Resolve(string path, string? parent = null)
    {
        var value = path.Trim().Trim('"');
        if (_mode == Mode.Folder || parent is null) value = Environment.ExpandEnvironmentVariables(value);
        if (value.Length == 0) throw new ArgumentException(UiText.Get("请输入路径。"));
        return Path.GetFullPath(value, parent ?? (_directory.Length == 0 ? Environment.CurrentDirectory : _directory));
    }

    private static bool IsPathError(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static Button Command(string label, Func<Task> action)
    {
        var button = new Button { Content = UiText.Get(label), Margin = new Thickness(6, 0, 6, 0) };
        button.Click += async (_, _) => await action();
        return button;
    }

    private static void Add(DockPanel panel, UIElement child, Dock dock)
    {
        DockPanel.SetDock(child, dock);
        panel.Children.Add(child);
    }

    private static DockPanel Field(string caption, FrameworkElement control)
    {
        var field = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var label = new Label { Content = UiText.Get(caption), Target = control, Width = 88 };
        label.SetResourceReference(ForegroundProperty, "WorkbenchText");
        field.SetBinding(VisibilityProperty, new System.Windows.Data.Binding(nameof(Visibility)) { Source = control });
        Add(field, label, Dock.Left);
        field.Children.Add(control);
        return field;
    }

    private sealed record Entry(string Path, string Label, bool IsDirectory);
    private sealed record FileType(string Label, string Pattern);
}
