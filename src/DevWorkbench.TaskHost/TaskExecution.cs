using DevWorkbench.Core;

namespace DevWorkbench.TaskHost;

public interface IWorkTaskHandler
{
    string Kind { get; }
    Task RunAsync(WorkTaskContext context, CancellationToken cancellationToken);
}

public sealed record WorkTaskSnapshot(DiffSnapshotRecord Metadata, Stream Body);

public sealed class WorkTaskContext
{
    private readonly StateStore state;
    private readonly FileStore files;

    internal WorkTaskContext(StateStore state, FileStore files,
        WorkTaskRecord task, WorkspaceRecord workspace, WorkTaskSnapshot? snapshot)
    {
        this.state = state;
        this.files = files;
        Task = task;
        Workspace = workspace;
        Snapshot = snapshot;
    }

    public WorkTaskRecord Task { get; }
    public WorkspaceRecord Workspace { get; }
    public WorkTaskSnapshot? Snapshot { get; }

    public void ReportProgress(int percent, string? message = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(percent, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(percent, 100);
        if (message?.Length > 512)
            throw new ArgumentException("The progress message exceeds 512 characters.", nameof(message));
        state.ReportProgress(Task.Id, percent, message);
    }

    public Task<EvidenceRecord> PublishEvidenceAsync(string kind, string name, Stream content,
        CancellationToken cancellationToken = default) =>
        files.AddEvidenceAsync(Task.Id, kind, name, content, cancellationToken);
}
