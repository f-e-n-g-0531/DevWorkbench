using System.IO;
using DevWorkbench.Client;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class DesktopSession(HostProfile profile)
{
    internal TaskHostClient Client { get; } = new(profile);

    private string SelectionPath { get; } = Path.Combine(profile.DataRoot, "desktop-workspace-id.txt");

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
    {
        var temporary = Path.Combine(profile.DataRoot, $"desktop-selection-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, id.ToString("D"));
            File.Move(temporary, SelectionPath, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal async Task<FileIntegrity?> ExportEvidenceAsync(Guid id, string destination, CancellationToken token)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $"DevWorkbench-{Guid.NewGuid():N}.tmp");
        try
        {
            EvidenceReadResult? result;
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 64 * 1024, useAsync: true))
            {
                result = await Client.ReadEvidenceAsync(id, stream, token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            if (result?.Integrity == FileIntegrity.Verified)
                File.Move(temporary, destination, overwrite: true);
            return result?.Integrity;
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
