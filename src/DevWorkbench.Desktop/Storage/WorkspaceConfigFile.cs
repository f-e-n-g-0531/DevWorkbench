using System.IO;
using System.Text.Json;

namespace DevWorkbench.Desktop;

internal static class WorkspaceConfigFile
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
