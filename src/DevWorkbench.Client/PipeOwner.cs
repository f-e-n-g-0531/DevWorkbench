using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace DevWorkbench.Client;

internal static class PipeOwner
{
    internal static void Verify(NamedPipeClientStream pipe, string expectedSid)
    {
        // The token's default owner may be Administrators when elevated. Authenticate its user SID.
        var result = GetSecurityInfo(pipe.SafePipeHandle, 6, 1, out var owner, IntPtr.Zero, IntPtr.Zero,
            IntPtr.Zero, out var descriptor);
        if (result != 0)
            throw new UnauthorizedAccessException("Cannot verify the task host pipe owner.", new Win32Exception((int)result));

        try
        {
            if (owner == IntPtr.Zero || new SecurityIdentifier(owner).Value != expectedSid)
                throw new UnauthorizedAccessException("The task host pipe belongs to another Windows user.");
        }
        finally
        {
            LocalFree(descriptor);
        }
    }

    [DllImport("advapi32.dll", ExactSpelling = true)]
    private static extern uint GetSecurityInfo(SafePipeHandle handle, int objectType, uint securityInfo,
        out IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl, out IntPtr descriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
