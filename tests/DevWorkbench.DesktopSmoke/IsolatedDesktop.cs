using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

internal static class IsolatedDesktop
{
    internal static int Run(string publish, string output, bool extended)
    {
        var desktopName = $"DevWorkbenchSmoke-{Guid.NewGuid():N}";
        var outputDirectory = Directory.CreateDirectory(Path.GetFullPath(output)).FullName;
        var log = Path.Combine(outputDirectory, $"{desktopName}.log");
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Unknown smoke test executable.");
        var mode = extended ? "--extended-worker" : "--desktop-worker";
        var command = new StringBuilder($"\"{executable}\" {mode} {desktopName} \"{log}\" " +
            $"\"{Path.Join(Path.GetFullPath(publish), ".")}\" \"{Path.Join(outputDirectory, ".")}\"");
        const uint desktopAccess = 0x01FF;
        var desktop = CreateDesktop(desktopName, IntPtr.Zero, IntPtr.Zero, 0, desktopAccess, IntPtr.Zero);
        if (desktop == IntPtr.Zero)
            throw new Win32Exception();
        try
        {
            var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = desktopName };
            const uint createNoWindow = 0x08000000;
            if (!CreateProcess(executable, command, IntPtr.Zero, IntPtr.Zero, false,
                createNoWindow, IntPtr.Zero, null, ref startup, out var launched))
                throw new Win32Exception();
            try
            {
                using var worker = Process.GetProcessById(launched.ProcessId);
                if (!worker.WaitForExit(165_000))
                {
                    worker.Kill(entireProcessTree: true);
                    worker.WaitForExit();
                    Console.Error.WriteLine($"Isolated desktop smoke timed out. Log: {log}");
                    return 1;
                }
                if (File.Exists(log))
                    Console.Write(File.ReadAllText(log));
                if (!GetExitCodeProcess(launched.Process, out var exitCode))
                    throw new Win32Exception();
                return exitCode;
            }
            finally
            {
                CloseHandle(launched.Thread);
                CloseHandle(launched.Process);
            }
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    internal static void Verify(string expected)
    {
        var name = new StringBuilder(256);
        const int nameInformation = 2;
        if (!GetUserObjectInformation(GetThreadDesktop(GetCurrentThreadId()), nameInformation, name, name.Capacity * 2, out _))
            throw new Win32Exception();
        if (!string.Equals(name.ToString(), expected, StringComparison.Ordinal))
            throw new InvalidOperationException($"Smoke worker started on '{name}' instead of '{expected}'.");
        Console.WriteLine($"Running GUI smoke on isolated desktop {name}.");
    }

    internal static void NotifyActivation(IntPtr window, bool active)
    {
        // WPF listens for application activation on a hidden window on the UI thread.
        const int activate = 0x0006, activateApp = 0x001c;
        var state = active ? new IntPtr(1) : IntPtr.Zero;
        var thread = GetWindowThreadProcessId(window, out _);
        if (thread == 0 || !EnumThreadWindows(thread, (handle, _) =>
                PostMessage(handle, activateApp, state, IntPtr.Zero), IntPtr.Zero)
            || !PostMessage(window, activate, state, IntPtr.Zero))
            throw new Win32Exception();
    }

    private delegate bool WindowCallback(IntPtr window, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumThreadWindows(uint thread, WindowCallback callback, IntPtr data);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal int Size;
        internal string? Reserved;
        internal string Desktop;
        internal string? Title;
        internal int X, Y, Width, Height, XCharacters, YCharacters, FillAttribute, Flags;
        internal short ShowWindow, ReservedSize;
        internal IntPtr ReservedBytes, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal IntPtr Process, Thread;
        internal int ProcessId, ThreadId;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateDesktop(string name, IntPtr device, IntPtr mode, uint flags, uint access, IntPtr security);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);
    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint threadId);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr window, int message, IntPtr parameter, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder data, int size, out int needed);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(IntPtr process, out int exitCode);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcess(string executable, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity,
        bool inheritHandles, uint flags, IntPtr environment, string? folder, ref StartupInfo startup, out ProcessInformation process);
}
