using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DevWorkbench.Core;

internal sealed record WindowsDirectory(string Path, string Identity)
{
    internal static WindowsDirectory Read(string path, bool requireListing = false)
    {
        if (!System.IO.Path.IsPathFullyQualified(path))
            throw new ArgumentException("A fully qualified Windows directory path is required.");

        var fullPath = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path));
        if (fullPath.StartsWith(@"\\.\", StringComparison.Ordinal))
            throw new ArgumentException("Use a directory path.");
        if (!fullPath.StartsWith(@"\\?\", StringComparison.Ordinal))
            fullPath = fullPath.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + fullPath[2..] : @"\\?\" + fullPath;

        const uint readAttributes = 0x80;
        const uint listDirectory = 1;
        const uint shareReadWriteDelete = 7;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000; // Open a directory handle.
        var access = requireListing ? readAttributes | listDirectory : readAttributes;
        using var handle = CreateFileW(fullPath, access, shareReadWriteDelete, IntPtr.Zero,
            openExisting, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
            throw DirectoryError(path);
        if (!GetFileInformationByHandle(handle, out var info))
            throw DirectoryError(path);
        if ((info.Attributes & 0x10) == 0)
            throw new ArgumentException("The selected path is a file. Select a directory.");

        var buffer = new StringBuilder(512);
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        if (length >= buffer.Capacity)
        {
            buffer.EnsureCapacity(checked((int)length + 1));
            length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
        }
        if (length == 0 || length >= buffer.Capacity)
            throw DirectoryError(path);

        var finalPath = buffer.ToString();
        if (finalPath.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            finalPath = @"\\" + finalPath[8..];
        else if (finalPath.StartsWith(@"\\?\", StringComparison.Ordinal) && finalPath.Length >= 7 && finalPath[5] == ':')
            finalPath = finalPath[4..];

        const int fileIdSize = 24;
        if (!GetFileInformationByHandleEx(handle, 18, out var id, fileIdSize))
            throw DirectoryError(path);
        // Include creation time to distinguish file-system ID reuse after removal.
        var identity = $"{id.Volume:x16}{id.Low:x16}{id.High:x16}{info.Created.High:x8}{info.Created.Low:x8}";
        return new(System.IO.Path.TrimEndingDirectorySeparator(finalPath), identity);
    }

    private static Exception DirectoryError(string path)
    {
        var error = Marshal.GetLastWin32Error();
        return error switch
        {
            2 or 3 or 267 => new DirectoryNotFoundException(path),
            5 => new UnauthorizedAccessException(path),
            _ => new IOException($"Cannot identify directory '{path}'.", new Win32Exception(error))
        };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime { public uint Low, High; }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInformation
    {
        public uint Attributes;
        public FileTime Created, Accessed, Written;
        public uint VolumeSerial, SizeHigh, SizeLow, LinkCount, FileIndexHigh, FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileId { public ulong Volume, Low, High; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileId id, uint size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder path, uint capacity, uint flags);
}

public sealed class HostProfile
{
    public string DataRoot { get; }
    public string PipeName { get; }
    internal string UserSid { get; }

    public HostProfile(string? dataRoot = null)
    {
        dataRoot ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DevWorkbench");
        if (!Path.IsPathFullyQualified(dataRoot))
            throw new ArgumentException("A fully qualified data directory is required.", nameof(dataRoot));

        Directory.CreateDirectory(dataRoot);
        var directory = WindowsDirectory.Read(dataRoot);
        if (directory.Path.StartsWith(@"\\", StringComparison.Ordinal))
            throw new ArgumentException("The task host requires a local data directory.", nameof(dataRoot));

        DataRoot = directory.Path;
        using var user = WindowsIdentity.GetCurrent();
        UserSid = user.User!.Value;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{UserSid}/{directory.Identity}"));
        PipeName = $"DevWorkbench.v{Wire.Version}.{Convert.ToHexString(hash)}";
    }
}
