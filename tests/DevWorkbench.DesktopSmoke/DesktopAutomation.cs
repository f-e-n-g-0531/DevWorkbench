using System.Diagnostics;
using System.IO;
using System.Windows.Automation;

internal static class DesktopAutomation
{
    internal static async Task SelectDiffRow(AutomationElement window, string text, CancellationToken token, int column = 3,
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

    internal static async Task ToggleCheckbox(AutomationElement window, string id, CancellationToken token)
    {
        var checkbox = await Control(window, id, token);
        ((TogglePattern)checkbox.GetCurrentPattern(TogglePattern.Pattern)).Toggle();
    }

    internal static void SetCommitMessage(AutomationElement input, string text) =>
        ((ValuePattern)input.GetCurrentPattern(ValuePattern.Pattern)).SetValue(text);

    internal static async Task SelectDiffLayout(AutomationElement window, string label, CancellationToken token)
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

    internal static async Task SelectRadio(AutomationElement window, string id, CancellationToken token)
    {
        var radio = await Control(window, id, token);
        ((SelectionItemPattern)radio.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    }

    internal static Task<AutomationElement> MainWindow(Process app, CancellationToken token) => Until(() =>
    {
        if (app.HasExited)
            throw new InvalidOperationException($"Desktop exited during startup (exit {app.ExitCode}).");
        return FindWindow(app, AutomationElement.NameProperty, "DevWorkbench");
    }, "published WPF main window", token);

    internal static AutomationElement? FindWindow(Process app, AutomationProperty property, string value) =>
        AutomationElement.RootElement.FindFirst(TreeScope.Children, new AndCondition(
            new PropertyCondition(AutomationElement.ProcessIdProperty, app.Id), new PropertyCondition(property, value)));

    internal static async Task PickDirectory(Process app, AutomationElement window, string path, CancellationToken token)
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

    internal static async Task<AutomationElement> FindDialog(Process app, AutomationElement window, string title, CancellationToken token)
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

    internal static AutomationElement? FindNativeDialog(Process app, AutomationElement window, string title) =>
        FindWindow(app, AutomationElement.NameProperty, title) ?? window.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.NameProperty, title),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Window)));

    internal static async Task ReopenRecent(AutomationElement window, string path, CancellationToken token)
    {
        var workspace = await Control(window, "WorkspaceMenu", token);
        var recent = await OpenMenuChild(workspace, menu => menu.Current.AutomationId == "RecentMenu", "RecentMenu", token);
        var entry = await OpenMenuChild(recent, menu => menu.Current.Name == path
            || menu.Current.Name.StartsWith($"{path}（", StringComparison.Ordinal), $"recent workspace {path}", token);
        ((InvokePattern)entry.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    }

    internal static async Task<AutomationElement> OpenMenuChild(AutomationElement parent, Func<AutomationElement, bool> matches,
        string description, CancellationToken token)
    {
        var expansion = (ExpandCollapsePattern)parent.GetCurrentPattern(ExpandCollapsePattern.Pattern);
        try { parent.SetFocus(); } catch (InvalidOperationException) { }
        var menuItems = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem);
        try
        {
            return await Until(() =>
            {
                if (expansion.Current.ExpandCollapseState == ExpandCollapseState.Collapsed)
                    expansion.Expand();
                var child = parent.FindAll(TreeScope.Descendants, menuItems)
                    .Cast<AutomationElement>().FirstOrDefault(item => item.Current.IsEnabled && matches(item));
                if (child is not null) return child;
                var process = new PropertyCondition(AutomationElement.ProcessIdProperty, parent.Current.ProcessId);
                return AutomationElement.RootElement.FindAll(TreeScope.Children, process).Cast<AutomationElement>()
                    .SelectMany(popup => popup.FindAll(TreeScope.Descendants, menuItems).Cast<AutomationElement>())
                    .FirstOrDefault(item => item.Current.IsEnabled && matches(item));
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

    internal static async Task InvokeMenu(AutomationElement window, string parentId, string id, CancellationToken token)
    {
        var parent = await Control(window, parentId, token);
        var item = await OpenMenuChild(parent, menu => menu.Current.AutomationId == id, id, token);
        ((InvokePattern)item.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    }

    internal static async Task SelectItem(AutomationElement list, string text, CancellationToken token)
    {
        var item = await Until(() => list.FindAll(TreeScope.Descendants,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem))
            .Cast<AutomationElement>().FirstOrDefault(candidate => candidate.Current.Name == text
                || candidate.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, text)) is not null),
            $"list item {text}", token);
        ((SelectionItemPattern)item.GetCurrentPattern(SelectionItemPattern.Pattern)).Select();
    }

    internal static Task<AutomationElement> TreeItem(AutomationElement tree, string name, CancellationToken token) =>
        Until(() => tree.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TreeItem),
            new PropertyCondition(AutomationElement.NameProperty, name))), $"tree item {name}", token);

    internal static Task<AutomationElement> WaitValue(AutomationElement window, string id, string text, CancellationToken token) => Until(() =>
    {
        var control = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
        if (control?.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) != true)
            return null;
        var value = ((ValuePattern)pattern).Current.Value;
        return value.Contains(text, StringComparison.Ordinal) ? control : null;
    }, $"{id} contains {text}", token);

    internal static async Task CloseWindow(Process app, AutomationElement window, CancellationToken token)
    {
        ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern)).Close();
        await app.WaitForExitAsync(token);
        Require(app.ExitCode == 0, $"Desktop exited with code {app.ExitCode}.");
    }

    internal static Task<AutomationElement> WaitWindowBounds(AutomationElement window, System.Windows.Rect expected, CancellationToken token) =>
        Until(() =>
        {
            var bounds = window.Current.BoundingRectangle;
            const double tolerance = 2;
            return Math.Abs(bounds.Left - expected.Left) <= tolerance && Math.Abs(bounds.Top - expected.Top) <= tolerance
                && Math.Abs(bounds.Width - expected.Width) <= tolerance && Math.Abs(bounds.Height - expected.Height) <= tolerance
                ? window : null;
        }, $"window bounds {expected}", token);

    internal static Task<AutomationElement> WaitVisualState(AutomationElement window, WindowVisualState expected, CancellationToken token) =>
        Until(() => ((WindowPattern)window.GetCurrentPattern(WindowPattern.Pattern)).Current.WindowVisualState == expected
            ? window : null, $"window state {expected}", token);

    internal static Task<AutomationElement> Control(AutomationElement parent, string id, CancellationToken token) => Until(() =>
        parent.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id)), id, token);

    internal static async Task Invoke(AutomationElement parent, string id, CancellationToken token)
    {
        var button = await Until(() => parent.FindFirst(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.AutomationIdProperty, id),
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.IsEnabledProperty, true))), $"enabled button {id}", token);
        ((InvokePattern)button.GetCurrentPattern(InvokePattern.Pattern)).Invoke();
    }

    internal static Task<AutomationElement> WaitText(AutomationElement window, string id, string text, CancellationToken token,
        TimeSpan? timeout = null) => Until(() =>
    {
        var control = window.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.AutomationIdProperty, id));
        return control?.Current.Name == text ? control : null;
    }, $"{id} = {text}", token, timeout);

    internal static async Task WaitOperation(Process app, AutomationElement window, string expected, CancellationToken token, bool prefix = false)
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

    internal static async Task<T> Until<T>(Func<T?> read, string expectation, CancellationToken token,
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

    internal static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
