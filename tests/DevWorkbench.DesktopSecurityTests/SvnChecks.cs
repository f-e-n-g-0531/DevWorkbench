using System.Diagnostics;
using System.IO;
using DevWorkbench.Core;
using DevWorkbench.Desktop;

internal static class SvnChecks
{
    internal static async Task TestAsync(string root)
    {
        Directory.CreateDirectory(root);
        var repository = new VcsRepository(root, RepositoryKind.Svn);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var token = timeout.Token;
        var start = new ProcessStartInfo("svnadmin") { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("create");
        start.ArgumentList.Add(root + "-repo");
        using var admin = Process.Start(start)!;
        await admin.WaitForExitAsync(token);
        if (admin.ExitCode != 0) throw new InvalidOperationException("svnadmin failed.");
        Task<string> Svn(params string[] args) => RepositoryCommand.CheckedAsync(repository, token, args);
        await Svn("checkout", new Uri(root + "-repo").AbsoluteUri, ".");
        Directory.CreateDirectory(Path.Combine(root, "folder"));
        File.WriteAllText(Path.Combine(root, "lost"), "ok");
        await Svn("add", "folder", "lost");
        await Svn("commit", "-m", "base");
        await Svn("propset", "demo", "test", "folder");
        File.Delete(Path.Combine(root, "lost"));
        var changes = (await VcsReader.WorkingAsync(repository, token)).Changes;
        var missing = changes.Single(file => file.Path == "lost");
        if (RepositoryCommit.CanCommitSvnFile(missing) || !changes.Single(file => file.Path == "folder").IsDirectory)
            throw new InvalidOperationException("Incorrect node kind or missing status.");
        try
        {
            await RepositoryCommit.CommitAsync(repository, null, [missing], "no changes", token);
            throw new InvalidOperationException("Accepted a missing file.");
        }
        catch (InvalidDataException) { }
        await Svn("revert", "lost", "folder");
        await Svn("delete", "folder");
        var removed = (await VcsReader.WorkingAsync(repository, token)).Changes.Single();
        if (!removed.IsDirectory || !RepositoryCommit.CanCommitSvnFile(removed))
            throw new InvalidOperationException("Deleted directory lost its kind.");
        await Svn("revert", "folder");
        var location = await SvnOperations.SvnLocationAsync(repository, token);
        try
        {
            await SvnOperations.ReverseSvnRevisionAsync(repository, "1", location with { Url = location.Url + "/wrong" }, false, token);
            throw new InvalidOperationException("Merge accepted a stale URL.");
        }
        catch (InvalidDataException) { }
        // SVN reads --targets using the Windows ANSI code page.
        var encoding = RepositoryCommand.NativeEncoding;
        var prefix = new[] { "项", "é", "file" }.First(value => encoding.GetString(encoding.GetBytes(value)) == value);
        for (var i = 0; i < 400; i++)
            File.WriteAllText(Path.Combine(root, $"{prefix}-{i:D4}-" + new string('x', 65)), "new");
        var unversioned = (await VcsReader.WorkingAsync(repository, token)).Changes;
        await RepositoryCommit.StageAsync(repository, unversioned, false, token);
        var added = (await VcsReader.WorkingAsync(repository, token)).Changes;
        if (added.Length != 400 || added.Any(file => file.Status != "A"))
            throw new InvalidOperationException("Incomplete SVN add.");
        await RepositoryCommit.CommitAsync(repository, null, added, "large selection", token);
        if ((await VcsReader.WorkingAsync(repository, token)).Changes.Length != 0)
            throw new InvalidOperationException("Incomplete SVN commit.");
        Console.WriteLine($"PASS: missing SVN file, directory kind, stale merge, large add and commit on CP{encoding.CodePage}");
    }
}
