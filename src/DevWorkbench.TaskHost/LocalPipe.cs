using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using DevWorkbench.Core;
using Microsoft.Win32.SafeHandles;

namespace DevWorkbench.TaskHost;

internal static class LocalPipe
{
    internal static NamedPipeServerStream Listen(HostProfile profile)
    {
        var securityDescriptor = $"O:{profile.UserSid}D:P(A;;GA;;;{profile.UserSid})";
        if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(securityDescriptor, 1, out var descriptor, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            var security = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = descriptor };
            const uint duplexOverlapped = 3 | 0x40000000;
            const uint rejectRemoteClients = 8;
            var handle = CreateNamedPipeW($@"\\.\pipe\{profile.PipeName}", duplexOverlapped, rejectRemoteClients,
                255, 65536, 65536, 0, ref security);
            if (handle.IsInvalid)
            {
                var error = Marshal.GetLastWin32Error();
                handle.Dispose();
                throw new Win32Exception(error);
            }

            try
            {
                return new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes { public int Length; public IntPtr Descriptor; public int Inherit; }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string sddl, uint revision, out IntPtr descriptor, IntPtr size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafePipeHandle CreateNamedPipeW(
        string name, uint openMode, uint pipeMode, uint instances, uint outBuffer, uint inBuffer,
        uint defaultTimeout, ref SecurityAttributes security);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
