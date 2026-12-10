using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;

namespace DevWorkbench.Desktop;

internal sealed partial class UpdateWindow : WorkbenchDialog
{
    private readonly DesktopSession _session;
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _check;
    private DesktopRelease? _release;
    private DesktopUpdateInstaller? _preparedUpdate;
    private bool _closed;

    internal UpdateWindow(DesktopSession session)
    {
        _session = session;
        InitializeComponent();
        var version = DesktopUpdates.CurrentVersion;
        CurrentVersionText.Text = $"{version} · {version.Channel}";
        ChannelBox.SelectedIndex = session.ReadUpdateChannel() == UpdateChannel.Preview ? 1 : 0;
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        _lifetime.Cancel();
        _lifetime.Dispose();
        _preparedUpdate?.Discard();
        base.OnClosed(e);
    }

    private async void CheckOnLoad(object sender, RoutedEventArgs e)
    {
        Loaded -= CheckOnLoad;
        await CheckAsync();
    }

    private async void RetryCheck(object sender, RoutedEventArgs e) => await CheckAsync();

    private UpdateChannel SelectedChannel => ChannelBox.SelectedIndex == 1 ? UpdateChannel.Preview : UpdateChannel.Release;

    private async void ChangeChannel(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _closed)
            return;
        try
        {
            _session.RememberUpdateChannel(SelectedChannel);
            ChannelBox.ToolTip = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            ChannelBox.ToolTip = $"无法记住更新渠道。{error.Message}";
        }
        await CheckAsync();
    }

    private async Task CheckAsync()
    {
        var channel = SelectedChannel;
        _check?.Cancel();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _check = timeout;
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        _preparedUpdate?.Discard();
        _preparedUpdate = null;
        _release = null;
        DownloadButton.Content = "下载更新";
        RetryButton.Visibility = Visibility.Collapsed;
        DownloadButton.Visibility = Visibility.Collapsed;
        LatestVersionText.Text = "—";
        SetBusy(true, allowChannelChange: true);
        UpdateStatus.Text = $"正在检查 {channel} 渠道…";
        try
        {
            var release = await DesktopUpdates.CheckAsync(channel, timeout.Token);
            if (!IsCurrent())
                return;
            _release = release;
            LatestVersionText.Text = _release?.Version.ToString() ?? "—";
            if (_release is null)
            {
                UpdateStatus.Text = channel == UpdateChannel.Preview ? "暂无可用的预览版。" : "暂无正式发行版。";
                return;
            }
            var comparison = _release.Version.CompareTo(DesktopUpdates.CurrentVersion);
            DownloadButton.Visibility = comparison > 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateStatus.Text = comparison switch
            {
                > 0 => "发现新版本。下载完成后可重启并更新。",
                0 => $"当前已是 {channel} 渠道的最新版本。",
                _ => $"当前版本高于 {channel} 渠道的最新版本。"
            };
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
            or System.Xml.XmlException or OperationCanceledException)
        {
            if (IsCurrent())
            {
                UpdateStatus.Text = error is OperationCanceledException ? "检查更新超时。" : $"检查更新失败。{error.Message}";
                RetryButton.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (IsCurrent())
            {
                _check = null;
                SetBusy(false);
            }
        }

        bool IsCurrent() => !_closed && ReferenceEquals(_check, timeout);
    }

    private async void Download(object sender, RoutedEventArgs e)
    {
        if (_preparedUpdate is { } prepared)
        {
            RestartWithUpdate(prepared);
            return;
        }
        if (_release is not { } release)
            return;

        SetBusy(true);
        UpdateStatus.Text = "正在下载并校验更新包…";
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            var update = await DesktopUpdateInstaller.PrepareAsync(release, timeout.Token);
            if (_closed)
            {
                update.Discard();
                return;
            }
            _preparedUpdate = update;
            DownloadButton.Content = "重启并更新";
            UpdateStatus.Text = $"版本 {release.Version} 已准备就绪。重启后生效。";
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
            or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException)
        {
            if (!_closed)
                UpdateStatus.Text = error is OperationCanceledException ? "下载更新超时。" : $"下载更新失败。{error.Message}";
        }
        finally
        {
            if (!_closed)
                SetBusy(false);
        }
    }

    private void RestartWithUpdate(DesktopUpdateInstaller update)
    {
        if (Owner is MainWindow { CanRestartForUpdate: false })
        {
            UpdateStatus.Text = "版本控制操作仍在进行，完成后即可重启并更新。";
            return;
        }

        try
        {
            update.StartWorker(_session.Client.Profile.DataRoot);
            _preparedUpdate = null;
            DialogResult = true;
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            UpdateStatus.Text = $"无法启动更新程序。{error.Message}";
        }
    }

    private void OpenReleasePage(object sender, RoutedEventArgs e)
    {
        var page = _release?.Page ?? DesktopUpdates.ReleasesPage;
        try
        {
            using var browser = Process.Start(new ProcessStartInfo(page.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Win32Exception error)
        {
            UpdateStatus.Text = $"无法打开浏览器。{error.Message}";
        }
    }

    private void SetBusy(bool busy, bool allowChannelChange = false)
    {
        ChannelBox.IsEnabled = !busy || allowChannelChange;
        DownloadButton.IsEnabled = RetryButton.IsEnabled = ReleasePageButton.IsEnabled = !busy;
        UpdateProgress.IsIndeterminate = busy;
        UpdateProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }
}
