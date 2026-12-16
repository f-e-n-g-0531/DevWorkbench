using System.IO;
using System.Security.Cryptography;
using System.Text;
using DevWorkbench.Core;

namespace DevWorkbench.Desktop;

internal sealed class RepositoryCredentials(HostProfile profile)
{
    internal RepositoryAuthentication? ReadAuthentication(VcsRepository repository) =>
        ReadAuthenticationFile(AuthenticationPath(repository), UiText.Get("项目"));

    internal RepositoryAuthentication? ReadDefaultAuthentication(RepositoryKind kind) =>
        ReadAuthenticationFile(DefaultAuthenticationPath(kind), UiText.Get("默认"));

    internal RepositoryAuthentication? ResolveAuthentication(VcsRepository repository) =>
        ReadAuthentication(repository) ?? ReadDefaultAuthentication(repository.Kind);

    internal void RememberAuthentication(VcsRepository repository, RepositoryAuthentication? authentication) =>
        WriteAuthenticationFile(AuthenticationPath(repository), authentication);

    internal void RememberDefaultAuthentication(RepositoryKind kind, RepositoryAuthentication? authentication) =>
        WriteAuthenticationFile(DefaultAuthenticationPath(kind), authentication);

    private static RepositoryAuthentication? ReadAuthenticationFile(string path, string scope) =>
        ProtectedSettings.Read<RepositoryAuthentication>(path, UiText.Format("无法读取{0}认证配置，请重新保存。", scope));

    private static void WriteAuthenticationFile(string path, RepositoryAuthentication? authentication)
    {
        if (authentication is null)
        {
            File.Delete(path);
            return;
        }
        try
        {
            ProtectedSettings.Write(path, authentication);
        }
        catch (CryptographicException error)
        {
            throw new InvalidDataException(UiText.Get("Windows 无法加密认证配置。"), error);
        }
    }

    private string AuthenticationPath(VcsRepository repository)
    {
        var path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository.Path));
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{repository.Kind}\n{path.ToUpperInvariant()}")));
        return Path.Combine(profile.DataRoot, $"desktop-repository-auth-{key}.dat");
    }

    private string DefaultAuthenticationPath(RepositoryKind kind) =>
        Path.Combine(profile.DataRoot, $"desktop-default-auth-{kind}.dat");
}
