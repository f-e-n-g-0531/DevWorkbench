using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace DevWorkbench.Desktop;

internal partial class FileHistoryWindow : Window
{
    private readonly VcsView _source;
    private readonly VcsRepository _repository;
    private readonly HistoryFileVersion _start;
    private readonly CancellationTokenSource _lifetime = new();
    private FileHistoryEntry[] _entries = [];
    private int _limit = 300;
    private DateTime _first;
    private double _days;

    internal FileHistoryWindow(VcsView source, VcsRepository repository, HistoryFileVersion start, string scope)
    {
        _source = source;
        _repository = repository;
        _start = start;
        InitializeComponent();
        Title = $"{UiText.Get("文件历史")} · {start.Path}";
        FilePath.Text = start.Path;
        Scope.Text = $"{repository.Name}   /   {scope}";
        Resources["FileChangeBadge"] = Preview.FindResource("FileChangeBadge");
        Preview.SetDiffEncoding(source.CurrentDiffEncoding);
        Preview.SetDiffLayout("Split");
        Preview.Visibility = Visibility.Hidden;
        Loaded += async (_, _) => await LoadEntries();
        Closed += (_, _) =>
        {
            _lifetime.Cancel();
            Preview.Close();
            _lifetime.Dispose();
        };
    }

    private async void LoadMore(object sender, RoutedEventArgs e)
    {
        _limit += 300;
        await LoadEntries();
    }

    private async Task LoadEntries()
    {
        More.Visibility = Visibility.Collapsed;
        Notice.Visibility = Visibility.Visible;
        Notice.Text = UiText.Get("正在读取历史…");
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        request.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            var result = await Task.Run(() => VcsFileHistory.FileHistoryAsync(_repository, _start, _limit + 1, request.Token), request.Token);
            request.Token.ThrowIfCancellationRequested();
            var previous = (Entries.SelectedItem as FileHistoryEntry)?.Commit.Id;
            _entries = result.Take(_limit).ToArray();
            Entries.ItemsSource = _entries;
            More.Visibility = result.Length > _limit ? Visibility.Visible : Visibility.Collapsed;
            if (_entries.Length == 0)
            {
                Notice.Text = UiText.Get("没有找到文件历史。");
                Preview.Visibility = Visibility.Hidden;
                return;
            }
            Notice.Visibility = Visibility.Collapsed;
            Entries.SelectedItem = _entries.FirstOrDefault(e => e.Commit.Id == previous) ?? _entries[0];
            Entries.ScrollIntoView(Entries.SelectedItem);
        }
        catch (OperationCanceledException)
        {
            Notice.Text = UiText.Get("读取超时，请刷新重试。");
        }
        catch (Exception error)
        {
            Notice.Text = error.Message;
        }
    }

    private void SelectEntry(object sender, SelectionChangedEventArgs e)
    {
        if (Entries.SelectedItem is not FileHistoryEntry entry) return;
        Preview.Visibility = Visibility.Visible;
        Preview.PreviewHistoryEntry(_repository, entry);
        DrawTimeline();
    }

    private void SelectForMenu(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(Entries, e.OriginalSource as DependencyObject) is ListBoxItem item)
            item.IsSelected = true;
    }

    private void OpenMenu(object sender, ContextMenuEventArgs e)
    {
        if (Entries.SelectedItem is FileHistoryEntry entry)
            _source.FileHistoryActions(Entries.ContextMenu, _repository, entry);
        else e.Handled = true;
    }

    private void InvokeAction(string id)
    {
        if (Entries.SelectedItem is not FileHistoryEntry entry) return;
        _source.FileHistoryActions(Entries.ContextMenu, _repository, entry);
        var command = Entries.ContextMenu.Items.OfType<MenuItem>().First(item => AutomationProperties.GetAutomationId(item) == id);
        if (command.IsEnabled) command.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private void RevealEntry(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left && ItemsControl.ContainerFromElement(Entries, e.OriginalSource as DependencyObject) is ListBoxItem)
            InvokeAction("RevealCommit");
    }

    private void ListKey(object sender, KeyEventArgs e)
    {
        var action = (e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers) switch
        {
            (Key.C, ModifierKeys.Control) => "CopyId",
            (Key.C, ModifierKeys.Control | ModifierKeys.Shift) => "CopyInfo",
            (Key.O, ModifierKeys.Control | ModifierKeys.Shift | ModifierKeys.Alt) => "Open",
            (Key.Enter, ModifierKeys.None) => "RevealCommit",
            _ => null
        };
        if (action is null) return;
        e.Handled = true;
        InvokeAction(action);
    }

    private void DrawTimeline(object? sender = null, SizeChangedEventArgs? args = null)
    {
        var width = Timeline.ActualWidth;
        Timeline.Children.Clear();
        if (width < 1) return;
        var dates = _entries.Where(e => e.Commit.Date.HasValue).Select(e => e.Commit.Date!.Value.LocalDateTime).ToArray();
        if (dates.Length == 0) return;
        _first = dates.Min().Date;
        _days = (dates.Max().Date - _first).Days + 1;
        var monthScale = _days > 120;
        var count = monthScale ? (dates.Max().Year - _first.Year) * 12 + dates.Max().Month - _first.Month + 1 : (int)_days;
        var step = Math.Max(1, (int)Math.Ceiling(count * 65 / width));
        for (int i = 0; i < count; i += step)
        {
            var date = monthScale ? new DateTime(_first.Year, _first.Month, 1).AddMonths(i) : _first.AddDays(i);
            var x = Math.Max(0, X(date));
            Bar(x, 1, 21, "WorkbenchStrongLine");
            if (x + 58 > width) continue;
            var label = new TextBlock { Text = date.ToString(monthScale ? "yyyy-MM" : "MM-dd"), FontSize = 11 };
            label.SetResourceReference(ForegroundProperty, "WorkbenchMuted");
            Canvas.SetTop(label, 24);
            Canvas.SetLeft(label, x + 3);
            Timeline.Children.Add(label);
        }
        foreach (var group in dates.GroupBy(d => (int)X(d) / 3))
            Bar(group.Key * 3, 2, Math.Min(20, 8 + group.Count() * 3), "WorkbenchMuted");
        if (Entries.SelectedItem is FileHistoryEntry { Commit.Date: { } selected })
            Bar(Math.Min(width - 3, X(selected.LocalDateTime)), 3, 22, "WorkbenchAccent");

        double X(DateTime date) => (date - _first).TotalDays / _days * width;
        void Bar(double x, double w, double height, string resource)
        {
            var bar = new Border { Width = w, Height = height };
            bar.SetResourceReference(BackgroundProperty, resource);
            Canvas.SetLeft(bar, x);
            Canvas.SetTop(bar, 22 - height);
            Timeline.Children.Add(bar);
        }
    }

    private void ChooseDate(object sender, MouseButtonEventArgs e)
    {
        if (_days <= 0) return;
        var day = e.GetPosition(Timeline).X / Timeline.ActualWidth * _days;
        var nearest = _entries.Where(row => row.Commit.Date.HasValue)
            .MinBy(row => Math.Abs((row.Commit.Date!.Value.LocalDateTime - _first).TotalDays - day));
        if (nearest is null) return;
        Entries.SelectedItem = nearest;
        Entries.ScrollIntoView(nearest);
    }
}
