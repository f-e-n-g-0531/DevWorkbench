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

var isolated = args.Length == 5 && args[0] == "--desktop-worker";
if (isolated)
{
    var log = new StreamWriter(args[2]) { AutoFlush = true };
    Console.SetOut(log);
    Console.SetError(log);
    IsolatedDesktop.Verify(args[1]);
    args = args[3..];
}
else if (args.Length == 3 && args[0] == "--isolated")
{
    return IsolatedDesktop.Run(args[1], args[2]);
}
else if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: DevWorkbench.DesktopSmoke [--isolated] <joint publish directory> <test output parent>");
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

    if (isolated)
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
    Require(tabs.Count == 2 && tabs[0].Current.Name == "版本变更" && tabs[1].Current.Name == "代码报告",
        "Top navigation must show only Version Changes and Code Report.");
    await WaitText(window, "RepositoryStatus", "SVN 工作副本 · 1 项变更", token);
    Console.WriteLine("PASS: top navigation opened directly to Version Changes and lists Code Report");
}

static async Task CheckOperationFeedback(Process app, AutomationElement window, string workspace, string root,
    string svnPath, CancellationToken token)
{
    var fetch = await Control(window, "GitFetch", token);
    ((InvokePattern)fetch.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    await Feedback("获取 · 失败", "当前仓库没有配置远端。");
    await Invoke(window, "FeedbackLog", token);
    var log = await FindDialog(app, window, "版本控制日志", token);
    await WaitValue(log, "OperationLogDetail", "当前仓库没有配置远端。", token);
    ((WindowPattern)log.GetCurrentPattern(WindowPattern.Pattern)).Close();
    await Invoke(window, "DismissFeedback", token);

    await SelectItem(await Control(window, "ChangedFiles", token), "external-change.txt", token);
    await Invoke(window, "StageButton", token);
    await Feedback("暂存文件 · 成功", "已暂存所选文件。");
    await WaitText(window, "StagedHeading", "已暂存 (2)", token);

    var file = Path.Combine(workspace, "svn-working", "feedback.txt");
    await File.WriteAllTextAsync(file, "test", token);
    await SelectItem(await Control(window, "RepositoryTabs", token), "svn-working · SVN", token);
    await WaitText(window, "RepositoryStatus", "SVN 工作副本 · 2 项变更", token);
    await SelectItem(await Control(window, "ChangedFiles", token), "feedback.txt", token);
    File.Delete(file);
    await Invoke(window, "StageButton", token);
    await Feedback("加入版本控制 · 失败", "SVN");
    await WaitText(window, "RepositoryStatus", "SVN 工作副本 · 1 项变更", token);
    await Feedback("加入版本控制 · 失败", "SVN");
    await Invoke(window, "DismissFeedback", token);
    Console.WriteLine("PASS: Git preflight error, log details, stage success and SVN failure survive refresh");

    await UpdateSvn();
    await Feedback("更新工作副本 · 成功", "r2");
    var other = Path.Combine(root, "svn-second");
    await RunTool("svn", root, token, "checkout", new Uri(Path.Combine(root, "svn-server")).AbsoluteUri, other);
    await File.WriteAllTextAsync(Path.Combine(other, svnPath), "changed on server\n", token);
    await RunTool("svn", other, token, "commit", "-m", "conflicting update");
    await UpdateSvn();
    await Feedback("更新工作副本 · 需处理", "@svn.txt");
    await Invoke(window, "DismissFeedback", token);
    Console.WriteLine("PASS: SVN update reports actual revision and warns about postponed conflicts");

    async Task UpdateSvn()
    {
        var update = await Until(() => window.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, "SvnUpdate"),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true))), "enabled SVN update", token);
        ((InvokePattern)update.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        await Invoke(await FindDialog(app, window, "SVN 更新", token), "ConfirmSvnUpdate", token);
    }

    Task<AutomationElement> Feedback(string status, string detail) => Until(() =>
    {
        var item = window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.AutomationIdProperty, "VcsFeedbackText"));
        return item is not null && !item.Current.IsOffscreen && item.Current.Name.Contains(status)
            && item.Current.Name.Contains(detail) ? item : null;
    }, $"visible operation feedback {status} {detail}", token);
}

static async Task CheckReportRefresh(Process app, AutomationElement window, string workspace, CancellationToken token)
{
    var config = Directory.CreateDirectory(Path.Combine(workspace, ".devworkbench")).FullName;
    var baseline = (await RunTool("git", workspace, token, "rev-parse", "HEAD~2")).Trim();
    var target = (await RunTool("git", workspace, token, "rev-parse", "HEAD~1")).Trim();
    var svn = new { Id = "1", Label = "r1 · ^/", Scope = "", Caption = "SVN initial", SvnTarget = "^/@1" };
    var selections = new Dictionary<string, object>
    {
        ["Git:."] = new
        {
            Included = true,
            Baseline = new { Id = baseline, Label = "initial", Scope = "smoke", Caption = "Git initial" },
            Target = new { Id = target, Label = "update", Scope = "smoke", Caption = "Git update" }
        },
        ["Svn:svn-working"] = new { Included = true, Baseline = svn, Target = svn }
    };
    await File.WriteAllTextAsync(Path.Combine(config, "code-report-projects.json"), JsonSerializer.Serialize(selections), token);
    var tab = await Control(window, "CodeReportTab", token);
    ((SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    await Invoke(window, "GenerateButton", token);
    await WaitValue(window, "Raw", "+git-committed", token);

    // Change the object read by Git without changing the selected IDs or the workspace cache key.
    await RunTool("git", workspace, token, "replace", target, "topic");
    await Invoke(window, "GenerateButton", token);
    await WaitValue(window, "Raw", "+topic-only", token);
    await RunTool("git", workspace, token, "replace", "-d", target);
    var filter = (TogglePattern)(await Control(window, "ExcludeAssets", token)).GetCurrentPattern(TogglePattern.Pattern);
    filter.Toggle();
    filter.Toggle();
    await Invoke(window, "GenerateButton", token);
    await WaitValue(window, "Raw", "+git-committed", token);
    Console.WriteLine("PASS: explicit report collection bypasses both in-memory and saved evidence");

    var targets = (await Control(window, "Projects", token)).FindAll(TreeScope.Descendants, new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new PropertyCondition(AutomationElement.NameProperty, "B · 目标")));
    ((InvokePattern)targets[1].GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    var picker = await FindDialog(app, window, "B · 目标 · svn-working", token);
    await SelectItem(await Control(picker, "VersionList", token), "r2  SVN update", token);
    await Invoke(picker, "ChooseButton", token);
    await Invoke(window, "GenerateButton", token);
    await WaitValue(window, "Raw", "+svn-committed", token);
    Console.WriteLine("PASS: saved SVN peg does not hide newer revisions in the report version picker");
}

static async Task CreateVcsFixture(string workspace, string root, string svnPath, CancellationToken token)
{
    await RunTool("git", workspace, token, "init", "--initial-branch=smoke");
    await RunTool("git", workspace, token, "config", "user.name", "Desktop Smoke");
    await RunTool("git", workspace, token, "config", "user.email", "smoke@example.invalid");
    var gitFile = Path.Combine(workspace, "改动 @git.txt");
    await File.WriteAllTextAsync(gitFile, "git-baseline\n", token);
    await RunTool("git", workspace, token, "add", "--", Path.GetFileName(gitFile));
    await RunTool("git", workspace, token, "-c", "user.name=Desktop Smoke", "-c", "user.email=smoke@example.invalid",
        "commit", "-m", "Git initial");
    await File.WriteAllTextAsync(gitFile, "git-committed\n", token);
    await RunTool("git", workspace, token, "add", "--", Path.GetFileName(gitFile));
    await RunTool("git", workspace, token, "-c", "user.name=Desktop Smoke", "-c", "user.email=smoke@example.invalid",
        "commit", "-m", "Git update");
    await RunTool("git", workspace, token, "switch", "-c", "topic", "HEAD~1");
    await File.WriteAllTextAsync(Path.Combine(workspace, "topic.txt"), "topic-only\n", token);
    await RunTool("git", workspace, token, "add", "--", "topic.txt");
    await RunTool("git", workspace, token, "-c", "user.name=Desktop Smoke", "-c", "user.email=smoke@example.invalid",
        "commit", "-m", "Topic change");
    await RunTool("git", workspace, token, "update-ref", "refs/remotes/origin/topic", "HEAD");
    await RunTool("git", workspace, token, "update-ref", "refs/remotes/origin/release/2026/nested", "HEAD");
    await RunTool("git", workspace, token, "-c", "user.name=Desktop Smoke", "-c", "user.email=smoke@example.invalid",
        "tag", "-a", "release-smoke", "-m", "Test tag");
    await RunTool("git", workspace, token, "switch", "smoke");
    await RunTool("git", workspace, token, "-c", "user.name=Desktop Smoke", "-c", "user.email=smoke@example.invalid",
        "merge", "--no-ff", "-m", "Merge topic", "-m", "Full merge message.", "topic");
    await File.WriteAllTextAsync(gitFile, "git-staged\n", token);
    await RunTool("git", workspace, token, "add", "--", Path.GetFileName(gitFile));
    await File.WriteAllTextAsync(gitFile, "git-uncommitted\n", token);
    await File.WriteAllTextAsync(Path.Combine(workspace, ".git", "info", "exclude"), "/svn-working/\n/deep/\n", token);
    await File.WriteAllTextAsync(Path.Combine(workspace, "untracked.txt"), "new-content\n", token);

    var server = Path.Combine(root, "svn-server");
    await RunTool("svnadmin", root, token, "create", server);
    var working = Path.Combine(workspace, "svn-working");
    await RunTool("svn", root, token, "checkout", new Uri(server).AbsoluteUri, working);
    var svnFile = Path.Combine(working, svnPath);
    Directory.CreateDirectory(Path.GetDirectoryName(svnFile)!);
    var svnEncoding = Encoding.GetEncoding(936);
    await File.WriteAllTextAsync(svnFile, "svn-baseline\n旧版雾效参数\n", svnEncoding, token);
    await RunTool("svn", working, token, "add", "--parents", $"{svnPath}@");
    await RunTool("svn", working, token, "propset", "svn:mime-type", "text/plain", $"{svnPath}@");
    await RunTool("svn", working, token, "commit", "-m", "SVN initial");
    await File.WriteAllTextAsync(svnFile, "svn-committed\n新版雾效参数\n", svnEncoding, token);
    await RunTool("svn", working, token, "commit", "-m", "SVN update");
    await File.WriteAllTextAsync(svnFile, "svn-uncommitted\n工作区雾效参数\n", svnEncoding, token);
    Directory.CreateDirectory(Path.Combine(workspace, "deep", "too deep", ".git"));
}

static async Task<string> RunTool(string executable, string directory, CancellationToken token, params string[] arguments)
{
    var start = new ProcessStartInfo(executable)
    {
        WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
        RedirectStandardError = true, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8
    };
    foreach (var argument in arguments)
        start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {executable}.");
    var error = process.StandardError.ReadToEndAsync(token);
    var output = process.StandardOutput.ReadToEndAsync(token);
    await process.WaitForExitAsync(token);
    Require(process.ExitCode == 0, $"{executable} {string.Join(" ", arguments)} failed: {await error}");
    return await output;
}

static async Task CheckVcs(Process app, AutomationElement window, string workspace, string root, string svnPath,
    CancellationToken token)
{
    await WaitText(window, "RepositoryStatus", "smoke · 3 项变更", token);
    await WaitText(window, "DiffTitle", "改动 @git.txt", token);
    await Control(window, "SideBySide", token);
    await SelectDiffLayout(window, "原始补丁", token);
    await WaitValue(window, "RawDiff", "-git-staged", token);
    await WaitValue(window, "RawDiff", "+git-uncommitted", token);
    var files = await Control(window, "ChangedFiles", token);
    await SelectItem(files, "untracked.txt", token);
    await WaitValue(window, "RawDiff", "+new-content", token);

    await SelectRadio(window, "HistoryView", token);
    await WaitText(window, "RepositoryStatus", "4 条近期记录 · 全部提交", token);
    await WaitValue(window, "RawDiff", "+topic-only", token);
    var parent = await Control(window, "ComparisonParent", token);
    var parentMenu = (ExpandCollapsePattern)parent.GetCurrentPattern(ExpandCollapsePattern.Pattern);
    parentMenu.Expand();
    var secondParent = await Until(() => parent.FindAll(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
        .Cast<AutomationElement>().FirstOrDefault(item => item.Current.Name.StartsWith("父提交 2 · ", StringComparison.Ordinal)),
        "second merge parent", token);
    ((SelectionItemPattern)secondParent.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    parentMenu.Collapse();
    await WaitValue(window, "RawDiff", "-git-baseline", token);
    await WaitValue(window, "RawDiff", "+git-committed", token);
    await SelectRadio(window, "CommitDetails", token);
    await WaitValue(window, "CommitInfo", "Full merge message.", token);
    await SelectRadio(window, "FileTreeDetails", token);
    var tree = await Control(window, "GitTree", token);
    var treeFile = await Until(() => tree.FindFirst(TreeScope.Descendants, new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem),
        new PropertyCondition(AutomationElement.NameProperty, "topic.txt"))), "topic.txt in the commit tree", token);
    ((SelectionItemPattern)treeFile.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    await WaitValue(window, "GitTreeText", "topic-only", token);
    await SelectRadio(window, "ChangeDetails", token);
    SetCommitMessage(await Control(window, "HistorySearchBox", token), "Full merge message.");
    await Invoke(window, "SearchHistoryButton", token);
    await WaitText(window, "RepositoryStatus", "1 条匹配 · 全部提交", token);
    await WaitValue(window, "RawDiff", "+topic-only", token);
    await Invoke(window, "ClearSearchButton", token);
    await WaitText(window, "RepositoryStatus", "4 条近期记录 · 全部提交", token);
    await CompareRevisions("HEAD~2", "HEAD");
    SetCommitMessage(await Control(window, "FileFilter", token), "改动");
    await WaitText(window, "DiffTitle", "改动 @git.txt", token);
    await WaitValue(window, "RawDiff", "-git-baseline", token);
    await WaitValue(window, "RawDiff", "+git-committed", token);
    SetCommitMessage(await Control(window, "FileFilter", token), "");
    await Invoke(window, "ReturnToCommitButton", token);
    var commitList = await Until(() => window.FindFirst(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.NameProperty, "提交历史")), "commit history grid", token);
    var grid = (GridPattern)commitList.GetCurrentPattern(GridPattern.Pattern);
    var newest = TreeWalker.ControlViewWalker.GetParent(grid.GetItem(0, 1));
    var oldest = TreeWalker.ControlViewWalker.GetParent(grid.GetItem(3, 1));
    ((SelectionItemPattern)newest.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    ((SelectionItemPattern)oldest.GetCurrentPattern(SelectionItemPattern.Pattern)).AddToSelection();
    SetCommitMessage(await Control(window, "FileFilter", token), "改动");
    await WaitText(window, "DiffTitle", "改动 @git.txt", token);
    await WaitValue(window, "RawDiff", "new file mode", token);
    await WaitValue(window, "RawDiff", "+git-committed", token);
    SetCommitMessage(await Control(window, "FileFilter", token), "");
    await Invoke(window, "CompareHistoryButton", token);
    var prefilled = await FindDialog(app, window, "比较版本", token);
    await WaitValue(prefilled, "RevisionFrom", (await RunTool("git", workspace, token, "rev-parse", "HEAD~2")).Trim(), token);
    await WaitValue(prefilled, "RevisionTo", (await RunTool("git", workspace, token, "rev-parse", "HEAD")).Trim(), token);
    await Invoke(prefilled, "CompareRevisions", token);
    await WaitValue(window, "RawDiff", "+topic-only", token);
    await Invoke(window, "ReturnToCommitButton", token);
    var refs = await Control(window, "ReferenceList", token);
    var remotes = await TreeItem(refs, "远端仓库", token);
    var remoteExpansion = (ExpandCollapsePattern)remotes.GetCurrentPattern(ExpandCollapsePattern.Pattern);
    Require(remoteExpansion.Current.ExpandCollapseState == ExpandCollapseState.Collapsed, "Remote branches should start collapsed.");
    var referenceFilter = await Control(window, "ReferenceFilter", token);
    SetCommitMessage(referenceFilter, "2026/nested");
    await TreeItem(refs, "origin/release/2026/nested", token);
    SetCommitMessage(referenceFilter, "");
    remoteExpansion = await Until(() =>
    {
        var group = refs.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, "远端仓库"));
        return group?.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var pattern) == true
            && pattern is ExpandCollapsePattern expansion && expansion.Current.ExpandCollapseState == ExpandCollapseState.Collapsed
            ? expansion : null;
    }, "remote branches to restore their collapsed state after clearing the filter", token);
    remoteExpansion.Expand();
    foreach (var group in new[] { "origin", "release", "2026" })
    {
        var folder = await TreeItem(refs, group, token);
        ((ExpandCollapsePattern)folder.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
    }
    var nested = await TreeItem(refs, "origin/release/2026/nested", token);
    ((SelectionItemPattern)nested.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    await WaitText(window, "RepositoryStatus", "4 条近期记录 · 全部提交", token);
    await SelectRadio(window, "CommitDetails", token);
    var remoteTip = (await RunTool("git", workspace, token, "rev-parse", "refs/remotes/origin/release/2026/nested")).Trim();
    await WaitValue(window, "CommitIdentity", remoteTip, token);
    await SelectRadio(window, "ChangeDetails", token);
    var tagsGroup = await TreeItem(refs, "标签", token);
    ((ExpandCollapsePattern)tagsGroup.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
    var tag = await TreeItem(refs, "release-smoke", token);
    ((SelectionItemPattern)tag.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    await WaitText(window, "RepositoryStatus", "2 条近期记录 · release-smoke", token);
    await WaitValue(window, "RawDiff", "+topic-only", token);

    await SelectRadio(window, "WorkingView", token);
    await WaitText(window, "StagedHeading", "已暂存 (1)", token);
    await SelectItem(await Control(window, "ChangedFiles", token), "untracked.txt", token);
    await Invoke(window, "StageButton", token);
    await WaitText(window, "StagedHeading", "已暂存 (2)", token);
    await SelectItem(await Control(window, "StagedFiles", token), "untracked.txt", token);
    await Invoke(window, "UnstageButton", token);
    await WaitText(window, "StagedHeading", "已暂存 (1)", token);
    const string gitMessage = "测试 Git 提交\n\n保留工作区内容。";
    SetCommitMessage(await Control(window, "CommitMessage", token), "测试 Git 提交");
    SetCommitMessage(await Control(window, "CommitDescription", token), "保留工作区内容。");
    var repositoryTabs = await Control(window, "RepositoryTabs", token);
    await SelectItem(repositoryTabs, "svn-working · SVN", token);
    await WaitText(window, "RepositoryStatus", "SVN 工作副本 · 1 项变更", token);
    await SelectItem(repositoryTabs, "first workspace · Git", token);
    await WaitText(window, "RepositoryStatus", "smoke · 3 项变更", token);
    await WaitValue(window, "CommitMessage", "测试 Git 提交", token);
    await WaitValue(window, "CommitDescription", "保留工作区内容。", token);

    var gitPath = "改动 @git.txt";
    await RunTool("git", workspace, token, "add", "--", gitPath);
    await Invoke(window, "CommitButton", token);
    await WaitOperation(app, window, "分支或暂存区已变化，请检查刷新后的变更再提交。", token);
    await WaitValue(window, "CommitMessage", "测试 Git 提交", token);
    await WaitValue(window, "CommitDescription", "保留工作区内容。", token);
    await WaitText(window, "StagedHeading", "已暂存 (1)", token);
    Require((await RunTool("git", workspace, token, "log", "-1", "--format=%s")).Trim() == "Merge topic",
        "A stale index created a commit.");
    await File.WriteAllTextAsync(Path.Combine(workspace, gitPath), "git-staged\n", token);
    await RunTool("git", workspace, token, "add", "--", gitPath);
    await File.WriteAllTextAsync(Path.Combine(workspace, gitPath), "git-uncommitted\n", token);
    await InvokeMenu(window, "WorkspaceMenu", "RefreshButton", token);
    await WaitText(window, "RepositoryStatus", "smoke · 3 项变更", token);
    await Invoke(window, "CommitButton", token);
    await WaitText(window, "StagedHeading", "已暂存 (0)", token);
    Require((await RunTool("git", workspace, token, "log", "-1", "--format=%B")).ReplaceLineEndings("\n").TrimEnd() == gitMessage,
        "Git did not preserve the commit message.");
    Require((await RunTool("git", workspace, token, "show", $"HEAD:{gitPath}")).Trim() == "git-staged"
        && (await File.ReadAllTextAsync(Path.Combine(workspace, gitPath), token)).Trim() == "git-uncommitted"
        && (await RunTool("git", workspace, token, "ls-files", "--", "untracked.txt")).Length == 0,
        "Git committed outside the staged content.");
    await CheckGitActions(app, window, workspace, root, token);

    await SelectRadio(window, "HistoryView", token);
    repositoryTabs = await Control(window, "RepositoryTabs", token);
    var choices = repositoryTabs.FindAll(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
    Require(choices.Count == 2, $"Repository discovery returned {choices.Count} choices.");
    await SelectItem(repositoryTabs, "svn-working · SVN", token);
    await WaitText(window, "RepositoryStatus", "2 条近期记录 · SVN", token);
    await WaitValue(window, "RawDiff", "-svn-baseline", token);
    await WaitValue(window, "RawDiff", "+svn-committed", token);
    await WaitValue(window, "RawDiff", "+新版雾效参数", token);
    await SelectRadio(window, "WorkingView", token);
    await WaitText(window, "RepositoryStatus", "SVN 工作副本 · 1 项变更", token);
    await WaitValue(window, "RawDiff", "+svn-uncommitted", token);
    await WaitValue(window, "RawDiff", "+工作区雾效参数", token);
    await InvokeMenu(window, "WorkspaceMenu", "RefreshButton", token);
    await WaitValue(window, "RawDiff", "+svn-uncommitted", token);
    var working = Path.Combine(workspace, "svn-working");
    await File.WriteAllTextAsync(Path.Combine(working, "svn-notes.txt"), "retain this file\n", token);
    await InvokeMenu(window, "WorkspaceMenu", "RefreshButton", token);
    await WaitText(window, "RepositoryStatus", "SVN 工作副本 · 2 项变更", token);
    await SelectItem(await Control(window, "ChangedFiles", token), "svn-notes.txt", token);
    await Invoke(window, "StageButton", token);
    await WaitOperation(app, window, "已将所选项加入版本控制。", token);
    await SelectItem(await Control(window, "ChangedFiles", token), Path.GetFileName(svnPath), token);
    const string svnMessage = "测试 SVN 提交\n\n只提交选中的文件。";
    SetCommitMessage(await Control(window, "CommitMessage", token), "测试 SVN 提交");
    SetCommitMessage(await Control(window, "CommitDescription", token), "只提交选中的文件。");
    await Invoke(window, "CommitButton", token);
    await WaitText(window, "RepositoryStatus", "SVN 工作副本 · 1 项变更", token);
    var server = Path.Combine(root, "svn-server");
    var changed = await RunTool("svnlook", root, token, "changed", "-r", "3", server);
    Require(changed.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length == 1
        && changed.Contains("@svn.txt", StringComparison.Ordinal), "SVN committed outside the selected paths.");
    var svnLog = System.Xml.Linq.XDocument.Parse(await RunTool("svn", working, token, "log", "--xml", "-r", "3"));
    Require(svnLog.Root?.Element("logentry")?.Element("msg")?.Value == svnMessage,
        "SVN did not preserve the commit message.");
    await SelectRadio(window, "HistoryView", token);
    await WaitText(window, "RepositoryStatus", "3 条近期记录 · SVN", token);
    await SelectRadio(window, "CommitDetails", token);
    await WaitValue(window, "CommitInfo", "只提交选中的文件。", token);
    await CompareRevisions("r1", "r3");
    await WaitValue(window, "RawDiff", "-svn-baseline", token);
    await WaitValue(window, "RawDiff", "+svn-uncommitted", token);
    await WaitValue(window, "RawDiff", "+工作区雾效参数", token);
    await CompareRevisions("3", "1");
    await WaitValue(window, "RawDiff", "-svn-uncommitted", token);
    await WaitValue(window, "RawDiff", "+svn-baseline", token);
    await Invoke(window, "ReturnToCommitButton", token);
    await SelectRadio(window, "WorkingView", token);
    Console.WriteLine("PASS: Git/SVN history, fixed Git/SVN comparison, history search, file filtering and staged/selected-file commits");

    async Task CompareRevisions(string from, string to)
    {
        await Invoke(window, "CompareHistoryButton", token);
        var dialog = await FindDialog(app, window, "比较版本", token);
        SetCommitMessage(await Control(dialog, "RevisionFrom", token), from);
        SetCommitMessage(await Control(dialog, "RevisionTo", token), to);
        await Invoke(dialog, "CompareRevisions", token);
        await WaitOperation(app, window, "版本比较 · ", token, prefix: true);
    }
}

static async Task CheckGitActions(Process app, AutomationElement window, string workspace, string root, CancellationToken token)
{
    await ToggleCheckbox(window, "AmendCommit", token);
    await WaitValue(window, "CommitMessage", "测试 Git 提交", token);
    await WaitValue(window, "CommitDescription", "保留工作区内容。", token);
    SetCommitMessage(await Control(window, "CommitMessage", token), "修订 Git 提交");
    var oldHead = await RunTool("git", workspace, token, "rev-parse", "HEAD");
    var oldParent = await RunTool("git", workspace, token, "rev-parse", "HEAD^");
    await Invoke(window, "CommitButton", token);
    await Until(() => ((ValuePattern)(window.FindFirst(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.AutomationIdProperty, "CommitMessage"))!)
        .GetCurrentPattern(ValuePattern.Pattern)).Current.Value.Length == 0 ? window : null, "amend complete", token);
    Require(await RunTool("git", workspace, token, "rev-parse", "HEAD") != oldHead
        && await RunTool("git", workspace, token, "rev-parse", "HEAD^") == oldParent,
        "Amend must replace the last commit with the same parent.");
    Require((await RunTool("git", workspace, token, "log", "-1", "--format=%B")).ReplaceLineEndings("\n").TrimEnd()
        == "修订 Git 提交\n\n保留工作区内容。", "Amend must preserve the draft description.");
    await GitDialog("GitStashMenu", "GitSaveStash", "保存贮藏", "UI test stash");
    await WaitText(window, "RepositoryStatus", "smoke · 工作目录干净", token);
    await GitDialog("GitBranchMenu", "GitNewBranch", "新建分支", "ui-branch");
    await WaitText(window, "RepositoryStatus", "ui-branch · 工作目录干净", token);
    await GitDialog("GitBranchMenu", "GitSwitchBranch", "切换分支", choice: "smoke");
    await WaitText(window, "RepositoryStatus", "smoke · 工作目录干净", token);
    Require((await RunTool("git", workspace, token, "branch", "--show-current")).TrimEnd() == "smoke",
        "Switching an existing branch from the changes view must update the working tree.");
    var workingView = await Control(window, "WorkingView", token);
    Require(((SelectionItemPattern)workingView.GetCurrentPattern(SelectionItemPattern.Pattern)).Current.IsSelected,
        "Switching a branch from the changes view must keep that view selected.");
    await GitDialog("GitBranchMenu", "GitSwitchBranch", "切换分支", choice: "ui-branch");
    await WaitText(window, "RepositoryStatus", "ui-branch · 工作目录干净", token);
    var remote = Path.Combine(root, "git-remote.git");
    await RunTool("git", root, token, "init", "--bare", remote);
    await GitDialog("GitRemoteMenu", "GitAddRemote", "添加远端", "origin", extra: remote);
    await WaitOperation(app, window, "添加远端已完成。", token);
    await GitDialog(null, "GitPush", "推送");
    await WaitOperation(app, window, "推送已完成。", token);
    Require(await RunTool("git", workspace, token, "rev-parse", "HEAD") ==
        await RunTool("git", remote, token, "rev-parse", "refs/heads/ui-branch"), "Push must update the chosen bare remote.");
    var clone = Path.Combine(root, "git-clone");
    await RunTool("git", root, token, "clone", "--branch", "ui-branch", remote, clone);
    await RunTool("git", clone, token, "-c", "user.name=Smoke", "-c", "user.email=smoke@example.invalid",
        "commit", "--allow-empty", "-m", "Remote advance");
    await RunTool("git", clone, token, "push", "origin", "ui-branch");
    await GitDialog(null, "GitFetch", "获取");
    await WaitOperation(app, window, "获取已完成。", token);
    await GitDialog(null, "GitPull", "拉取");
    await WaitOperation(app, window, "拉取已完成。", token);
    Require(await RunTool("git", workspace, token, "rev-parse", "HEAD") ==
        await RunTool("git", clone, token, "rev-parse", "HEAD"), "Pull must fast-forward to the remote commit.");
    await GitDialog("GitStashMenu", "GitApplyStash", "应用贮藏", option: true);
    await WaitOperation(app, window, "应用贮藏已完成。", token);
    await WaitText(window, "RepositoryStatus", "ui-branch → origin/ui-branch · 2 项变更", token);
    await SelectItem(await Control(window, "ChangedFiles", token), "改动 @git.txt", token);
    await WaitValue(window, "RawDiff", "+git-uncommitted", token);
    Require(File.Exists(Path.Combine(workspace, "untracked.txt")), "Stash apply lost the stored untracked file.");
    Console.WriteLine("PASS: amend, stash save/apply, branch creation and switching, remote add and fetch/push/pull against a bare Git repository");

    const string patchPath = "partial.txt";
    var patchFile = Path.Combine(workspace, patchPath);
    string[] baseline = Enumerable.Range(1, 26).Select(index => $"row {index:00}").ToArray();
    await File.WriteAllLinesAsync(patchFile, baseline, token);
    await RunTool("git", workspace, token, "add", "--", patchPath);
    await RunTool("git", workspace, token, "commit", "-m", "Partial staging baseline");
    baseline[1] = "first edit";
    baseline[2] = "second edit";
    baseline[22] = "third edit across hunks";
    await File.WriteAllLinesAsync(patchFile, baseline, token);
    await InvokeMenu(window, "WorkspaceMenu", "RefreshButton", token);
    await WaitText(window, "RepositoryStatus", "ui-branch → origin/ui-branch [+1 -0] · 3 项变更", token);
    await SelectItem(await Control(window, "ChangedFiles", token), patchPath, token);
    await WaitValue(window, "RawDiff", "+third edit across hunks", token);
    await SelectDiffLayout(window, "单栏差异", token);
    await WaitText(window, "HunkPosition", "1 / 2", token);
    await Invoke(window, "NextHunk", token);
    await WaitText(window, "HunkPosition", "2 / 2", token);
    await Invoke(window, "PreviousHunk", token);
    await WaitText(window, "HunkPosition", "1 / 2", token);
    await SelectDiffRow(window, "+ first edit", token, 2);
    await SelectDiffLayout(window, "左右对照", token);
    await SelectDiffRow(window, "first edit", token);
    await SelectDiffRow(window, "third edit across hunks", token, addToSelection: true);
    await Invoke(window, "ApplyLinesButton", token);
    await WaitOperation(app, window, "已暂存所选行。", token);
    await WaitText(window, "StagedHeading", "已暂存 (1)", token);
    var patch = await RunTool("git", workspace, token, "diff", "--cached", "--", patchPath);
    Require(patch.Contains("+first edit") && !patch.Contains("+second edit") && patch.Contains("+third edit"),
        "Staging selected lines across hunks must keep skipped changes out of the index.");
    await SelectItem(await Control(window, "StagedFiles", token), patchPath, token);
    await SelectDiffRow(window, "first edit", token);
    await SelectDiffRow(window, "third edit across hunks", token, addToSelection: true);
    await Invoke(window, "ApplyLinesButton", token);
    await WaitOperation(app, window, "已取消暂存所选行。", token);
    await WaitText(window, "RepositoryStatus", "ui-branch → origin/ui-branch [+1 -0] · 3 项变更", token);
    Require((await RunTool("git", workspace, token, "diff", "--cached", "--", patchPath)).Length == 0,
        "Unstaging the selected line must clear its index diff.");
    await SelectItem(await Control(window, "ChangedFiles", token), patchPath, token);
    await SelectDiffLayout(window, "原始补丁", token);
    await WaitValue(window, "RawDiff", "+second edit", token);
    await SelectDiffLayout(window, "左右对照", token);
    await WaitText(window, "HunkPosition", "1 / 2", token);
    await Invoke(window, "NextHunk", token);
    await WaitText(window, "HunkPosition", "2 / 2", token);
    await Invoke(window, "PreviousHunk", token);
    await WaitText(window, "HunkPosition", "1 / 2", token);
    await Invoke(window, "ApplyHunkButton", token);
    await WaitOperation(app, window, "已暂存所选变更块。", token);
    patch = await RunTool("git", workspace, token, "diff", "--cached", "--", patchPath);
    Require(patch.Contains("+first edit") && patch.Contains("+second edit") && !patch.Contains("+third edit"),
        "Hunk staging must target one hunk.");
    await SelectDiffLayout(window, "原始补丁", token);
    Console.WriteLine("PASS: line stage/unstage and hunk stage preserved unrelated worktree edits");
    var encodingPath = Path.Combine(workspace, "encoding.txt");
    var gbk = Encoding.GetEncoding(936);
    var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
    await File.WriteAllTextAsync(encodingPath, "旧版颜色参数\n", gbk, token);
    await RunTool("git", workspace, token, "add", "--", "encoding.txt");
    await File.WriteAllTextAsync(encodingPath, "新版着色参数\n", utf8Bom, token);
    await InvokeMenu(window, "WorkspaceMenu", "RefreshButton", token);
    await SelectItem(await Control(window, "ChangedFiles", token), "encoding.txt", token);
    await WaitValue(window, "RawDiff", "旧版颜色参数", token);
    await WaitValue(window, "RawDiff", "新版着色参数", token);
    await SelectDiffLayout(window, "左右对照", token);
    await SelectDiffRow(window, "\uFEFF新版着色参数", token);
    var encodedDiffGrid = (GridPattern)(await Control(window, "SideBySide", token)).GetCurrentPattern(GridPattern.Pattern);
    var encodedHunk = TreeWalker.ControlViewWalker.GetParent(encodedDiffGrid.GetItem(0, 1));
    ((SelectionItemPattern)encodedHunk.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    await Invoke(window, "ApplyHunkButton", token);
    await WaitOperation(app, window, "已暂存所选变更块。", token);
    var expectedBlob = await RunTool("git", workspace, token, "hash-object", "--no-filters", encodingPath);
    var stagedBlob = await RunTool("git", workspace, token, "rev-parse", ":encoding.txt");
    Require(stagedBlob == expectedBlob, "Staging an encoded hunk changed the original bytes.");
    await SelectDiffLayout(window, "原始补丁", token);
    Console.WriteLine("PASS: GBK and UTF-8 BOM preview and byte-exact hunk staging");

    async Task GitDialog(string? menuId, string commandId, string title, string? input = null, string? extra = null,
        bool option = false, string? choice = null)
    {
        if (menuId is null)
        {
            var command = await Control(window, commandId, token);
            ((InvokePattern)command.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }
        else
        {
            var git = await Control(window, "GitOperationsMenu", token);
            var menu = await OpenMenuChild(git, entry => entry.Current.AutomationId == menuId, menuId, token);
            var item = await OpenMenuChild(menu, entry => entry.Current.AutomationId == commandId, commandId, token);
            ((InvokePattern)item.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        }
        var dialog = await FindDialog(app, window, title, token);
        if (choice is not null)
        {
            var picker = await Control(dialog, "GitActionChoice", token);
            ((ExpandCollapsePattern)picker.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
            var selection = await Until(() =>
            {
                var item = picker.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
                    new PropertyCondition(AutomationElement.NameProperty, choice)));
                return item?.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern) == true
                    ? (SelectionItemPattern)pattern : null;
            }, $"selectable Git branch {choice}", token);
            selection.Select();
        }
        if (input is not null)
            SetCommitMessage(await Control(dialog, "GitActionInput", token), input);
        if (extra is not null)
            SetCommitMessage(await Control(dialog, "GitActionExtra", token), extra);
        if (option)
            await ToggleCheckbox(dialog, "GitActionOption", token);
        await Invoke(dialog, "GitActionConfirm", token);
    }
}

static async Task SelectDiffRow(AutomationElement window, string text, CancellationToken token, int column = 3,
    bool addToSelection = false)
{
    var diff = await Control(window, "SideBySide", token);
    var rowType = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.DataItem);
    var name = new PropertyCondition(AutomationElement.NameProperty, text);
    var grid = (GridPattern)diff.GetCurrentPattern(GridPattern.Pattern);
    var row = await Until(() =>
    {
        for (var i = 0; i < grid.Current.RowCount; i++)
        {
            // DataGrid realizes virtualized cells on demand.
            var cell = grid.GetItem(i, column);
            if (cell.Current.Name != text && cell.FindFirst(TreeScope.Descendants, name) is null)
                continue;
            return TreeWalker.ControlViewWalker.GetParent(cell);
        }
        return diff.FindAll(TreeScope.Descendants, rowType).Cast<AutomationElement>()
            .FirstOrDefault(candidate => candidate.FindFirst(TreeScope.Descendants, name) is not null);
    }, $"diff row {text}", token);
    var selection = (SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern);
    if (addToSelection)
        selection.AddToSelection();
    else
        selection.Select();
}

static async Task ToggleCheckbox(AutomationElement window, string id, CancellationToken token)
{
    var checkbox = await Control(window, id, token);
    ((TogglePattern)checkbox.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
}

static void SetCommitMessage(AutomationElement input, string text) =>
    ((ValuePattern)input.GetCurrentPattern(ValuePattern.Pattern)).SetValue(text);

static async Task SelectDiffLayout(AutomationElement window, string label, CancellationToken token)
{
    var layout = await Until(() => window.FindFirst(TreeScope.Descendants, new AndCondition(
        new PropertyCondition(AutomationElement.AutomationIdProperty, "DiffLayout"),
        new PropertyCondition(AutomationElement.IsOffscreenProperty, false))), "diff layout selector", token);
    var expansion = (ExpandCollapsePattern)layout.GetCurrentPattern(ExpandCollapsePattern.Pattern);
    expansion.Expand();
    try
    {
        var option = await Until(() => layout.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem),
            new PropertyCondition(AutomationElement.NameProperty, label))), label, token);
        ((SelectionItemPattern)option.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    }
    finally
    {
        if (expansion.Current.ExpandCollapseState == ExpandCollapseState.Expanded)
            expansion.Collapse();
    }
}

static async Task SelectRadio(AutomationElement window, string id, CancellationToken token)
{
    var radio = await Control(window, id, token);
    ((SelectionItemPattern)radio.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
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

static Task<AutomationElement> MainWindow(Process app, CancellationToken token) => Until(() =>
{
    if (app.HasExited)
        throw new InvalidOperationException($"Desktop exited during startup (exit {app.ExitCode}).");
    return FindWindow(app, AutomationElement.NameProperty, "DevWorkbench");
}, "published WPF main window", token);

static AutomationElement? FindWindow(Process app, AutomationProperty property, string value) =>
    AutomationElement.RootElement.FindFirst(TreeScope.Children, new AndCondition(
        new PropertyCondition(AutomationElement.ProcessIdProperty, app.Id), new PropertyCondition(property, value)));

static async Task PickDirectory(Process app, AutomationElement window, string path, CancellationToken token)
{
    await InvokeMenu(window, "WorkspaceMenu", "BrowseButton", token);
    var dialog = await FindDialog(app, window, "选择工作区目录", token);
    var location = await Control(dialog, "PathPickerLocation", token);
    var value = (ValuePattern)location.GetCurrentPattern(ValuePattern.Pattern);
    value.SetValue(path);
    Require(value.Current.Value == path, "Folder picker did not accept the typed path.");
    await Invoke(dialog, "PathPickerAccept", token);
    await Until(() => FindNativeDialog(app, window, "选择工作区目录") is null ? window : null,
        "folder picker confirmation", token);
}

static async Task<AutomationElement> FindDialog(Process app, AutomationElement window, string title, CancellationToken token)
{
    try
    {
        return await Until(() => FindNativeDialog(app, window, title), $"native dialog {title}", token);
    }
    catch (TimeoutException)
    {
        Console.Error.WriteLine($"Desktop process exited: {app.HasExited}");
        foreach (AutomationElement item in AutomationElement.RootElement.FindAll(TreeScope.Children,
            new PropertyCondition(AutomationElement.ProcessIdProperty, app.Id)))
        {
            Console.Error.WriteLine($"Window: {item.Current.Name} [{item.Current.ClassName}]");
            foreach (AutomationElement child in item.FindAll(TreeScope.Children, Condition.TrueCondition))
                Console.Error.WriteLine($"  {child.Current.Name} [{child.Current.ClassName}] ({child.Current.AutomationId})");
        }
        throw;
    }
}

static AutomationElement? FindNativeDialog(Process app, AutomationElement window, string title) =>
    FindWindow(app, AutomationElement.NameProperty, title) ?? window.FindFirst(TreeScope.Descendants, new AndCondition(
        new PropertyCondition(AutomationElement.NameProperty, title),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window)));

static async Task ReopenRecent(AutomationElement window, string path, CancellationToken token)
{
    var workspace = await Control(window, "WorkspaceMenu", token);
    var recent = await OpenMenuChild(workspace, menu => menu.Current.AutomationId == "RecentMenu", "RecentMenu", token);
    var entry = await OpenMenuChild(recent, menu => menu.Current.Name == path
        || menu.Current.Name.StartsWith($"{path}（", StringComparison.Ordinal), $"recent workspace {path}", token);
    ((InvokePattern)entry.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
}

static async Task<AutomationElement> OpenMenuChild(AutomationElement parent, Func<AutomationElement, bool> matches,
    string description, CancellationToken token)
{
    var expansion = (ExpandCollapsePattern)parent.GetCurrentPattern(ExpandCollapsePattern.Pattern);
    var menuItems = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem);
    try
    {
        return await Until(() =>
        {
            if (expansion.Current.ExpandCollapseState == ExpandCollapseState.Collapsed)
                expansion.Expand();
            return parent.FindAll(TreeScope.Descendants, menuItems)
                .Cast<AutomationElement>().FirstOrDefault(item => item.Current.IsEnabled && matches(item));
        }, description, token);
    }
    catch (TimeoutException)
    {
        Console.Error.WriteLine($"Menu {parent.Current.Name}: {expansion.Current.ExpandCollapseState}; {parent.Current.BoundingRectangle}; offscreen={parent.Current.IsOffscreen}");
        foreach (AutomationElement item in parent.FindAll(TreeScope.Descendants, menuItems))
            Console.Error.WriteLine($"  {item.Current.Name} ({item.Current.AutomationId}) enabled={item.Current.IsEnabled}");
        throw;
    }
}

static async Task InvokeMenu(AutomationElement window, string parentId, string id, CancellationToken token)
{
    var parent = await Control(window, parentId, token);
    var item = await OpenMenuChild(parent, menu => menu.Current.AutomationId == id, id, token);
    ((InvokePattern)item.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
}

static async Task SelectItem(AutomationElement list, string text, CancellationToken token)
{
    var item = await Until(() => list.FindAll(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
        .Cast<AutomationElement>().FirstOrDefault(candidate => candidate.Current.Name == text
            || candidate.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, text)) is not null),
        $"list item {text}", token);
    ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
}

static Task<AutomationElement> TreeItem(AutomationElement tree, string name, CancellationToken token) =>
    Until(() => tree.FindFirst(TreeScope.Descendants, new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem),
        new PropertyCondition(AutomationElement.NameProperty, name))), $"tree item {name}", token);

static Task<AutomationElement> WaitValue(AutomationElement window, string id, string text, CancellationToken token) => Until(() =>
{
    var control = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
    if (control?.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) != true)
        return null;
    var value = ((ValuePattern)pattern).Current.Value;
    return value.Contains(text, StringComparison.Ordinal) ? control : null;
}, $"{id} contains {text}", token);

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

static async Task CloseWindow(Process app, AutomationElement window, CancellationToken token)
{
    ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern)).Close();
    await app.WaitForExitAsync(token);
    Require(app.ExitCode == 0, $"Desktop exited with code {app.ExitCode}.");
}

static Task<AutomationElement> WaitWindowBounds(AutomationElement window, System.Windows.Rect expected, CancellationToken token) =>
    Until(() =>
    {
        var bounds = window.Current.BoundingRectangle;
        const double tolerance = 2;
        return Math.Abs(bounds.Left - expected.Left) <= tolerance && Math.Abs(bounds.Top - expected.Top) <= tolerance
            && Math.Abs(bounds.Width - expected.Width) <= tolerance && Math.Abs(bounds.Height - expected.Height) <= tolerance
            ? window : null;
    }, $"window bounds {expected}", token);

static Task<AutomationElement> WaitVisualState(AutomationElement window, WindowVisualState expected, CancellationToken token) =>
    Until(() => ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState == expected
        ? window : null, $"window state {expected}", token);

static Task<AutomationElement> Control(AutomationElement parent, string id, CancellationToken token) => Until(() =>
    parent.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)), id, token);

static async Task Invoke(AutomationElement parent, string id, CancellationToken token)
{
    var button = await Until(() => parent.FindFirst(TreeScope.Descendants, new AndCondition(
        new PropertyCondition(AutomationElement.AutomationIdProperty, id),
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
        new PropertyCondition(AutomationElement.IsEnabledProperty, true))), $"enabled button {id}", token);
    ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
}

static Task<AutomationElement> WaitText(AutomationElement window, string id, string text, CancellationToken token,
    TimeSpan? timeout = null) => Until(() =>
{
    var control = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
    return control?.Current.Name == text ? control : null;
}, $"{id} = {text}", token, timeout);

static async Task WaitOperation(Process app, AutomationElement window, string expected, CancellationToken token, bool prefix = false)
{
    await InvokeMenu(window, "WorkbenchMenu", "OpenVcsOperationLog", token);
    var log = await FindDialog(app, window, "版本控制日志", token);
    try
    {
        await Until(() =>
        {
            var detail = log.FindFirst(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.AutomationIdProperty, "OperationLogDetail"));
            if (detail?.GetCurrentPattern(ValuePattern.Pattern) is not ValuePattern value)
                return null;
            var message = value.Current.Value;
            return (prefix ? message.StartsWith(expected, StringComparison.Ordinal) : message == expected) ? detail : null;
        }, $"operation log = {expected}", token);
    }
    finally
    {
        ((WindowPattern)log.GetCurrentPattern(WindowPattern.Pattern)).Close();
    }
}

static async Task<T> Until<T>(Func<T?> read, string expectation, CancellationToken token,
    TimeSpan? timeout = null) where T : class
{
    var elapsed = Stopwatch.StartNew();
    var limit = timeout ?? TimeSpan.FromSeconds(15);
    while (!token.IsCancellationRequested && elapsed.Elapsed < limit)
    {
        try
        {
            if (read() is { } result)
                return result;
        }
        catch (ElementNotAvailableException)
        {
        }
        await Task.Delay(100, token);
    }
    throw new TimeoutException($"UI Automation timed out waiting for {expectation}.");
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}
