using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Windows.Automation;
using DevWorkbench.Client;
using DevWorkbench.Core;

if (args.Length is not (2 or 3))
{
    Console.Error.WriteLine("Usage: DevWorkbench.DesktopSmoke <joint publish directory> <test output parent> [explicit test host exe]");
    return 1;
}

var publish = Path.GetFullPath(args[0]);
var desktop = Path.Combine(publish, "DevWorkbench.Desktop.exe");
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
var testHostPath = args.Length == 3 ? Path.GetFullPath(args[2]) : null;
Console.WriteLine($"Smoke data: {root}; session {Process.GetCurrentProcess().SessionId}; interactive {Environment.UserInteractive}");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
var token = deadline.Token;
Process? app = null;
var productionStopped = false;
try
{
    app = StartDesktop(profile);
    var window = await MainWindow(app, token);
    await WaitText(window, "ConnectionText", "宿主已连接", token);
    var host = await client.PingAsync(token);
    Require(host.TaskKinds.Count == 0, "Production host exposed a task type.");
    Require(FindPublishedHost(hostPath), "The packaged independent task host process did not start.");
    Console.WriteLine($"PASS: published WPF window started packaged host {host.InstanceId:D}");

    await PickDirectory(app, window, firstPath, token);
    var firstId = await WorkspaceId(window, firstPath, token);
    await WaitText(window, "TaskSummary", "当前工作区没有任务。此宿主尚未注册任务类型。", token);
    await CheckNavigation(window, firstId, token);
    await PickDirectory(app, window, secondPath, token);
    var secondId = await WorkspaceId(window, secondPath, token);
    Require(firstId != secondId, "Two real directories shared an ID.");
    var recent = await client.ListRecentWorkspacesAsync(token);
    Require(recent.Length == 2 && recent[0].Id == secondId && recent[1].Id == firstId,
        "IPC recents do not match the folders opened in the desktop.");
    Console.WriteLine($"PASS: native folder picker switched real paths, {firstId:D} and {secondId:D}");

    await ReopenRecent(window, firstPath, token);
    Require(await WorkspaceId(window, firstPath, token) == firstId, "Recent reopened with a different ID.");
    await CloseWindow(app, window, token);
    app.Dispose();
    app = null;
    Require((await client.PingAsync(token)).InstanceId == host.InstanceId, "Ordinary window close stopped the host.");

    app = StartDesktop(profile);
    window = await MainWindow(app, token);
    Require(await WorkspaceId(window, firstPath, token) == firstId, "Desktop restart did not restore the same workspace ID.");
    Require((await client.PingAsync(token)).InstanceId == host.InstanceId, "Desktop restart replaced the existing host.");
    Console.WriteLine("PASS: recent reopened by original ID; ordinary close kept the host; desktop restart restored the same ID");

    Directory.Move(secondPath, secondPath + " moved");
    await ReopenRecent(window, secondPath, token);
    Require(await WorkspaceId(window, secondPath, token) == secondId, "Missing history lost its ID.");
    await WaitText(window, "WorkspaceAvailabilityText", "目录缺失", token);
    Directory.CreateDirectory(secondPath);
    await ReopenRecent(window, secondPath, token);
    await WaitText(window, "WorkspaceAvailabilityText", "目录已被替换", token);
    Require(await WorkspaceId(window, secondPath, token) == secondId, "Replacement inherited the old identity.");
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
        await WaitText(window, "WorkspaceAvailabilityText", "目录无法访问", token);
        Require(await WorkspaceId(window, firstPath, token) == firstId, "Inaccessible workspace lost its ID.");
    }
    finally
    {
        originalAccess.SetSecurityDescriptorBinaryForm(originalAccess.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        firstDirectory.SetAccessControl(originalAccess);
    }
    await ReopenRecent(window, secondPath, token);
    await WaitText(window, "WorkspaceAvailabilityText", "目录已被替换", token);
    Console.WriteLine("PASS: missing, replaced and access-denied directories kept their original historical workspace IDs");

    await client.ShutdownAsync(token);
    await WaitText(window, "ConnectionText", "宿主未连接", token);
    await Invoke(window, "ReconnectButton", token);
    await WaitText(window, "ConnectionText", "宿主已连接", token);
    await WaitText(window, "WorkspaceAvailabilityText", "目录已被替换", token);
    Require(await WorkspaceId(window, secondPath, token) == secondId, "Reconnect lost the selected workspace ID.");
    Require((await client.PingAsync(token)).InstanceId != host.InstanceId, "Reconnect did not start a different host instance.");
    Console.WriteLine("PASS: desktop detected disconnect and reconnected to a new host by original workspace ID");
    await CloseWindow(app, window, token);
    await client.ShutdownAsync(token);
    productionStopped = true;
    if (testHostPath is not null)
        await CheckTaskCenter(testHostPath, token);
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

static Process StartForProfile(string executable, HostProfile target)
{
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
    start.ArgumentList.Add("--data-root");
    start.ArgumentList.Add(target.DataRoot);
    return Process.Start(start) ?? throw new InvalidOperationException($"Could not start {executable}.");
}

async Task CheckTaskCenter(string executable, CancellationToken token)
{
    var testProfile = new HostProfile(Path.Combine(root, "explicit-test-profile"));
    var test = new TaskHostClient(testProfile);
    using var controlled = StartForProfile(executable, testProfile);
    Process? restarted = null;
    try
    {
        var originalHost = await ReadyTestHost(test, token);
        using var testApp = StartDesktop(testProfile);
        try
        {
            var window = await MainWindow(testApp, token);
            await WaitText(window, "ConnectionText", "宿主已连接", token);
            await PickDirectory(testApp, window, firstPath, token);
            var workspace = await WorkspaceId(window, firstPath, token);
            var active = await test.SubmitTaskAsync(new(Guid.NewGuid(), workspace, "test.controlled", InputJson: "\"wait\""), token);
            await FindTask(window, active.Id, token);
            await WaitValue(window, "TaskDetail", "运行中 · 37%", token);
            await Invoke(window, "CancelTaskButton", token);
            await WaitValue(window, "TaskDetail", "已取消 · 37%", token);
            Require((await test.GetTaskAsync(active.Id, token))?.Status == WorkTaskStatus.Cancelled,
                "Desktop cancellation did not update the host record.");

            var finished = await test.SubmitTaskAsync(new(Guid.NewGuid(), workspace, "test.controlled"), token);
            await FindTask(window, finished.Id, token);
            await WaitValue(window, "TaskDetail", "成功", token);
            await WaitText(window, "EvidenceSummary", "本页 1 项证据。", token);
            var evidenceList = await Control(window, "EvidenceList", token);
            await SelectItem(evidenceList, "task.log", token);
            await Invoke(window, "ExportButton", token);
            var destination = Path.Combine(firstPath, "task.log");
            var status = await Control(window, "StatusText", token);
            var savedStatus = $"已保存证据到 {destination}";
            var dialogOrStatus = await Until(() => status.Current.Name == savedStatus ? status
                : FindNativeDialog(testApp, window, "保存经校验的证据"), "save dialog or completed export", token);
            if (dialogOrStatus.Current.ControlType == ControlType.Window)
                await Invoke(dialogOrStatus, "1", token);
            await WaitText(window, "StatusText", savedStatus, token);
            Require(await File.ReadAllTextAsync(destination, token) == "Completed by the acceptance host.",
                "Desktop exported different bytes than the indexed evidence.");

            var interrupted = await test.SubmitTaskAsync(new(Guid.NewGuid(), workspace, "test.controlled", InputJson: "\"wait\""), token);
            await FindTask(window, interrupted.Id, token);
            await WaitValue(window, "TaskDetail", "运行中 · 37%", token);
            controlled.Kill();
            await controlled.WaitForExitAsync(token);
            await WaitText(window, "ConnectionText", "宿主未连接", token);
            restarted = StartForProfile(executable, testProfile);
            Require((await ReadyTestHost(test, token)).InstanceId != originalHost.InstanceId, "Explicit host did not restart.");
            await Invoke(window, "ReconnectButton", token);
            await WaitValue(window, "TaskDetail", "结果未知", token);
            Require((await test.GetTaskAsync(interrupted.Id, token)) is { ResultUnknown: true, Progress: 37 },
                "Interrupted task lost its ID, progress or unknown result state.");

            await PickDirectory(testApp, window, secondPath, token);
            var alternate = await WorkspaceId(window, secondPath, token);
            Require(alternate != workspace, "Workspace switch did not change identity.");
            await WaitText(window, "TaskSummary", "当前工作区没有任务。", token);
            await FindTask(window, interrupted.Id, token);
            await WaitValue(window, "TaskDetail", "当前工作区找不到任务", token);
            await ReopenRecent(window, firstPath, token);
            Require(await WorkspaceId(window, firstPath, token) == workspace, "Workspace reopen changed its ID.");
            await FindTask(window, interrupted.Id, token);
            await WaitValue(window, "TaskDetail", "结果未知", token);
            await WaitText(window, "EvidenceSummary", "本页没有证据。", token);
            Console.WriteLine("PASS: explicit test host displayed live progress, accepted UI cancellation, exported verified evidence, and recovered an unknown result by ID in its own workspace");

            await FindTask(window, interrupted.Id, token);
            await ReopenRecent(window, firstPath, token);
            await ReopenRecent(window, secondPath, token);
            Require(await WorkspaceId(window, secondPath, token) == alternate, "The latest workspace selection lost its ID.");
            await WaitText(window, "TaskSummary", "当前工作区没有任务。", token);
            await WaitValue(window, "TaskDetail", "选择任务或输入 ID 查询详情。", token);
            Console.WriteLine("PASS: successive workspace selections after a detail query left only the newest workspace visible");
            await CloseWindow(testApp, window, token);
        }
        finally
        {
            if (!testApp.HasExited)
                testApp.Kill();
        }
    }
    finally
    {
        if (restarted is { HasExited: false })
            restarted.Kill();
        restarted?.Dispose();
        if (!controlled.HasExited)
            controlled.Kill();
    }
}

static async Task<HostInfo> ReadyTestHost(TaskHostClient client, CancellationToken token)
{
    var elapsed = Stopwatch.StartNew();
    while (true)
    {
        try
        {
            var info = await client.PingAsync(token);
            Require(info.TaskKinds.SequenceEqual(["test.controlled"]), "The explicitly started host did not register its test handler.");
            return info;
        }
        catch (Exception error) when (elapsed.Elapsed < TimeSpan.FromSeconds(10) && error is IOException or TimeoutException)
        {
            await Task.Delay(100, token);
        }
    }
}

static async Task CheckNavigation(AutomationElement window, Guid expectedId, CancellationToken token)
{
    var navigation = await Control(window, "Navigation", token);
    foreach (var label in new[] { "版本变更（Git / SVN）", "代码审查", "发布报告", "调试与性能（Visual Studio / ETW）", "图形诊断（RenderDoc）" })
    {
        await SelectItem(navigation, label, token);
        await WaitText(window, "FeatureTitle", label, token);
        await WaitText(window, "FeatureStatus", "此功能尚未实现。", token);
        await WaitValue(window, "WorkspaceId", expectedId.ToString("D"), token);
        await WaitText(window, "TaskSummary", "当前工作区没有任务。此宿主尚未注册任务类型。", token);
    }
    Console.WriteLine("PASS: all five navigation items shared the same workspace and real empty task center");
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
    await Invoke(window, "BrowseButton", token);
    var dialog = await FindDialog(app, window, "选择工作区目录", token);
    await SetNativePath(dialog, path, token);
    await Invoke(dialog, "1", token);
    // Common Item Dialog may navigate into a typed absolute directory before confirming it.
    await Task.Delay(500, token);
    var remaining = FindNativeDialog(app, window, "选择工作区目录");
    if (remaining is not null)
        await Invoke(remaining, "1", token);
    await Until(() => FindNativeDialog(app, window, "选择工作区目录") is null ? window : null,
        "folder picker confirmation", token);
}

static async Task SetNativePath(AutomationElement dialog, string path, CancellationToken token)
{
    var editCondition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit);
    AutomationElement input;
    try
    {
        input = await Until(() => dialog.FindAll(TreeScope.Descendants, editCondition).Cast<AutomationElement>()
            .FirstOrDefault(edit => edit.Current.AutomationId is "1152" or "1001"
                && edit.TryGetCurrentPattern(ValuePattern.Pattern, out _)), "native file or folder name input", token);
    }
    catch (TimeoutException)
    {
        foreach (AutomationElement edit in dialog.FindAll(TreeScope.Descendants, editCondition))
        {
            if (edit.Current.ClassName != "UIProperty")
                Console.Error.WriteLine($"Dialog edit: {edit.Current.Name} [{edit.Current.ClassName}] ({edit.Current.AutomationId})");
        }
        throw;
    }
    var value = (ValuePattern)input.GetCurrentPattern(ValuePattern.Pattern);
    input.SetFocus();
    value.SetValue(path);
    Require(value.Current.Value == path, "Native picker did not accept the path in its edit field.");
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
    await SelectItem(await Control(window, "RecentList", token), path, token);
    await Invoke(window, "ReopenButton", token);
}

static async Task SelectItem(AutomationElement list, string text, CancellationToken token)
{
    var item = await Until(() => list.FindAll(TreeScope.Children,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
        .Cast<AutomationElement>().FirstOrDefault(candidate => candidate.Current.Name == text
            || candidate.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, text)) is not null),
        $"list item {text}", token);
    ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
}

static async Task FindTask(AutomationElement window, Guid id, CancellationToken token)
{
    var input = await Control(window, "TaskIdInput", token);
    ((ValuePattern)input.GetCurrentPattern(ValuePattern.Pattern)).SetValue(id.ToString("D"));
    await Invoke(window, "FindTaskButton", token);
}

static Task<AutomationElement> WaitValue(AutomationElement window, string id, string text, CancellationToken token) => Until(() =>
{
    var control = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
    if (control?.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) != true)
        return null;
    var value = ((ValuePattern)pattern).Current.Value;
    return value.Contains(text, StringComparison.Ordinal) ? control : null;
}, $"{id} contains {text}", token);

static async Task<Guid> WorkspaceId(AutomationElement window, string path, CancellationToken token)
{
    await WaitText(window, "WorkspacePath", path, token);
    var idBox = await Control(window, "WorkspaceId", token);
    var value = await Until(() =>
    {
        var text = ((ValuePattern)idBox.GetCurrentPattern(ValuePattern.Pattern)).Current.Value;
        return Guid.TryParse(text, out _) ? text : null;
    }, "workspace ID", token);
    return Guid.Parse(value);
}

static async Task CloseWindow(Process app, AutomationElement window, CancellationToken token)
{
    ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern)).Close();
    await app.WaitForExitAsync(token);
    Require(app.ExitCode == 0, $"Desktop exited with code {app.ExitCode}.");
}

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

static Task<AutomationElement> WaitText(AutomationElement window, string id, string text, CancellationToken token) => Until(() =>
{
    var control = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
    return control?.Current.Name == text ? control : null;
}, $"{id} = {text}", token);

static async Task<T> Until<T>(Func<T?> read, string expectation, CancellationToken token) where T : class
{
    var timeout = Stopwatch.StartNew();
    while (!token.IsCancellationRequested && timeout.Elapsed < TimeSpan.FromSeconds(15))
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
