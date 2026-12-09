using System.IO;
using System.Text.Json;
using DevWorkbench.Client;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class DesktopSession(HostProfile profile)
{
    internal TaskHostClient Client { get; } = new(profile);

    private string SelectionPath { get; } = Path.Combine(profile.DataRoot, "desktop-workspace-id.txt");
    private string WindowLayoutPath { get; } = Path.Combine(profile.DataRoot, "desktop-window-layout.json");
    private static readonly JsonSerializerOptions LayoutJson = new() { RespectRequiredConstructorParameters = true };

    internal WindowLayout? ReadWindowLayout()
    {
        try
        {
            return JsonSerializer.Deserialize<WindowLayout>(File.ReadAllText(WindowLayoutPath), LayoutJson);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    internal void RememberWindowLayout(WindowLayout layout) =>
        WritePreference(WindowLayoutPath, JsonSerializer.Serialize(layout, LayoutJson));

    internal Task<HostInfo> ConnectAsync(CancellationToken token)
    {
        var host = Path.Combine(AppContext.BaseDirectory, "host", "DevWorkbench.TaskHost.exe");
        return Client.ConnectOrStartAsync(host, TimeSpan.FromSeconds(10), token);
    }

    internal Guid? ReadSelection()
    {
        try
        {
            return Guid.TryParse(File.ReadAllText(SelectionPath), out var id) ? id : null;
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal void RememberSelection(Guid id)
        => WritePreference(SelectionPath, id.ToString("D"));

    private string RepositoryPath(Guid workspaceId) => Path.Combine(profile.DataRoot, $"desktop-repository-{workspaceId:N}.txt");

    internal string? ReadRepository(Guid workspaceId)
    {
        try
        {
            return File.ReadAllText(RepositoryPath(workspaceId));
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    internal void RememberRepository(Guid workspaceId, string key) =>
        WritePreference(RepositoryPath(workspaceId), key);

    private string GroupPath(Guid workspaceId) => Path.Combine(profile.DataRoot, $"desktop-workspace-group-{workspaceId:N}.txt");

    internal string ReadWorkspaceGroup(Guid workspaceId) =>
        File.Exists(GroupPath(workspaceId)) ? File.ReadAllText(GroupPath(workspaceId)) : "";

    internal void RememberWorkspaceGroup(Guid workspaceId, string group) => WritePreference(GroupPath(workspaceId), group);

    private void WritePreference(string path, string value)
    {
        var temporary = Path.Combine(profile.DataRoot, $"desktop-selection-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, value);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
