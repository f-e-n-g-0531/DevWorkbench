using System.IO;
using System.Text.Json;

namespace DevWorkbench.Desktop;

internal sealed record CodeReportFilters
{
    public bool Enabled { get; init; } = true;
    public string[] Extensions { get; init; } =
        "png jpg jpeg gif webp bmp ico tga dds ktx ktx2 psd tif tiff exr hdr wav mp3 ogg flac aac m4a mp4 mov webm avi fbx gltf glb dae c3 c3_model ska sea mtl material particle zip 7z rar gz tgz tar dll exe lib obj pdb map so dylib a o class jar wasm".Split(' ');
    public string[] Directories { get; init; } = ["Test"];

    internal static CodeReportFilters Parse(bool enabled, string extensions, string directories)
    {
        var suffixes = extensions.Split(new char[] { ' ', '\t', '\r', '\n', ',', ';', '，', '；' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.StartsWith("*.") ? item[2..] : item.TrimStart('.'))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var folders = directories.Split(new char[] { '\r', '\n', ',', ';', '，', '；' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(item => item.Replace('\\', '/').TrimEnd('/'))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (suffixes.Any(item => item.Length == 0 || item.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new InvalidDataException(UiText.Get("文件后缀无效，请检查输入。"));
        if (folders.Any(folder => folder.Split('/').Any(part => part is "" or "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)))
            throw new InvalidDataException(UiText.Get("请填写目录名或项目相对路径。"));
        return new() { Enabled = enabled, Extensions = suffixes, Directories = folders };
    }

    internal bool Excludes(string path, bool directory)
    {
        if (!Enabled) return false;
        path = path.Replace('\\', '/').TrimEnd('/');
        var end = directory ? path.Length : path.LastIndexOf('/');
        if (!directory)
        {
            for (var dot = path.IndexOf('.', end + 1); dot >= 0; dot = path.IndexOf('.', dot + 1))
                if (Extensions.Contains(path[(dot + 1)..], StringComparer.OrdinalIgnoreCase))
                    return true;
        }
        if (end <= 0) return false;
        var parent = path[..end];
        var names = parent.Split('/');
        return Directories.Any(folder => folder.Contains('/')
            ? parent.Equals(folder, StringComparison.OrdinalIgnoreCase) || parent.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)
            : names.Contains(folder, StringComparer.OrdinalIgnoreCase));
    }

    internal static string Location(string root) => Path.Combine(root, ".devworkbench", "code-report-filters.json");
    internal static string ReviewLocation(string root) => Path.Combine(root, ".devworkbench", "ai-review-filters.json");

    internal static CodeReportFilters Load(string root) => Read(Location(root));

    internal static CodeReportFilters Read(string file)
    {
        try
        {
            var settings = JsonSerializer.Deserialize<CodeReportFilters>(File.ReadAllText(file));
            if (settings is not { Extensions: not null, Directories: not null })
                throw new InvalidDataException(UiText.Get("过滤配置无效。"));
            return Parse(settings.Enabled, string.Join(',', settings.Extensions), string.Join('\n', settings.Directories));
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new();
        }
    }

    internal void Save(string root) => CodeReportConfig.Write(root, Location(root), this);
}

internal static class CodeReportConfig
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    internal static void Write<T>(string root, string file, T settings)
    {
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException(root);
        var folder = Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException(UiText.Get("无法保存到链接目录。"));
        var temp = Path.Combine(folder.FullName, Path.GetRandomFileName());
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(stream, settings, Options);
            File.Move(temp, file, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }
}
