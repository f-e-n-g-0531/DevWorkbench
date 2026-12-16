using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace DevWorkbench.Desktop;

internal sealed record GitHubNotification(string Id, string Repository, string Title, string Reason, string Updated, Uri Link);

internal sealed class GitHubNotificationsWindow : WorkbenchDialog
{
    private readonly DataGrid _list = new() { AutoGenerateColumns = false, IsReadOnly = true, CanUserAddRows = false,
        SelectionMode = DataGridSelectionMode.Single };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _refresh = new() { Content = UiText.Get("刷新"), Padding = new(9, 3, 9, 3) };
    private readonly Button _open = new() { Content = UiText.Get("在 GitHub 打开"), Padding = new(9, 3, 9, 3), Margin = new(6, 0, 0, 0) };
    private readonly Button _read = new() { Content = UiText.Get("标为已读"), Padding = new(9, 3, 9, 3), Margin = new(6, 0, 0, 0) };
    private readonly CancellationTokenSource _closed = new();
    private bool _busy;

    internal GitHubNotificationsWindow()
    {
        Title = UiText.Get("GitHub 通知");
        _status.SetResourceReference(TextBlock.ForegroundProperty, "WorkbenchMuted");
        Width = 820;
        Height = 500;
        MinWidth = 500;
        MinHeight = 300;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _list.Columns.Add(new DataGridTextColumn { Header = UiText.Get("仓库"), Binding = new Binding("Repository"), Width = 165 });
        _list.Columns.Add(new DataGridTextColumn { Header = UiText.Get("主题"), Binding = new Binding("Title"), Width = new(1, DataGridLengthUnitType.Star) });
        _list.Columns.Add(new DataGridTextColumn { Header = UiText.Get("原因"), Binding = new Binding("Reason"), Width = 105 });
        _list.Columns.Add(new DataGridTextColumn { Header = UiText.Get("更新时间"), Binding = new Binding("Updated"), Width = 145 });

        var layout = new DockPanel { Margin = new(15) };
        var actions = new WrapPanel { Margin = new(0, 0, 0, 8) };
        actions.Children.Add(_refresh);
        actions.Children.Add(_open);
        actions.Children.Add(_read);
        DockPanel.SetDock(actions, Dock.Top);
        DockPanel.SetDock(_status, Dock.Bottom);
        layout.Children.Add(actions);
        layout.Children.Add(_status);
        layout.Children.Add(_list);
        Content = layout;

        UpdateControls();
        _list.SelectionChanged += (_, _) => UpdateControls();
        _list.MouseDoubleClick += (_, _) => Open();
        _refresh.Click += async (_, _) => await LoadNotifications();
        _open.Click += (_, _) => Open();
        _read.Click += async (_, _) =>
        {
            if (_list.SelectedItem is GitHubNotification item)
                await HandleRequest(async token =>
                {
                    await ReadGhAsync(["api", "--hostname", "github.com", "--method", "PATCH", $"notifications/threads/{item.Id}"], token);
                    await RefreshRows(token);
                });
        };
        Loaded += async (_, _) => await LoadNotifications();
        Closed += (_, _) => _closed.Cancel();
    }

    private void UpdateControls()
    {
        _refresh.IsEnabled = !_busy;
        _open.IsEnabled = _read.IsEnabled = !_busy && _list.SelectedItem is GitHubNotification;
    }

    private void Open()
    {
        if (_list.SelectedItem is not GitHubNotification item)
            return;
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(item.Link.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Win32Exception error)
        {
            _status.Text = error.Message;
        }
    }

    private Task LoadNotifications() => HandleRequest(RefreshRows);

    private async Task RefreshRows(CancellationToken token)
    {
        var response = await ReadGhAsync(["api", "--hostname", "github.com", "notifications?per_page=50"], token);
        var rows = Parse(response);
        _list.ItemsSource = rows;
        _status.Text = rows.Length == 0 ? UiText.Get("没有未读通知。") : UiText.Format("显示最近 {0} 条未读通知。", rows.Length);
    }

    private async Task HandleRequest(Func<CancellationToken, Task> request)
    {
        if (_busy)
            return;
        _busy = true;
        _status.Text = UiText.Get("正在访问 GitHub…");
        UpdateControls();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            await request(deadline.Token);
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested) { }
        catch (OperationCanceledException) { _status.Text = UiText.Get("GitHub 请求超时。"); }
        catch (Exception error) when (error is IOException or Win32Exception or JsonException)
        {
            _status.Text = error is Win32Exception { NativeErrorCode: 2 }
                ? UiText.Get("找不到 GitHub CLI（gh.exe）。") : error.Message;
        }
        finally
        {
            _busy = false;
            UpdateControls();
        }
    }

    private static async Task<string> ReadGhAsync(string[] arguments, CancellationToken token)
    {
        var start = new ProcessStartInfo("gh.exe")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.StandardOutputEncoding = System.Text.Encoding.UTF8;
        start.StandardErrorEncoding = System.Text.Encoding.UTF8;
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new IOException(UiText.Get("无法启动 GitHub CLI。"));
        var output = process.StandardOutput.ReadToEndAsync(token);
        var error = process.StandardError.ReadToEndAsync(token);
        try
        {
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            throw;
        }
        if (process.ExitCode != 0)
            throw new IOException((await error).Trim());
        return await output;
    }

    internal static GitHubNotification[] Parse(string json)
    {
        using var data = JsonDocument.Parse(json);
        if (data.RootElement.ValueKind != JsonValueKind.Array)
            throw new JsonException(UiText.Get("GitHub 返回了无法识别的通知列表。"));
        var rows = new List<GitHubNotification>();
        foreach (var item in data.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("repository", out var repository)
                || !item.TryGetProperty("subject", out var subject))
                continue;
            var id = Value(item, "id");
            if (id.Length == 0 || !id.All(char.IsAsciiDigit))
                continue;
            var target = new Uri("https://github.com/notifications");
            if (Uri.TryCreate(Value(repository, "html_url"), UriKind.Absolute, out var url) && IsGitHub(url))
            {
                target = url;
                if (Uri.TryCreate(Value(subject, "url"), UriKind.Absolute, out var api)
                    && api.Scheme == Uri.UriSchemeHttps && api.Host == "api.github.com")
                {
                    var pieces = api.AbsolutePath.Trim('/').Split('/');
                    if (pieces is ["repos", _, _, "pulls" or "issues" or "commits", var number])
                    {
                        var part = pieces[3] switch { "pulls" => "pull", "commits" => "commit", _ => "issues" };
                        target = new Uri($"{url.AbsoluteUri.TrimEnd('/')}/{part}/{Uri.EscapeDataString(number)}");
                    }
                }
            }
            var date = Value(item, "updated_at");
            if (DateTimeOffset.TryParse(date, out var updated))
                date = updated.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
            rows.Add(new(id, Value(repository, "full_name"), Value(subject, "title"), Value(item, "reason"), date, target));
        }
        return rows.ToArray();

        static string Value(JsonElement item, string key) => item.ValueKind == JsonValueKind.Object
            && item.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

        static bool IsGitHub(Uri url) => url.Scheme == Uri.UriSchemeHttps && url.Host == "github.com" && url.IsDefaultPort
            && url.UserInfo.Length == 0;
    }
}
