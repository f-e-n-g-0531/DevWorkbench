using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class MainWindow
{
    private int _openInMenuVersion;

    private string? OpenInDirectory =>
        !_closed && !_switching && _workspace is { Availability: WorkspaceAvailability.Available } workspace
            ? (ReferenceEquals(Navigation.SelectedItem, VcsTab) ? Vcs.SelectedRepositoryPath : null) ?? workspace.Path
            : null;

    private async void LoadOpenInSolutions(object sender, RoutedEventArgs e)
    {
        var version = ++_openInMenuVersion;
        var solutionIndex = OpenInMenu.Items.IndexOf(OpenInSolutionDivider) + 1;
        while (OpenInMenu.Items.Count > solutionIndex)
            OpenInMenu.Items.RemoveAt(solutionIndex);
        OpenInSolutionDivider.Visibility = Visibility.Collapsed;

        if (OpenInDirectory is not { } directory)
            return;

        var solutions = await Task.Run(() => FindOpenInSolutions(directory));
        if (version != _openInMenuVersion || !OpenInMenu.IsSubmenuOpen || directory != OpenInDirectory)
            return;

        foreach (var solution in solutions)
        {
            var item = new MenuItem
            {
                Header = UiText.Format("在 Visual Studio 中打开「{0}」", Path.GetFileName(solution).Replace("_", "__")),
                Tag = solution,
                Icon = new WorkbenchIcon { Data = (Geometry)FindResource("IconVisualStudio") }
            };
            item.Click += OpenInVisualStudio;
            OpenInMenu.Items.Add(item);
        }
        if (solutions.Length > 0)
            OpenInSolutionDivider.Visibility = Visibility.Visible;
    }

    private static string[] FindOpenInSolutions(string directory)
    {
        try
        {
            return Directory.EnumerateFiles(directory, "*.sln*")
                .Where(file => Path.GetExtension(file).Equals(".sln", StringComparison.OrdinalIgnoreCase)
                    || Path.GetExtension(file).Equals(".slnx", StringComparison.OrdinalIgnoreCase))
                .OrderBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private bool HandleOpenInShortcut(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (Keyboard.Modifiers != (ModifierKeys.Control | ModifierKeys.Alt)
            || key is not (Key.T or Key.O) || OpenInDirectory is null)
            return false;

        e.Handled = true;
        if (!e.IsRepeat)
            OpenDirectory(terminal: key == Key.T);
        return true;
    }

    private void OpenInTerminal(object sender, RoutedEventArgs e) => OpenDirectory(terminal: true);
    private void OpenInExplorer(object sender, RoutedEventArgs e) => OpenDirectory(terminal: false);

    private void OpenDirectory(bool terminal)
    {
        if (OpenInDirectory is not { } directory)
            return;

        LaunchOpenIn(() =>
        {
            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException(UiText.Get("目录已不可用。"));
            if (!terminal)
                return new ProcessStartInfo(directory) { UseShellExecute = true };

            var powershell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var start = new ProcessStartInfo(powershell) { WorkingDirectory = directory };
            start.ArgumentList.Add("-NoLogo");
            return start;
        });
    }

    private void OpenInVisualStudio(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string solution } || OpenInDirectory is not { } directory
            || !string.Equals(Path.GetDirectoryName(solution), Path.TrimEndingDirectorySeparator(directory), StringComparison.OrdinalIgnoreCase))
            return;

        LaunchOpenIn(() =>
        {
            if (!File.Exists(solution))
                throw new FileNotFoundException(UiText.Get("解决方案文件已不存在。"));
            var launcher = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFilesX86),
                "Microsoft Shared", "MSEnv", "VSLauncher.exe");
            if (!File.Exists(launcher))
                throw new FileNotFoundException(UiText.Get("找不到 Visual Studio 启动器。"));

            var start = new ProcessStartInfo(launcher) { WorkingDirectory = directory };
            start.ArgumentList.Add(solution);
            return start;
        });
    }

    private void LaunchOpenIn(Func<ProcessStartInfo> createStartInfo)
    {
        try
        {
            using var process = Process.Start(createStartInfo());
            ShowNotice();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception)
        {
            ShowNotice(UiText.Format("无法打开。{0}", error.Message));
        }
    }
}
