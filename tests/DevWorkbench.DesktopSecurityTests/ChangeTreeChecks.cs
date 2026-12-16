using DevWorkbench.Desktop;

internal static class ChangeTreeChecks
{
    internal static void Verify()
    {
        var modified = new VcsChange("src/a.cs", "M", ChangeArea.Working);
        var renamed = new VcsChange("src/core/new.cs", "R", ChangeArea.Working, "old.cs");
        var staged = new VcsChange("src/a.cs", "M", ChangeArea.Staged);
        var sibling = new VcsChange("src-other/b.cs", "M", ChangeArea.Working);
        var tree = new ChangeTree([modified, renamed, staged, sibling]);
        var collapsed = new HashSet<(string, bool)> { ("src/", false) };

        var rows = tree.Project("", collapsed);
        if (!rows.Working.OfType<VcsChange>().SequenceEqual([sibling])
            || !rows.Staged.OfType<VcsChange>().SequenceEqual([staged]))
            throw new InvalidOperationException("Folding a working folder changed another list.");

        var filtered = tree.Project("OLD.CS", collapsed);
        if (!filtered.Working.OfType<VcsChange>().SequenceEqual([renamed])
            || filtered.Working.OfType<ChangeFolder>().Count() != 2 || filtered.Staged.Length != 0)
            throw new InvalidOperationException("Rename search must reveal its parents and hide unrelated rows.");

        if (!tree.InFolders(["src", "src/core"], false).SequenceEqual([modified, renamed])
            || !tree.InFolders(["src"], true).SequenceEqual([staged]))
            throw new InvalidOperationException("Folder actions must use unique descendants from the correct snapshot.");
    }
}
