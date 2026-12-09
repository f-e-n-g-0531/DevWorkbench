using System.Text.Json.Serialization;

namespace DevWorkbench.Core;

public sealed record HostInfo(int ProtocolVersion, Guid InstanceId, IReadOnlyList<string> TaskKinds);
public enum WorkspaceAvailability { Available, Missing, Replaced, Inaccessible }
public sealed record WorkspaceRecord(Guid Id, string Path, DateTimeOffset LastOpenedUtc, WorkspaceAvailability Availability);

public enum WorkTaskStatus { Queued, Running, CancellationRequested, Cancelled, Succeeded, Failed, Interrupted }
public sealed record SubmitTaskRequest(Guid Id, Guid WorkspaceId, string Kind, Guid? SnapshotId = null, string? InputJson = null);
public sealed record WorkTaskRecord(
    Guid Id, Guid WorkspaceId, string Kind, Guid? SnapshotId, string? InputJson, WorkTaskStatus Status,
    int Progress, string? Message, string? Error, DateTimeOffset SubmittedUtc,
    DateTimeOffset? StartedUtc, DateTimeOffset? FinishedUtc, long Sequence)
{
    public bool ResultUnknown => Status == WorkTaskStatus.Interrupted;
    public bool IsTerminal => Status is WorkTaskStatus.Cancelled or WorkTaskStatus.Succeeded
        or WorkTaskStatus.Failed or WorkTaskStatus.Interrupted;
}

public enum RepositoryKind { Git, Svn }
public sealed record RepositoryIdentity(RepositoryKind Kind, string Key);

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(GitComparison), "git")]
[JsonDerivedType(typeof(SvnComparison), "svn")]
public abstract record DiffComparison;

public sealed record GitComparison(string? BaseCommitId, string TargetCommitId, int? ParentNumber) : DiffComparison;
public sealed record SvnEndpoint(long Revision, string RepositoryRelativePath);
public sealed record SvnComparison(SvnEndpoint Base, SvnEndpoint Target) : DiffComparison;

public sealed record DiffSnapshotDefinition(RepositoryIdentity Repository, DiffComparison Comparison, IReadOnlyList<string> Files);
public sealed record DiffSnapshotRecord(Guid Id, DiffSnapshotDefinition Definition, string BodySha256, long BodyLength, DateTimeOffset CreatedUtc);

public sealed record EvidenceRecord(
    Guid Id, Guid TaskId, string Kind, string Name, string Sha256, long Length, DateTimeOffset CreatedUtc);

public enum FileIntegrity { Verified, Missing, HashMismatch, Unavailable }
public sealed record SnapshotReadResult(DiffSnapshotRecord Snapshot, FileIntegrity Integrity);
public sealed record EvidenceReadResult(EvidenceRecord Evidence, FileIntegrity Integrity);
