using System.IO;

namespace DevWorkbench.Desktop;

internal static class WindowsFileName
{
    internal static bool IsValid(string name)
    {
        if (name.Length == 0 || name.EndsWith('.') || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            return false;

        var stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$")
            return false;
        return stem.Length != 4 || stem[..3] is not ("COM" or "LPT") || !"123456789¹²³".Contains(stem[3]);
    }
}
