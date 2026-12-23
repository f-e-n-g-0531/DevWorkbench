using System.IO;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal static class RepositorySetup
{
    internal static Task InitializeGitRepositoryAsync(string destination, CancellationToken token) =>
        RepositoryCommand.CheckedAsync(new VcsRepository(destination, RepositoryKind.Git), token, "init");

    internal static Task CloneGitRepositoryAsync(string destination, string source, string? privateKey, CancellationToken token) =>
        RepositoryCommand.CheckedAsync(new VcsRepository(Path.GetDirectoryName(destination)!, RepositoryKind.Git), token,
            ["clone", "--", source, destination], GitSshEnvironment(privateKey));

    internal static Task TestGitConnectionAsync(string parentFolder, string source, string? privateKey, CancellationToken token) =>
        RepositoryCommand.CheckedAsync(new VcsRepository(parentFolder, RepositoryKind.Git), token,
            ["ls-remote", "--", source, "HEAD"], GitSshEnvironment(privateKey));

    private static Dictionary<string, string>? GitSshEnvironment(string? privateKey) => privateKey is null ? null : new()
    {
        ["GIT_SSH_COMMAND"] = RepositoryCommand.GitSshCommand(privateKey),
        ["GIT_SSH_VARIANT"] = "ssh"
    };

    internal static Task<string> CheckoutSvnRepositoryAsync(string destination, string source,
        RepositoryAuthentication? authentication, CancellationToken token) =>
        RepositoryCommand.CheckedAsync(new VcsRepository(Path.GetDirectoryName(destination)!, RepositoryKind.Svn), token,
            ["checkout", "--ignore-externals", "--quiet", "--", source, destination], null, authentication);

    internal static async Task TestSvnConnectionAsync(string parentFolder, string source,
        RepositoryAuthentication? authentication, CancellationToken token)
    {
        var kind = await RepositoryCommand.CheckedAsync(new VcsRepository(parentFolder, RepositoryKind.Svn), token,
            ["info", "--show-item", "kind", "--", source], null, authentication);
        if (kind.Trim() != "dir")
            throw new InvalidDataException(UiText.Get("请选择 SVN 仓库中的目录。"));
    }
}
