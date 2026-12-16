using System.IO;
using System.Runtime.CompilerServices;
using DevWorkbench.Client;
using DevWorkbench.Core;

[assembly: InternalsVisibleTo("DevWorkbench.DesktopSecurityTests")]

namespace DevWorkbench.Desktop;

internal sealed class DesktopSession(HostProfile profile)
{
    internal TaskHostClient Client { get; } = new(profile);
    internal DesktopPreferences Preferences { get; } = new(profile);
    internal RepositoryPreferences Repositories { get; } = new(profile);
    internal RepositoryCredentials Credentials { get; } = new(profile);
    internal VcsOperationLog Operations { get; } = new(profile);
    internal AiSettingsStore AiSettings { get; } = new(profile);

    private static string HostExecutable => Path.Combine(AppContext.BaseDirectory, "host", "DevWorkbench.TaskHost.exe");

    internal Task<HostInfo> ConnectAsync(CancellationToken token) =>
        Client.ConnectOrStartAsync(HostExecutable, TimeSpan.FromSeconds(10), token);

    internal Task ShutdownHostAsync(CancellationToken token) =>
        Client.ShutdownInstalledHostAsync(HostExecutable, token);
}
