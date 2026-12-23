using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class AiReviewBatch(DiffFilters filters)
{
    private long _length;
    internal int Excluded { get; private set; }

    internal async Task<string> CollectAsync(VcsRepository repository, VcsChange[] files, DiffEncoding encoding,
        CancellationToken token, VcsCommit? commit = null, string? parent = null, RevisionPair? comparison = null)
    {
        var included = files.Where(file => !filters.Excludes(file)).ToArray();
        Excluded += files.Length - included.Length;
        if (repository.Kind == RepositoryKind.Svn && commit is not null)
            included = included.Where(file => !file.IsDirectory).ToArray();
        if (included.Length == 0)
            return "";
        var text = await AiCodeReview.CollectAsync(repository, included, encoding, token, commit, parent, comparison);
        _length += text.Length + (commit?.Id.Length ?? 0) + 16;
        AiCodeReview.CheckCapacity(_length);
        return text;
    }
}
