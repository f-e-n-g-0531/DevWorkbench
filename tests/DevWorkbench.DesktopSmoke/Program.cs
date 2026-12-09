using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using DevWorkbench.Client;
using DevWorkbench.Core;

if (args.Length != 2)
{
    Console.Error.WriteLine("Usage: DevWorkbench.DesktopSmoke <joint publish directory> <test output parent>");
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
const string unicodeSvnPath = "改动 @svn.txt";
Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
var svnPathEncoding = Encoding.GetEncoding((int)GetACP());
// Windows Subversion builds can pass paths through the system ANSI code page.
var svnPath = svnPathEncoding.GetString(svnPathEncoding.GetBytes(unicodeSvnPath)) == unicodeSvnPath
    ? unicodeSvnPath : "changes @svn.txt";
Console.WriteLine($"Smoke data: {root}; session {Process.GetCurrentProcess().SessionId}; interactive {Environment.UserInteractive}");
Console.WriteLine($"SVN fixture path: {svnPath}; Windows ANSI code page {svnPathEncoding.CodePage}");
using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(120));
var token = deadline.Token;
Process? app = null;
var productionStopped = false;
try
{
    await CreateVcsFixture(firstPath, root, svnPath, token);
    app = StartDesktop(profile);
    var window = await MainWindow(app, token);
    await WaitText(window, "ConnectionText", "宿主已连接", token);
    var host = await client.PingAsync(token);
    Require(host.TaskKinds.Count == 0, "Production host exposed a task type.");
    Require(FindPublishedHost(hostPath), "The packaged independent task host process did not start.");
    Console.WriteLine($"PASS: published WPF window started packaged host {host.InstanceId:D}");

    await PickDirectory(app, window, firstPath, token);
    var firstId = await WorkspaceId(window, firstPath, token);
    await CheckVcs(app, window, firstPath, root, svnPath, token);
    await CheckNavigation(window, firstId, token);
    await PickDirectory(app, window, secondPath, token);
    var secondId = await WorkspaceId(window, secondPath, token);
    Require(firstId != secondId, "Two real directories shared an ID.");
    var recent = await client.ListRecentWorkspacesAsync(token);
    Require(recent.Length == 2 && recent[0].Id == secondId && recent[1].Id == firstId,
        "IPC recents do not match the folders opened in the desktop.");
    Console.WriteLine($"PASS: native folder picker switched real paths, {firstId:D} and {secondId:D}");

    await InvokeMenu(window, "QuickOpenWorkspace", token);
    var quickOpen = await FindDialog(app, window, "快速打开工作区", token);
    SetCommitMessage(await Control(quickOpen, "WorkspaceQuickFilter", token), "first workspace");
    SetCommitMessage(await Control(quickOpen, "WorkspaceGroupName", token), "验证分组");
    await Invoke(quickOpen, "SaveWorkspaceGroup", token);
    await Invoke(quickOpen, "SummarizeWorkspace", token);
    await WaitValue(quickOpen, "WorkspaceRepositorySummary", "个可达提交", token);
    await Invoke(quickOpen, "WorkspaceQuickOpen", token);
    Require(await WorkspaceId(window, firstPath, token) == firstId, "Recent reopened with a different ID.");
    var originalBounds = window.Current.BoundingRectangle;
    var workArea = System.Windows.Forms.Screen.FromHandle(new IntPtr(window.Current.NativeWindowHandle)).WorkingArea;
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
    Require((await client.PingAsync(token)).InstanceId == host.InstanceId, "Ordinary window close stopped the host.");

    app = StartDesktop(profile);
    window = await MainWindow(app, token);
    await WaitWindowBounds(window, rememberedBounds, token);
    Require(await WorkspaceId(window, firstPath, token) == firstId, "Desktop restart did not restore the same workspace ID.");
    await WaitText(window, "RepositoryStatus", "SVN 工作副本 · 1 项变更", token);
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
    await InvokeMenu(window, "ReconnectButton", token);
    await WaitText(window, "ConnectionText", "宿主已连接", token);
    await WaitText(window, "WorkspaceAvailabilityText", "目录已被替换", token);
    Require(await WorkspaceId(window, secondPath, token) == secondId, "Reconnect lost the selected workspace ID.");
    Require((await client.PingAsync(token)).InstanceId != host.InstanceId, "Reconnect did not start a different host instance.");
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
    Console.WriteLine("PASS: window reopened at its previous position and size and restored maximize after closing minimized");
    await CloseWindow(app, window, token);
    app.Dispose();

    var layoutPath = Path.Combine(profile.DataRoot, "desktop-window-layout.json");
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
    await WaitText(window, "ConnectionText", "宿主已连接", token);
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
    await client.ShutdownAsync(token);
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

static async Task CheckNavigation(AutomationElement window, Guid expectedId, CancellationToken token)
{
    string[] modules = ["版本变更", "代码审查", "发布报告", "调试与性能", "图形诊断"];
    var navigation = await Control(window, "Navigation", token);
    var tabs = navigation.FindAll(TreeScope.Children,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
    Require(tabs.Cast<AutomationElement>().Select(tab => tab.Current.Name).SequenceEqual(modules),
        "Top navigation must contain exactly the five product modules in order.");
    foreach (var label in modules.Skip(1))
    {
        await SelectTab(window, label, token);
        await Until(() => window.FindFirst(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.NameProperty, $"{label}尚未接入。")), label, token);
        await WaitValue(window, "WorkspaceId", expectedId.ToString("D"), token);
    }
    await SelectTab(window, "版本变更", token);
    await WaitText(window, "RepositoryStatus", "SVN 工作副本 · 1 项变更", token);
    Console.WriteLine("PASS: all five top tabs shared the same workspace and preserved the selected repository");
}

static async Task SelectTab(AutomationElement window, string name, CancellationToken token)
{
    var navigation = await Control(window, "Navigation", token);
    var tab = await Until(() => navigation.FindFirst(TreeScope.Descendants, new AndCondition(
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem),
        new PropertyCondition(AutomationElement.NameProperty, name))), $"tab {name}", token);
    ((SelectionItemPattern)tab.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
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
    await File.WriteAllTextAsync(svnFile, "svn-baseline\n", token);
    await RunTool("svn", working, token, "add", $"{Path.GetFileName(svnFile)}@");
    await RunTool("svn", working, token, "commit", "-m", "SVN initial");
    await File.WriteAllTextAsync(svnFile, "svn-committed\n", token);
    await RunTool("svn", working, token, "commit", "-m", "SVN update");
    await File.WriteAllTextAsync(svnFile, "svn-uncommitted\n", token);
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
    await ToggleRaw(window, token);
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
    await Invoke(window, "CompareHistoryButton", token);
    var prefilled = await FindDialog(app, window, "比较版本", token);
    await WaitValue(prefilled, "RevisionFrom", (await RunTool("git", workspace, token, "rev-parse", "HEAD~2")).Trim(), token);
    await WaitValue(prefilled, "RevisionTo", (await RunTool("git", workspace, token, "rev-parse", "HEAD")).Trim(), token);
    await Invoke(prefilled, "CompareRevisions", token);
    await WaitValue(window, "RawDiff", "+topic-only", token);
    await Invoke(window, "ReturnToCommitButton", token);
    var refs = await Control(window, "ReferenceList", token);
    await SelectItem(refs, "release-smoke", token);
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
    await WaitText(window, "WriteStatus", "分支或暂存区已变化，请检查刷新后的变更再提交。", token);
    await WaitValue(window, "CommitMessage", "测试 Git 提交", token);
    await WaitValue(window, "CommitDescription", "保留工作区内容。", token);
    await WaitText(window, "StagedHeading", "已暂存 (1)", token);
    Require((await RunTool("git", workspace, token, "log", "-1", "--format=%s")).Trim() == "Merge topic",
        "A stale index created a commit.");
    await File.WriteAllTextAsync(Path.Combine(workspace, gitPath), "git-staged\n", token);
    await RunTool("git", workspace, token, "add", "--", gitPath);
    await File.WriteAllTextAsync(Path.Combine(workspace, gitPath), "git-uncommitted\n", token);
    await Invoke(window, "VcsRefresh", token);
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
    var combo = await Control(window, "Repositories", token);
    var dropdown = (ExpandCollapsePattern)combo.GetCurrentPattern(ExpandCollapsePattern.Pattern);
    dropdown.Expand();
    var choices = combo.FindAll(TreeScope.Descendants,
        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem));
    Require(choices.Count == 2, $"Repository discovery returned {choices.Count} choices.");
    await SelectItem(combo, "svn-working · SVN", token);
    dropdown.Collapse();
    await WaitText(window, "RepositoryStatus", "2 条近期记录 · SVN", token);
    await WaitValue(window, "RawDiff", "-svn-baseline", token);
    await WaitValue(window, "RawDiff", "+svn-committed", token);
    await SelectRadio(window, "WorkingView", token);
    await WaitText(window, "RepositoryStatus", "SVN 工作副本 · 1 项变更", token);
    await WaitValue(window, "RawDiff", "+svn-uncommitted", token);
    await Invoke(window, "VcsRefresh", token);
    await WaitValue(window, "RawDiff", "+svn-uncommitted", token);
    var working = Path.Combine(workspace, "svn-working");
    await File.WriteAllTextAsync(Path.Combine(working, "svn-notes.txt"), "retain this file\n", token);
    await Invoke(window, "VcsRefresh", token);
    await WaitText(window, "RepositoryStatus", "SVN 工作副本 · 2 项变更", token);
    await SelectItem(await Control(window, "ChangedFiles", token), "svn-notes.txt", token);
    await Invoke(window, "StageButton", token);
    await WaitText(window, "WriteStatus", "已将所选项加入版本控制。", token);
    await SelectItem(await Control(window, "ChangedFiles", token), svnPath, token);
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
        await Until(() => window.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, "WriteStatus"),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false))) is { } status
            && status.Current.Name.StartsWith("版本比较 · ", StringComparison.Ordinal) ? status : null,
            "version comparison completed", token);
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
    await GitDialog("GitStashMenu", "GitSaveStash", "保存贮藏", "UI test stash", option: true);
    await WaitText(window, "RepositoryStatus", "smoke · 工作目录干净", token);
    await GitDialog("GitBranchMenu", "GitNewBranch", "新建分支", "ui-branch", option: true);
    await WaitText(window, "RepositoryStatus", "ui-branch · 工作目录干净", token);
    var remote = Path.Combine(root, "git-remote.git");
    await RunTool("git", root, token, "init", "--bare", remote);
    await GitDialog("GitRemoteMenu", "GitAddRemote", "添加远端", "origin", extra: remote);
    await WaitText(window, "WriteStatus", "添加远端已完成。", token);
    await GitDialog("GitRemoteMenu", "GitPush", "推送");
    await WaitText(window, "WriteStatus", "推送已完成。", token);
    Require(await RunTool("git", workspace, token, "rev-parse", "HEAD") ==
        await RunTool("git", remote, token, "rev-parse", "refs/heads/ui-branch"), "Push must update the chosen bare remote.");
    var clone = Path.Combine(root, "git-clone");
    await RunTool("git", root, token, "clone", "--branch", "ui-branch", remote, clone);
    await RunTool("git", clone, token, "-c", "user.name=Smoke", "-c", "user.email=smoke@example.invalid",
        "commit", "--allow-empty", "-m", "Remote advance");
    await RunTool("git", clone, token, "push", "origin", "ui-branch");
    await GitDialog("GitRemoteMenu", "GitFetch", "获取");
    await WaitText(window, "WriteStatus", "获取已完成。", token);
    await GitDialog("GitRemoteMenu", "GitPull", "拉取");
    await WaitText(window, "WriteStatus", "拉取已完成。", token);
    Require(await RunTool("git", workspace, token, "rev-parse", "HEAD") ==
        await RunTool("git", clone, token, "rev-parse", "HEAD"), "Pull must fast-forward to the remote commit.");
    await GitDialog("GitStashMenu", "GitApplyStash", "应用贮藏", option: true);
    await WaitText(window, "WriteStatus", "应用贮藏已完成。", token);
    await WaitText(window, "RepositoryStatus", "ui-branch → origin/ui-branch · 2 项变更", token);
    await SelectItem(await Control(window, "ChangedFiles", token), "改动 @git.txt", token);
    await WaitValue(window, "RawDiff", "+git-uncommitted", token);
    Require(File.Exists(Path.Combine(workspace, "untracked.txt")), "Stash apply lost the stored untracked file.");
    Console.WriteLine("PASS: amend, stash save/apply, branch creation/switching, remote add and fetch/push/pull against a bare Git repository");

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
    await Invoke(window, "VcsRefresh", token);
    await WaitText(window, "RepositoryStatus", "ui-branch → origin/ui-branch [+1 -0] · 3 项变更", token);
    await SelectItem(await Control(window, "ChangedFiles", token), patchPath, token);
    await WaitValue(window, "RawDiff", "+third edit across hunks", token);
    await ToggleRaw(window, token);
    await WaitText(window, "HunkPosition", "1 / 2", token);
    await Invoke(window, "NextHunk", token);
    await WaitText(window, "HunkPosition", "2 / 2", token);
    await Invoke(window, "PreviousHunk", token);
    await WaitText(window, "HunkPosition", "1 / 2", token);
    await SelectDiffRow(window, "+ first edit", token, 2);
    await ToggleCheckbox(window, "SplitDiff", token);
    await SelectDiffRow(window, "first edit", token);
    await Invoke(window, "ApplyLinesButton", token);
    await WaitText(window, "WriteStatus", "已暂存所选行。", token);
    var patch = await RunTool("git", workspace, token, "diff", "--cached", "--", patchPath);
    Require(patch.Contains("+first edit") && !patch.Contains("+second edit") && !patch.Contains("+third edit"),
        "Staging a line must keep other lines out of the index.");
    await SelectItem(await Control(window, "StagedFiles", token), patchPath, token);
    await SelectDiffRow(window, "first edit", token);
    await Invoke(window, "ApplyLinesButton", token);
    await WaitText(window, "WriteStatus", "已取消暂存所选行。", token);
    Require((await RunTool("git", workspace, token, "diff", "--cached", "--", patchPath)).Length == 0,
        "Unstaging the selected line must clear its index diff.");
    await SelectItem(await Control(window, "ChangedFiles", token), patchPath, token);
    await SelectDiffRow(window, "first edit", token);
    await Invoke(window, "ApplyHunkButton", token);
    await WaitText(window, "WriteStatus", "已暂存所选变更块。", token);
    patch = await RunTool("git", workspace, token, "diff", "--cached", "--", patchPath);
    Require(patch.Contains("+first edit") && patch.Contains("+second edit") && !patch.Contains("+third edit"),
        "Hunk staging must target one hunk.");
    await ToggleRaw(window, token);
    Console.WriteLine("PASS: line stage/unstage and hunk stage preserved unrelated worktree edits");

    async Task GitDialog(string menuId, string commandId, string title, string? input = null, string? extra = null,
        bool option = false)
    {
        var menu = await Control(window, menuId, token);
        var item = await OpenMenuChild(menu, entry => entry.Current.AutomationId == commandId, commandId, token);
        ((InvokePattern)item.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
        var dialog = await FindDialog(app, window, title, token);
        if (input is not null)
            SetCommitMessage(await Control(dialog, "GitActionInput", token), input);
        if (extra is not null)
            SetCommitMessage(await Control(dialog, "GitActionExtra", token), extra);
        if (option)
            await ToggleCheckbox(dialog, "GitActionOption", token);
        await Invoke(dialog, "GitActionConfirm", token);
    }
}

static async Task SelectDiffRow(AutomationElement window, string text, CancellationToken token, int column = 3)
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
    ((SelectionItemPattern)row.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
}

static async Task ToggleCheckbox(AutomationElement window, string id, CancellationToken token)
{
    var checkbox = await Control(window, id, token);
    ((TogglePattern)checkbox.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
}

static void SetCommitMessage(AutomationElement input, string text) =>
    ((ValuePattern)input.GetCurrentPattern(ValuePattern.Pattern)).SetValue(text);

static async Task ToggleRaw(AutomationElement window, CancellationToken token)
{
    var raw = await Until(() => window.FindFirst(TreeScope.Descendants, new AndCondition(
        new PropertyCondition(AutomationElement.AutomationIdProperty, "RawView"),
        new PropertyCondition(AutomationElement.IsEnabledProperty, true))), "enabled unified diff toggle", token);
    ((TogglePattern)raw.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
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
    await InvokeMenu(window, "BrowseButton", token);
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
    var workbench = await Control(window, "WorkbenchMenu", token);
    var recent = await OpenMenuChild(workbench, menu => menu.Current.AutomationId == "RecentMenu", "RecentMenu", token);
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

static async Task InvokeMenu(AutomationElement window, string id, CancellationToken token)
{
    var workbench = await Control(window, "WorkbenchMenu", token);
    var item = await OpenMenuChild(workbench, menu => menu.Current.AutomationId == id, id, token);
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
