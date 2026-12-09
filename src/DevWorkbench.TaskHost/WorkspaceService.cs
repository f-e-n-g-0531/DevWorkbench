using DevWorkbench.Core;

namespace DevWorkbench.TaskHost;

internal sealed class WorkspaceService(StateStore store)
{
    internal WorkspaceRecord Open(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length > 4096)
            throw new ArgumentException("A workspace directory path of up to 4096 characters is required.");
        try
        {
            var directory = WindowsDirectory.Read(path, requireListing: true);
            if (directory.Path.Length > 4096)
                throw new ArgumentException("The resolved workspace path exceeds 4096 characters.");
            return store.OpenWorkspace(directory).ToRecord(WorkspaceAvailability.Available);
        }
        catch (DirectoryNotFoundException)
        {
            throw new HostRequestException("workspace_missing", "The workspace directory is missing.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new HostRequestException("workspace_inaccessible", error.Message);
        }
    }

    internal WorkspaceRecord? Reopen(Guid id)
    {
        var row = store.GetWorkspace(id);
        if (row is null)
            return null;
        var availability = Inspect(row, out var directory);
        if (availability == WorkspaceAvailability.Available)
            return store.OpenWorkspace(directory!).ToRecord(availability);
        return row.ToRecord(availability);
    }

    internal WorkspaceRecord[] Recent() => store.RecentWorkspaces()
        .Select(row => row.ToRecord(Inspect(row, out _))).ToArray();

    internal WorkspaceRecord? Inspect(Guid id) => store.GetWorkspace(id) is { } row
        ? row.ToRecord(Inspect(row, out _))
        : null;

    private static WorkspaceAvailability Inspect(StateStore.WorkspaceRow workspace, out WindowsDirectory? directory)
    {
        directory = null;
        try
        {
            directory = WindowsDirectory.Read(workspace.Path, requireListing: true);
            return directory.Identity == workspace.Identity
                ? WorkspaceAvailability.Available
                : WorkspaceAvailability.Replaced;
        }
        catch (DirectoryNotFoundException)
        {
            return WorkspaceAvailability.Missing;
        }
        catch (ArgumentException)
        {
            return WorkspaceAvailability.Replaced;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return WorkspaceAvailability.Inaccessible;
        }
    }
}
