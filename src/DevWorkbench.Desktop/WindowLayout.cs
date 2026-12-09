using System.Runtime.InteropServices;
using System.Windows;

namespace DevWorkbench.Desktop;

internal sealed record WindowLayout(double Left, double Top, double Width, double Height, bool Maximized)
{
    internal bool IsValid => double.IsFinite(Left) && double.IsFinite(Top) && double.IsFinite(Width) && double.IsFinite(Height)
        && Width > 0 && Height > 0;

    internal static Rect CenterOnPrimaryDisplay(double width, double height, double minimumWidth, double minimumHeight)
    {
        var workArea = SystemParameters.WorkArea;
        width = Math.Max(minimumWidth, Math.Min(width, workArea.Width));
        height = Math.Max(minimumHeight, Math.Min(height, workArea.Height));
        return new Rect(workArea.Left + Math.Max(0, (workArea.Width - width) / 2),
            workArea.Top + Math.Max(0, (workArea.Height - height) / 2), width, height);
    }

    internal Rect FitToDisplay(double minimumWidth, double minimumHeight)
    {
        var bounds = new Rect(Left, Top, Math.Max(minimumWidth, Width), Math.Max(minimumHeight, Height));
        var scale = GetDpiForSystem() / 96.0;
        var nativeBounds = new NativeRect(ToPixels(bounds.Left), ToPixels(bounds.Top),
            ToPixels(bounds.Right), ToPixels(bounds.Bottom));
        const uint nearestMonitor = 2;
        var monitor = MonitorFromRect(in nativeBounds, nearestMonitor);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var workArea = monitor != IntPtr.Zero && GetMonitorInfoW(monitor, ref info)
            ? new Rect(info.WorkArea.Left / scale, info.WorkArea.Top / scale,
                (info.WorkArea.Right - info.WorkArea.Left) / scale, (info.WorkArea.Bottom - info.WorkArea.Top) / scale)
            : SystemParameters.WorkArea;
        var width = Math.Max(minimumWidth, Math.Min(bounds.Width, workArea.Width));
        var height = Math.Max(minimumHeight, Math.Min(bounds.Height, workArea.Height));
        return new Rect(
            Math.Clamp(bounds.Left, workArea.Left, Math.Max(workArea.Left, workArea.Right - width)),
            Math.Clamp(bounds.Top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - height)),
            width, height);

        int ToPixels(double position) => (int)Math.Clamp(Math.Round(position * scale), int.MinValue, int.MaxValue);
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(in NativeRect rect, uint flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativeRect(int Left, int Top, int Right, int Bottom);

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorArea;
        public NativeRect WorkArea;
        public uint Flags;
    }
}
