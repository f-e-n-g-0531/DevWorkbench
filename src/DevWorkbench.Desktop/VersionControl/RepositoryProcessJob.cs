using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DevWorkbench.Desktop;

// Git launchers can exit before their children. A Windows job keeps track of the
// descendants even after that happens. Leave successful external tools running.
internal static class RepositoryProcessJob
{
    internal static SafeFileHandle? Attach(Process process)
    {
        var job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
        if (!job.IsInvalid && AssignProcessToJobObject(job, process.SafeHandle))
            return job;

        // An enclosing job may prohibit nesting. The caller can still kill the tree.
        job.Dispose();
        return null;
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern SafeFileHandle CreateJobObjectW(IntPtr attributes, IntPtr name);

    [DllImport("kernel32.dll")]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, SafeProcessHandle process);

    [DllImport("kernel32.dll")]
    internal static extern bool TerminateJobObject(SafeFileHandle job, uint exitCode);
}
