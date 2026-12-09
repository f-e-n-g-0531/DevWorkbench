using DevWorkbench.Core;

namespace DevWorkbench.TaskHost;

internal static class SnapshotValidation
{
    internal static void Validate(Wire.CreateSnapshot request)
    {
        if (request.Id == Guid.Empty || request.Length < 0 || request.Definition?.Repository is not { } repository)
            throw new ArgumentException("A snapshot ID, definition and non-negative body length are required.");

        var definition = request.Definition;
        if (definition.Files is null || !definition.Files.All(path => IsRelativePath(path, allowRoot: false))
            || definition.Files.Distinct(StringComparer.Ordinal).Count() != definition.Files.Count)
            throw new ArgumentException("File scope requires distinct, slash-separated repository-relative file paths.");

        switch (repository.Kind, definition.Comparison)
        {
            case (RepositoryKind.Git, GitComparison git):
                if (string.IsNullOrWhiteSpace(repository.Key) || !IsObjectId(git.TargetCommitId) || git.ParentNumber < 0)
                    throw new ArgumentException("A Git repository key, full target commit ID and valid parent number are required.");
                if (git.ParentNumber == 0 ? git.BaseCommitId is not null :
                    !IsObjectId(git.BaseCommitId) || git.BaseCommitId!.Length != git.TargetCommitId.Length)
                    throw new ArgumentException("Provide the full base commit ID, or use an empty base for Git parent number zero.");
                break;
            case (RepositoryKind.Svn, SvnComparison svn):
                if (!Guid.TryParseExact(repository.Key, "D", out var uuid) || uuid == Guid.Empty
                    || !ValidSvnEndpoint(svn.Base) || !ValidSvnEndpoint(svn.Target))
                    throw new ArgumentException("SVN requires a repository UUID, numeric revisions and repository-relative endpoint paths.");
                break;
            default:
                throw new ArgumentException("Repository and comparison kinds must match.");
        }
    }

    private static bool IsObjectId(string? value) =>
        value is { Length: 40 or 64 } && value.All(c => char.IsAsciiHexDigit(c));

    private static bool IsRelativePath(string? path, bool allowRoot)
    {
        if (path is null || path.Contains('\0') || path.Contains('\\')
            || (path.Length >= 2 && char.IsAsciiLetter(path[0]) && path[1] == ':'))
            return false;
        if (allowRoot && path.Length == 0)
            return true;
        return path.Split('/').All(segment => segment is not ("" or "." or ".."));
    }

    private static bool ValidSvnEndpoint(SvnEndpoint? endpoint) =>
        endpoint is { Revision: >= 0 } && IsRelativePath(endpoint.RepositoryRelativePath, allowRoot: true);
}
