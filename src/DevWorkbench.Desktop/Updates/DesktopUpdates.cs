using System.IO;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace DevWorkbench.Desktop;

internal enum UpdateChannel { Release, Preview }

internal sealed record DesktopVersion(Version Number, int? Preview) : IComparable<DesktopVersion>
{
    public UpdateChannel Channel => Preview is null ? UpdateChannel.Release : UpdateChannel.Preview;

    public int CompareTo(DesktopVersion? other)
    {
        if (other is null)
            return 1;
        var number = Number.CompareTo(other.Number);
        if (number != 0)
            return number;
        if (Preview == other.Preview)
            return 0;
        if (Preview is null)
            return 1;
        return other.Preview is null ? -1 : Preview.Value.CompareTo(other.Preview.Value);
    }

    public override string ToString() => Preview is { } preview
        ? $"{Number.ToString(3)}-preview.{preview.ToString(CultureInfo.InvariantCulture)}"
        : Number.ToString(3);

    internal static DesktopVersion? Parse(string text)
    {
        var parts = text.Split("-preview.", 2, StringSplitOptions.None);
        if (!Version.TryParse(parts[0], out var number) || number.Build < 0 || number.Revision >= 0)
            return null;
        int? preview = null;
        if (parts.Length == 2)
        {
            if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) || sequence < 1)
                return null;
            preview = sequence;
        }
        var result = new DesktopVersion(number, preview);
        return result.ToString() == text ? result : null;
    }
}

internal sealed record DesktopRelease(DesktopVersion Version, Uri Page)
{
    public string Tag => $"v{Version}";
    public string PackageName => $"DevWorkbench-{Tag}-{DesktopUpdates.PackageRuntimeIdentifier}.zip";
}

internal static class DesktopUpdates
{
    private const string Project = "https://github.com/f-e-n-g-0531/DevWorkbench";
    internal static readonly Uri ReleasesPage = new($"{Project}/releases");
    internal static DesktopVersion CurrentVersion { get; } = ReadCurrentVersion();
    private static readonly Uri LatestRelease = new($"{Project}/releases/latest");
    private static readonly Uri ReleasesFeed = new($"{Project}/releases.atom");
    private static readonly HttpClient ReleaseClient = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    private static readonly HttpClient DownloadClient = new(new HttpClientHandler { UseCookies = false });

    internal static string? PackageRuntimeIdentifier { get; } = RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X86 => "win-x86",
        Architecture.X64 => "win-x64",
        _ => null
    };

    internal static async Task<DesktopRelease?> CheckAsync(UpdateChannel channel, CancellationToken token)
    {
        var release = channel == UpdateChannel.Preview ? await CheckPreviewAsync(token) : await CheckReleaseAsync(token);
        if (release is null || release.Version.CompareTo(CurrentVersion) <= 0)
            return release;
        if (PackageRuntimeIdentifier is null)
            return null;

        using var response = await DownloadClient.GetAsync(ManifestUrl(release), token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        var manifest = await response.Content.ReadAsStringAsync(token);
        return FindChecksum(manifest, release.PackageName) is null ? null : release;
    }

    private static DesktopVersion ReadCurrentVersion()
    {
        var assembly = typeof(DesktopUpdates).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return DesktopVersion.Parse(informational?.Split('+', 2)[0] ?? "")
            ?? new(Version.Parse(assembly.GetName().Version!.ToString(3)), null);
    }

    private static async Task<DesktopRelease?> CheckReleaseAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Head, LatestRelease);
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await ReleaseClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        var status = (int)response.StatusCode;
        if (status is not (301 or 302 or 303 or 307 or 308))
            throw new HttpRequestException(UiText.Format("GitHub 返回 HTTP {0}。", status));
        if (response.Headers.Location is not { } location || !Uri.TryCreate(LatestRelease, location, out var page))
            throw new InvalidDataException(UiText.Get("GitHub 未返回发行地址。"));
        if (page == ReleasesPage)
            return null;
        var release = ParseReleasePage(page);
        return release?.Version.Channel == UpdateChannel.Release ? release
            : throw new InvalidDataException(UiText.Get("GitHub 返回了无法识别的正式发行地址。"));
    }

    private static async Task<DesktopRelease?> CheckPreviewAsync(CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesFeed);
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await DownloadClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        await using var content = await response.Content.ReadAsStreamAsync(token);
        using var xml = XmlReader.Create(content, new XmlReaderSettings { Async = true, MaxCharactersInDocument = 2_000_000 });
        var feed = await XDocument.LoadAsync(xml, LoadOptions.None, token);
        XNamespace atom = "http://www.w3.org/2005/Atom";
        if (feed.Root?.Name != atom + "feed")
            throw new InvalidDataException(UiText.Get("GitHub 返回了无法识别的发行列表。"));

        DesktopRelease? latest = null;
        foreach (var link in feed.Root.Elements(atom + "entry").Elements(atom + "link"))
        {
            if (link.Attribute("rel")?.Value != "alternate"
                || !Uri.TryCreate(link.Attribute("href")?.Value, UriKind.Absolute, out var page))
                continue;
            var release = ParseReleasePage(page);
            if (release?.Version.Channel == UpdateChannel.Preview && release.Version.CompareTo(latest?.Version) > 0)
                latest = release;
        }
        return latest;
    }

    private static DesktopRelease? ParseReleasePage(Uri page)
    {
        var prefix = $"{ReleasesPage.AbsolutePath}/tag/";
        if (page.Scheme != Uri.UriSchemeHttps || page.Host != ReleasesPage.Host || !page.IsDefaultPort
            || !page.AbsolutePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var tag = page.AbsolutePath[prefix.Length..];
        return tag.StartsWith('v') && DesktopVersion.Parse(tag[1..]) is { } version
            ? new DesktopRelease(version, new($"{Project}/releases/tag/{tag}")) : null;
    }

    internal static async Task DownloadAsync(DesktopRelease release, string destination, CancellationToken token)
    {
        var manifest = await DownloadClient.GetStringAsync(ManifestUrl(release), token);
        var checksum = FindChecksum(manifest, release.PackageName)
            ?? throw new InvalidDataException(UiText.Get("发布校验清单缺少此更新包的 SHA-256。"));
        var temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".DevWorkbench-{Guid.NewGuid():N}.tmp");
        try
        {
            using var response = await DownloadClient.GetAsync($"{DownloadBaseUrl(release)}/{release.PackageName}",
                HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 64 * 1024, useAsync: true))
                await response.Content.CopyToAsync(output, token);

            await using (var input = new FileStream(temporary, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 64 * 1024, useAsync: true))
            {
                var hash = await SHA256.HashDataAsync(input, token);
                if (!string.Equals(checksum, Convert.ToHexString(hash), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(UiText.Get("更新包的 SHA-256 校验失败。"));
            }

            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination);
        }
        finally
        {
            try
            {
                File.Delete(temporary);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.TraceWarning("Could not remove update download: {0}", error.Message);
            }
        }
    }

    private static string DownloadBaseUrl(DesktopRelease release) => $"{Project}/releases/download/{release.Tag}";

    private static string ManifestUrl(DesktopRelease release) => $"{DownloadBaseUrl(release)}/SHA256SUMS.txt";

    private static string? FindChecksum(string manifest, string package)
    {
        foreach (var line in manifest.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Trim().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts is [var checksum, var name] && name.TrimStart('*') == package
                && checksum.Length == 64 && checksum.All(Uri.IsHexDigit))
                return checksum;
        }
        return null;
    }
}
