using System.IO;
using System.Windows;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            if (e.Args is ["--apply-update", var install, var update, var desktopId, var profile]
                && Guid.TryParseExact(update, "N", out var updateId) && int.TryParse(desktopId, out var pid))
            {
                Shutdown(await new DesktopUpdateInstaller(install, updateId).ApplyAsync(pid, profile));
                return;
            }

            var dataRoot = e.Args switch
            {
                [] => null,
                ["--data-root", var path] => path,
                _ => throw new ArgumentException("用法：DevWorkbench.exe [--data-root <本地绝对路径>]")
            };
            MainWindow = new MainWindow(new DesktopSession(new HostProfile(dataRoot)));
            MainWindow.Show();
            DesktopUpdateInstaller.CleanWorkerAfterRestart();
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(error.Message, "DevWorkbench 无法启动", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
