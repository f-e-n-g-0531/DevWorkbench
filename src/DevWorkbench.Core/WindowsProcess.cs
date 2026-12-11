using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace DevWorkbench.Core;

public static class WindowsProcess
{
    public static string ReadExecutablePath(Process process)
    {
        // Query the image path directly because a 32-bit process cannot enumerate 64-bit modules.
        const uint queryLimitedInformation = 0x1000;
        using var handle = OpenProcess(queryLimitedInformation, false, process.Id);
        if (handle.IsInvalid)
            throw new Win32Exception();

        var path = new StringBuilder(32768);
        var length = path.Capacity;
        if (!QueryFullProcessImageNameW(handle, 0, path, ref length))
            throw new Win32Exception();
        return path.ToString();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int id);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref int length);
}
