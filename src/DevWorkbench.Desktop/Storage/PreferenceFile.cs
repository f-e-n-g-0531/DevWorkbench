using System.IO;

namespace DevWorkbench.Desktop;

internal static class PreferenceFile
{
    internal static string? Read(string path)
    {
        try
        {
            return File.ReadAllText(path).Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static void Write(string path, string value)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $"desktop-selection-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temporary, value);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }
}
