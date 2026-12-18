using DevWorkbench.Core;
using DevWorkbench.Desktop;

internal static class FolderDisplayNameChecks
{
    internal static void Verify(string profilePath)
    {
        var first = new VcsRepository(@"C:\work\alpha\src\app", RepositoryKind.Git);
        var second = new VcsRepository(@"C:\work\beta\Src\App", RepositoryKind.Svn);
        var third = new VcsRepository(@"C:\work\gamma\tools\app", RepositoryKind.Git);
        var unique = new VcsRepository(@"C:\work\alpha\src\docs", RepositoryKind.Git);
        var drafts = new Dictionary<VcsRepository, string> { [first] = "draft" };

        VcsRepository.UpdateNames([first, second, third, unique]);
        if (first.Label != @"alpha\src\app · Git" || second.Label != @"beta\Src\App · SVN"
            || third.Name != @"tools\app" || unique.Name != "docs")
            throw new InvalidOperationException("Each project must show its shortest distinct folder suffix.");
        var rescanned = new VcsRepository(first.Path, first.Kind);
        if (first != rescanned || drafts.GetValueOrDefault(rescanned) != "draft" || drafts.GetValueOrDefault(first) != "draft")
            throw new InvalidOperationException("A display name change must preserve repository identity and drafts.");

        var sameFolder = new VcsRepository(first.Path + @"\", RepositoryKind.Svn);
        VcsRepository.UpdateNames([first, sameFolder]);
        if (first.Label != "app · Git" || sameFolder.Label != "app · SVN")
            throw new InvalidOperationException("A single folder should return to its short name for both VCS kinds.");

        var names = new FolderDisplayNames([@"C:\work\app\", @"D:\work\app", @"E:\"]);
        if (names[@"C:\work\app"] != @"C:\work\app" || names[@"D:\work\app"] != @"D:\work\app"
            || names[@"E:\"] != @"E:\" || names[@"C:\new\workspace"] != "workspace")
            throw new InvalidOperationException("Drive roots must stay visible when needed to distinguish workspaces.");

        var preferences = new RepositoryPreferences(new HostProfile(profilePath));
        var tools = new DiffToolPreferences(Context: 17, IgnoreWhitespace: true, ShowWhitespace: true, Wrap: true, FullContext: false, Focus: true);
        preferences.RememberDiffTools(tools);
        if (preferences.ReadDiffTools() != tools)
            throw new InvalidOperationException("Diff toolbar options must survive reopening the desktop.");
    }
}
