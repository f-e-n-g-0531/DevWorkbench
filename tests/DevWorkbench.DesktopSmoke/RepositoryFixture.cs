using System.Diagnostics;
using System.IO;
using System.Text;
using static DesktopAutomation;

internal static class RepositoryFixture
{
    internal static async Task CreateVcsFixture(string workspace, string root, string svnPath, CancellationToken token)
    {
        await RunTool("git", workspace, token, "init", "--initial-branch=smoke");
        await RunTool("git", workspace, token, "config", "user.name", "Desktop Smoke");
        await RunTool("git", workspace, token, "config", "user.email", "smoke@example.invalid");
        var gitFile = Path.Combine(workspace, "改动 @git.txt");
        await File.WriteAllTextAsync(gitFile, "git-baseline\n", token);
        await RunTool("git", workspace, token, "add", "--", Path.GetFileName(gitFile));
        await RunTool("git", workspace, token, "-c", "user.name=Desktop Smoke", "-c", "user.email=smoke@example.invalid",
            "commit", "-m", "Git initial");
        await File.WriteAllTextAsync(gitFile, "git-committed\n", token);
        await RunTool("git", workspace, token, "add", "--", Path.GetFileName(gitFile));
        await RunTool("git", workspace, token, "-c", "user.name=Desktop Smoke", "-c", "user.email=smoke@example.invalid",
            "commit", "-m", "Git update");
        await RunTool("git", workspace, token, "switch", "-c", "topic", "HEAD~1");
        await File.WriteAllTextAsync(Path.Combine(workspace, "topic.txt"), "topic-only\n", token);
        await RunTool("git", workspace, token, "add", "--", "topic.txt");
        await RunTool("git", workspace, token, "-c", "user.name=Desktop Smoke", "-c", "user.email=smoke@example.invalid",
            "commit", "-m", "Topic change");
        await RunTool("git", workspace, token, "update-ref", "refs/remotes/origin/topic", "HEAD");
        await RunTool("git", workspace, token, "update-ref", "refs/remotes/origin/release/2026/nested", "HEAD");
        await RunTool("git", workspace, token, "-c", "user.name=Desktop Smoke", "-c", "user.email=smoke@example.invalid",
            "tag", "-a", "release-smoke", "-m", "Test tag");
        await RunTool("git", workspace, token, "switch", "smoke");
        await RunTool("git", workspace, token, "-c", "user.name=Desktop Smoke", "-c", "user.email=smoke@example.invalid",
            "merge", "--no-ff", "-m", "Merge topic", "-m", "Full merge message.", "topic");
        await File.WriteAllTextAsync(gitFile, "git-staged\n", token);
        await RunTool("git", workspace, token, "add", "--", Path.GetFileName(gitFile));
        await File.WriteAllTextAsync(gitFile, "git-uncommitted\n", token);
        await File.WriteAllTextAsync(Path.Combine(workspace, ".git", "info", "exclude"), "/svn-working/\n/deep/\n", token);
        await File.WriteAllTextAsync(Path.Combine(workspace, "untracked.txt"), "new-content\n", token);

        var server = Path.Combine(root, "svn-server");
        await RunTool("svnadmin", root, token, "create", server);
        var working = Path.Combine(workspace, "svn-working");
        await RunTool("svn", root, token, "checkout", new Uri(server).AbsoluteUri, working);
        var svnFile = Path.Combine(working, svnPath);
        Directory.CreateDirectory(Path.GetDirectoryName(svnFile)!);
        var svnEncoding = Encoding.GetEncoding(936);
        await File.WriteAllTextAsync(svnFile, "svn-baseline\n旧版雾效参数\n", svnEncoding, token);
        await RunTool("svn", working, token, "add", "--parents", $"{svnPath}@");
        await RunTool("svn", working, token, "propset", "svn:mime-type", "text/plain", $"{svnPath}@");
        await RunTool("svn", working, token, "commit", "-m", "SVN initial");
        await File.WriteAllTextAsync(svnFile, "svn-committed\n新版雾效参数\n", svnEncoding, token);
        await RunTool("svn", working, token, "commit", "-m", "SVN update");
        await File.WriteAllTextAsync(svnFile, "svn-uncommitted\n工作区雾效参数\n", svnEncoding, token);
        Directory.CreateDirectory(Path.Combine(workspace, "deep", "too deep", ".git"));
    }

    internal static async Task<string> RunTool(string executable, string directory, CancellationToken token, params string[] arguments)
    {
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {executable}.");
        var error = process.StandardError.ReadToEndAsync(token);
        var output = process.StandardOutput.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        Require(process.ExitCode == 0, $"{executable} {string.Join(" ", arguments)} failed: {await error}");
        return await output;
    }
}
