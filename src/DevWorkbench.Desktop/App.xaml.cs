using System.IO;
using System.Windows;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

public partial class App : Application
{
    private ResourceDictionary? _lightPalette;
    internal DesktopTheme CurrentTheme { get; private set; } = DesktopTheme.Dark;

    internal void SetTheme(DesktopTheme theme)
    {
        if (theme == CurrentTheme)
            return;

        CurrentTheme = theme;
#pragma warning disable WPF0001
        ThemeMode = theme == DesktopTheme.Light ? ThemeMode.Light : ThemeMode.Dark;
#pragma warning restore WPF0001
        if (theme == DesktopTheme.Light)
        {
            _lightPalette ??= new ResourceDictionary { Source = new Uri("LightPalette.xaml", UriKind.Relative) };
            Resources.MergedDictionaries.Add(_lightPalette);
        }
        else if (_lightPalette is not null)
            Resources.MergedDictionaries.Remove(_lightPalette);
    }

    internal void OpenMainWindow(DesktopSession session, string language, int selectedModule = 0)
    {
        UiText.SetLanguage(language);
        MainWindow = new MainWindow(session, selectedModule);
        MainWindow.Show();
        ShutdownMode = ShutdownMode.OnMainWindowClose;
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            if (e.Args is ["--apply-update", var install, var update, var desktopId, var profile]
                && Guid.TryParseExact(update, "N", out var updateId) && int.TryParse(desktopId, out var pid))
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                Shutdown(await new DesktopUpdateInstaller(install, updateId).ApplyAsync(pid, profile));
                return;
            }

            var dataRoot = e.Args switch
            {
                [] => null,
                ["--data-root", var path] => path,
                _ => throw new ArgumentException(UiText.Get("用法：DevWorkbench.exe [--data-root <本地绝对路径>]"))
            };
            var session = new DesktopSession(new HostProfile(dataRoot));
            SetTheme(session.ReadTheme());
            OpenMainWindow(session, session.ReadLanguage());
            DesktopUpdateInstaller.CleanWorkerAfterRestart();
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            WorkbenchMessage.Show(error.Message, UiText.Get("DevWorkbench 无法启动"), MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}
