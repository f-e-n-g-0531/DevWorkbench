using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using DevWorkbench.Client;
using DevWorkbench.Core;
using static DesktopAutomation;
using static RepositoryFixture;
using static RepositoryScenarios;

var extended = args.Length == 5 && args[0] == "--extended-worker";
var isolated = extended || args.Length == 5 && args[0] == "--desktop-worker";
if (isolated)
{
    var log = new StreamWriter(args[2]) { AutoFlush = true };
    Console.SetOut(log);
    Console.SetError(log);
    IsolatedDesktop.Verify(args[1]);
    args = args[3..];
}
else if (args.Length == 3 && args[0] is "--isolated" or "--extended")
{
    return IsolatedDesktop.Run(args[1], args[2], args[0] == "--extended");
}
else if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: DevWorkbench.DesktopSmoke [--isolated|--extended] <joint publish directory> <test output parent>");
    return 1;
}

var publish = Path.GetFullPath(args[0]);
var desktop = Path.Combine(publish, "DevWorkbench.exe");
var hostPath = Path.Combine(publish, "host", "DevWorkbench.TaskHost.exe");
foreach (var path in new[] { desktop, hostPath, Path.Combine(publish, "host", "e_sqlite3.dll"),
    Path.Combine(publish, "LICENSE"), Path.Combine(publish, "THIRD-PARTY-NOTICES.md"),
    Path.Combine(publish, "licenses", "Microsoft.Data.Sqlite-MIT.txt"),
    Path.Combine(publish, "licenses", "SQLitePCLRaw-Apache-2.0.txt"),
    Path.Combine(publish, "licenses", "SQLitePCLRaw-NOTICE.txt") })
    Require(File.Exists(path), $"Missing release file: {path}");

var root = Directory.CreateDirectory(Path.GetFullPath(Path.Combine(args[1], $"desktop-{Guid.NewGuid():N}"))).FullName;
var firstPath = Directory.CreateDirectory(Path.Combine(root, "first workspace")).FullName;
var secondPath = Directory.CreateDirectory(Path.Combine(root, "second workspace")).FullName;
var profile = new HostProfile(Path.Combine(root, "profile"));
var client = new TaskHostClient(profile);
const string unicodeSvnPath = "改动 @svn.txt";
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
var svnPathEncoding = Encoding.GetEncoding((int)GetACP());
// Windows Subversion builds can pass paths through the system ANSI code page.
var svnPath = Path.Combine("nested folder", svnPathEncoding.GetString(svnPathEncoding.GetBytes(unicodeSvnPath)) == unicodeSvnPath
    ? unicodeSvnPath : "changes @svn.txt");
Console.WriteLine($"Smoke data: {root}; session {Process.GetCurrentProcess().SessionId}; interactive {Environment.UserInteractive}");
Console.WriteLine($"SVN fixture path: {svnPath}; Windows ANSI code page {svnPathEncoding.CodePage}");
using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
var token = deadline.Token;
Process? app = null;
var productionStopped = false;
try
{
    await CreateVcsFixture(firstPath, root, svnPath, token);
    app = StartDesktop(profile);
    var window = await MainWindow(app, token);
    await WaitText(window, "HostStatusIndicator", "宿主已连接", token);
    var host = await client.PingAsync(token);
    Require(host.TaskKinds.Count == 0, "Production host exposed a task type.");
    Require(FindPublishedHost(hostPath), "The packaged independent task host process did not start.");
    Console.WriteLine($"PASS: published WPF window started packaged host {host.InstanceId:D}");

    if (isolated && !extended)
    {
        var first = await client.OpenWorkspaceAsync(firstPath, token);
        await CloseWindow(app, window, token);
        app.Dispose();
        app = null;
        await File.WriteAllTextAsync(Path.Combine(profile.DataRoot, "desktop-workspace-id.txt"), first.Id.ToString("D"), token);
        app = StartDesktop(profile);
        window = await MainWindow(app, token);
        await WaitText(window, "RepositoryStatus", "smoke · 3 项变更", token);
        Require(window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, "Workspaces")) is null,
            "The redundant workspace dropdown is still in the window.");
        var refs = await Control(window, "ReferenceList", token);
        var branches = (ExpandCollapsePattern)(await TreeItem(refs, "分支列表", token)).GetCurrentPattern(ExpandCollapsePattern.Pattern);
        var tags = (ExpandCollapsePattern)(await TreeItem(refs, "标签", token)).GetCurrentPattern(ExpandCollapsePattern.Pattern);
        Require(branches.Current.ExpandCollapseState == ExpandCollapseState.Collapsed
            && tags.Current.ExpandCollapseState == ExpandCollapseState.Collapsed, "Branch and tag groups should start collapsed.");
        branches.Expand();
        tags.Expand();
        await TreeItem(refs, "smoke", token);
        await TreeItem(refs, "release-smoke", token);
        tags.Collapse();
        var tabs = await Control(window, "RepositoryTabs", token);
        await SelectItem(tabs, "svn-working · SVN", token);
        await WaitText(window, "RepositoryStatus", "SVN 工作副本 · 1 项变更", token);
        await SelectItem(tabs, "first workspace · Git", token);
        await WaitText(window, "RepositoryStatus", "smoke · 3 项变更", token);
        await TreeItem(await Control(window, "ReferenceList", token), "smoke", token);
        await CloseWindow(app, window, token);
        app.Dispose();
        app = null;
        app = StartDesktop(profile);
        window = await MainWindow(app, token);
        await WaitText(window, "RepositoryStatus", "smoke · 3 项变更", token);
        refs = await Control(window, "ReferenceList", token);
        branches = (ExpandCollapsePattern)(await TreeItem(refs, "分支列表", token)).GetCurrentPattern(ExpandCollapsePattern.Pattern);
        tags = (ExpandCollapsePattern)(await TreeItem(refs, "标签", token)).GetCurrentPattern(ExpandCollapsePattern.Pattern);
        Require(branches.Current.ExpandCollapseState == ExpandCollapseState.Expanded
            && tags.Current.ExpandCollapseState == ExpandCollapseState.Collapsed, "Branch and tag states should survive restart.");
        Console.WriteLine("PASS: reference groups default to collapsed and retain their state across switch and restart");
        await Until(() => window.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, "DiffLayout"),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false))), "initial repository diff loaded", token);
        await File.WriteAllTextAsync(Path.Combine(firstPath, "external-change.txt"), "external edit\n", token);
        var handle = new IntPtr(window.Current.NativeWindowHandle);
        IsolatedDesktop.NotifyActivation(handle, false);
        IsolatedDesktop.NotifyActivation(handle, true);
        await Task.Delay(TimeSpan.FromSeconds(3), token);
        await WaitText(window, "RepositoryStatus", "smoke · 3 项变更", token);
        IsolatedDesktop.NotifyActivation(handle, false);
        await Task.Delay(TimeSpan.FromSeconds(30), token);
        IsolatedDesktop.NotifyActivation(handle, true);
        await WaitText(window, "RepositoryStatus", "smoke · 4 项变更", token);
        Require(branches.Current.ExpandCollapseState == ExpandCollapseState.Expanded
            && tags.Current.ExpandCollapseState == ExpandCollapseState.Collapsed, "Refreshing should preserve expansion state.");
        Console.WriteLine("PASS: window activation refreshed external changes and preserved branch and tag state");
        await CheckNavigation(window, token);
        await CheckOperationFeedback(app, window, firstPath, root, svnPath, token);
        await CheckReportRefresh(app, window, firstPath, token);
        // The inactive desktop can keep a popup open during a UI Automation close request.
        // The shared cleanup terminates only this test process and shuts down its isolated host.
        return 0;
    }

    await PickDirectory(app, window, firstPath, token);
    var firstId = await WorkspaceId(firstPath);
    await CheckVcs(app, window, firstPath, root, svnPath, token);
    await CheckNavigation(window, token);
    await PickDirectory(app, window, secondPath, token);
    var secondId = await WorkspaceId(secondPath);
    Require(firstId != secondId, "Two real directories shared an ID.");
    var recent = await client.ListRecentWorkspacesAsync(token);
    Require(recent.Length == 2 && recent[0].Id == secondId && recent[1].Id == firstId,
        "IPC recents do not match the folders opened in the desktop.");
    Console.WriteLine($"PASS: themed folder picker switched real paths, {firstId:D} and {secondId:D}");
    await ReopenRecent(window, firstPath, token);
    Require(await WorkspaceId(firstPath) == firstId, "Recent reopened with a different ID.");
    var originalBounds = window.Current.BoundingRectangle;
    var openingDisplay = System.Windows.Forms.Screen.FromHandle(new IntPtr(window.Current.NativeWindowHandle));
    var otherDisplay = System.Windows.Forms.Screen.AllScreens.FirstOrDefault(screen => screen.DeviceName != openingDisplay.DeviceName);
    var targetDisplay = otherDisplay ?? openingDisplay;
    var workArea = targetDisplay.WorkingArea;
    var targetBounds = new System.Windows.Rect(workArea.Left + 16, workArea.Top + 16,
        Math.Min(originalBounds.Width - 64, workArea.Width - 32),
        Math.Min(originalBounds.Height - 48, workArea.Height - 32));
    var transform = (TransformPattern)window.GetCurrentPattern(TransformPattern.Pattern);
    transform.Resize(targetBounds.Width, targetBounds.Height);
    transform.Move(targetBounds.Left, targetBounds.Top);
    var rememberedBounds = (await WaitWindowBounds(window, targetBounds, token)).Current.BoundingRectangle;
    await CloseWindow(app, window, token);
    app.Dispose();
    app = null;
    var layoutPath = Path.Combine(profile.DataRoot, "desktop-window-layout.json");
    var savedLayout = JsonNode.Parse(await File.ReadAllTextAsync(layoutPath, token))!.AsObject();
    var savedMonitor = savedLayout["Monitor"]!.AsObject();
    Require(savedMonitor["DeviceName"]!.GetValue<string>() == targetDisplay.DeviceName,
        $"Window placement did not save its display ({targetDisplay.DeviceName}).");
    Require(!FindPublishedHost(hostPath), "The packaged task host is still running after the desktop exited.");

    app = StartDesktop(profile);
    window = await MainWindow(app, token);
    await WaitWindowBounds(window, rememberedBounds, token);
    Require(await WorkspaceId(firstPath) == firstId, "Desktop restart did not restore the same workspace ID.");
    await WaitText(window, "RepositoryStatus", "SVN 工作副本 · 1 项变更", token);
    var restartedHost = await client.PingAsync(token);
    Require(restartedHost.InstanceId != host.InstanceId, "Desktop restart did not start a new host.");
    Console.WriteLine("PASS: closing the desktop stopped the packaged host; restart restored the same workspace ID");

    await ReopenRecent(window, secondPath, token);
    Require(await WorkspaceId(secondPath) == secondId, "Could not select the workspace before moving it.");
    Directory.Move(secondPath, secondPath + " moved");
    await InvokeMenu(window, "WorkspaceMenu", "RefreshButton", token);
    Require(await WorkspaceId(secondPath) == secondId, "Missing history lost its ID.");
    await WaitText(window, "EmptyWorkspaceMessage", "目录缺失。请选择可用的工作区。", token);
    var workspaceMenu = await Control(window, "WorkspaceMenu", token);
    var recentMenu = await OpenMenuChild(workspaceMenu, menu => menu.Current.AutomationId == "RecentMenu", "RecentMenu", token);
    await OpenMenuChild(recentMenu, menu => menu.Current.Name == firstPath, "remaining workspace", token);
    Require(recentMenu.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem)).Count == 1,
        "The missing folder should be hidden from recent workspaces.");
    ((ExpandCollapsePattern)workspaceMenu.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Collapse();
    Directory.CreateDirectory(secondPath);
    await InvokeMenu(window, "WorkspaceMenu", "RefreshButton", token);
    await WaitText(window, "EmptyWorkspaceMessage", "目录已被替换。请选择可用的工作区。", token);
    await ReopenRecent(window, secondPath, token);
    await WaitText(window, "EmptyWorkspaceMessage", "目录已被替换。请选择可用的工作区。", token);
    Require(await WorkspaceId(secondPath) == secondId, "Replacement inherited the old identity.");
    var firstDirectory = new DirectoryInfo(firstPath);
    var originalAccess = firstDirectory.GetAccessControl(AccessControlSections.Access);
    var deniedAccess = new DirectorySecurity();
    deniedAccess.SetSecurityDescriptorBinaryForm(originalAccess.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
    using (var identity = WindowsIdentity.GetCurrent())
        deniedAccess.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ReadAndExecute, AccessControlType.Deny));
    firstDirectory.SetAccessControl(deniedAccess);
    try
    {
        var denied = await client.ReopenWorkspaceAsync(firstId, token);
        Require(denied?.Availability == WorkspaceAvailability.Inaccessible,
            $"The access-denied test directory was reported as {denied?.Availability}.");
        await ReopenRecent(window, firstPath, token);
        await WaitText(window, "EmptyWorkspaceMessage", "目录无法访问。请选择可用的工作区。", token);
        Require(await WorkspaceId(firstPath) == firstId, "Inaccessible workspace lost its ID.");
    }
    finally
    {
        originalAccess.SetSecurityDescriptorBinaryForm(originalAccess.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        firstDirectory.SetAccessControl(originalAccess);
    }
    await ReopenRecent(window, secondPath, token);
    await WaitText(window, "EmptyWorkspaceMessage", "目录已被替换。请选择可用的工作区。", token);
    Console.WriteLine("PASS: missing, replaced and access-denied directories kept their original historical workspace IDs");

    await client.ShutdownAsync(token);
    // Allow for the 15-second host poll, a tick skipped during workspace changes, and the pipe timeout.
    await WaitText(window, "HostStatusIndicator", "宿主未连接", token, timeout: TimeSpan.FromSeconds(35));
    await InvokeMenu(window, "WorkbenchMenu", "ReconnectButton", token);
    await WaitText(window, "HostStatusIndicator", "宿主已连接", token);
    await WaitText(window, "EmptyWorkspaceMessage", "目录已被替换。请选择可用的工作区。", token);
    Require(await WorkspaceId(secondPath) == secondId, "Reconnect lost the selected workspace ID.");
    Require((await client.PingAsync(token)).InstanceId != restartedHost.InstanceId, "Reconnect did not start a different host instance.");
    Console.WriteLine("PASS: desktop detected disconnect and reconnected to a new host by original workspace ID");

    var windowPattern = (WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern);
    windowPattern.SetWindowVisualState(WindowVisualState.Maximized);
    await WaitVisualState(window, WindowVisualState.Maximized, token);
    windowPattern.SetWindowVisualState(WindowVisualState.Minimized);
    await WaitVisualState(window, WindowVisualState.Minimized, token);
    await CloseWindow(app, window, token);
    app.Dispose();
    app = StartDesktop(profile);
    window = await MainWindow(app, token);
    await WaitVisualState(window, WindowVisualState.Maximized, token);
    ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern)).SetWindowVisualState(WindowVisualState.Normal);
    await WaitWindowBounds(window, rememberedBounds, token);
    Require(System.Windows.Forms.Screen.FromHandle(new IntPtr(window.Current.NativeWindowHandle)).DeviceName == targetDisplay.DeviceName,
        "The maximized window returned to a different display when restored.");
    Console.WriteLine("PASS: window reopened on its previous display at its previous size and position and restored maximize");
    await CloseWindow(app, window, token);
    app.Dispose();

    // Simulate a rearrangement by making the saved absolute position point to the other screen.
    savedLayout["Left"] = otherDisplay is null ? 1000000 : originalBounds.Left;
    savedLayout["Top"] = otherDisplay is null ? 1000000 : originalBounds.Top;
    var hasDevicePath = !string.IsNullOrWhiteSpace(savedMonitor["DevicePath"]?.GetValue<string>());
    if (hasDevicePath && otherDisplay is not null)
        savedMonitor["DeviceName"] = openingDisplay.DeviceName;
    await File.WriteAllTextAsync(layoutPath, savedLayout.ToJsonString(), token);
    app = StartDesktop(profile);
    window = await MainWindow(app, token);
    await WaitWindowBounds(window, rememberedBounds, token);
    await CloseWindow(app, window, token);
    app.Dispose();
    Console.WriteLine($"PASS: saved display and relative position override stale absolute coordinates (device path: {hasDevicePath})");

    savedMonitor["DeviceName"] = targetDisplay.DeviceName;
    savedMonitor["DevicePath"] = "disconnected-monitor-fixture";
    if (otherDisplay is not null)
    {
        savedLayout["Left"] = rememberedBounds.Left;
        savedLayout["Top"] = rememberedBounds.Top;
    }
    await File.WriteAllTextAsync(layoutPath, savedLayout.ToJsonString(), token);
    app = StartDesktop(profile);
    window = await MainWindow(app, token);
    Require(System.Windows.Forms.Screen.FromHandle(new IntPtr(window.Current.NativeWindowHandle)).Primary,
        "An unavailable saved display should fall back to the primary display.");
    await CloseWindow(app, window, token);
    app.Dispose();
    Console.WriteLine("PASS: unavailable saved display fell back to the primary display");

    await File.WriteAllTextAsync(layoutPath,
        """{"Left":1000000,"Top":1000000,"Width":1050,"Height":690,"Maximized":false}""", token);
    app = StartDesktop(profile);
    window = await MainWindow(app, token);
    var recoveredBounds = window.Current.BoundingRectangle;
    var desktopBounds = AutomationElement.RootElement.Current.BoundingRectangle;
    Require(!desktopBounds.IsEmpty && desktopBounds.Contains(new System.Windows.Point(
        recoveredBounds.Left + recoveredBounds.Width / 2, recoveredBounds.Top + 24)), "Window title bar was not brought back onscreen.");
    await CloseWindow(app, window, token);
    app.Dispose();

    await File.WriteAllTextAsync(layoutPath, "{", token);
    app = StartDesktop(profile);
    window = await MainWindow(app, token);
    await WaitVisualState(window, WindowVisualState.Normal, token);
    await WaitText(window, "HostStatusIndicator", "宿主已连接", token);
    var fallbackBounds = window.Current.BoundingRectangle;
    Require(!fallbackBounds.IsEmpty
        && desktopBounds.Contains(new System.Windows.Point(fallbackBounds.Left + fallbackBounds.Width / 2, fallbackBounds.Top + 24)),
        $"A malformed layout should open a visible window. Window: {fallbackBounds}, desktop: {desktopBounds}.");
    await CloseWindow(app, window, token);
    using (var repaired = JsonDocument.Parse(await File.ReadAllTextAsync(layoutPath, token)))
        Require(repaired.RootElement.GetProperty("Width").GetDouble() > 0
            && repaired.RootElement.GetProperty("Height").GetDouble() > 0
            && !repaired.RootElement.GetProperty("Maximized").GetBoolean(),
            "Closing the fallback window should replace the malformed layout with valid normal bounds.");
    Console.WriteLine("PASS: off-screen layout returned to a visible display and malformed layout recovered on close");
    Require(!FindPublishedHost(hostPath), "The packaged task host survived the final desktop exit.");
    productionStopped = true;
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error);
    return 1;
}
finally
{
    if (app is { HasExited: false })
        app.Kill();
    app?.Dispose();
    try
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        if (!productionStopped)
            await client.ShutdownAsync(cleanup.Token);
    }
    catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException)
    {
        Console.Error.WriteLine($"Smoke host cleanup: {error.Message}");
    }
}

Process StartDesktop(HostProfile target) => StartForProfile(desktop, target);

[DllImport("kernel32.dll")]
static extern uint GetACP();

static Process StartForProfile(string executable, HostProfile target)
{
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
    start.ArgumentList.Add("--data-root");
    start.ArgumentList.Add(target.DataRoot);
    return Process.Start(start) ?? throw new InvalidOperationException($"Could not start {executable}.");
}

static async Task CheckNavigation(AutomationElement window, CancellationToken token)
{
    var navigation = await Control(window, "Navigation", token);
    var tabs = navigation.FindAll(TreeScope.Children,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
    Require(tabs.Count == 3 && tabs[0].Current.Name == "版本变更" && tabs[1].Current.Name == "代码报告"
        && tabs[2].Current.Name == "AI 代码审查",
        "Top navigation must show Version Changes, Code Report and AI Code Review.");
    Require(((SelectionItemPattern)tabs[0].GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected,
        "Expected Version Changes to be active.");
    Console.WriteLine("PASS: top navigation opened directly to Version Changes and lists Code Report and AI Code Review");
}

static bool FindPublishedHost(string executable)
{
    var candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(executable));
    try
    {
        return candidates.Any(process => !process.HasExited
            && string.Equals(process.MainModule?.FileName, executable, StringComparison.OrdinalIgnoreCase));
    }
    finally
    {
        foreach (var process in candidates)
            process.Dispose();
    }
}

async Task<Guid> WorkspaceId(string path)
{
    var selection = Path.Combine(profile.DataRoot, "desktop-workspace-id.txt");
    var elapsed = Stopwatch.StartNew();
    while (elapsed.Elapsed < TimeSpan.FromSeconds(15))
    {
        if (File.Exists(selection) && Guid.TryParse(await File.ReadAllTextAsync(selection, token), out var id))
        {
            var recent = await client.ListRecentWorkspacesAsync(token);
            if (recent.Any(record => record.Id == id && record.Path == path))
                return id;
        }
        await Task.Delay(100, token);
    }
    throw new TimeoutException($"The desktop did not save the workspace selection for {path}.");
}
