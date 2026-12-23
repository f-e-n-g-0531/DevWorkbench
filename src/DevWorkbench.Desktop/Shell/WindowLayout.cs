using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Windows;

namespace DevWorkbench.Desktop;

internal sealed record WindowMonitor(
    [property: JsonRequired] string DeviceName,
    [property: JsonRequired] string? DevicePath,
    [property: JsonRequired] double OffsetX,
    [property: JsonRequired] double OffsetY)
{
    internal bool HasValidOffsets => double.IsFinite(OffsetX) && double.IsFinite(OffsetY);
}

internal sealed record WindowLayout(
    [property: JsonRequired] double Left,
    [property: JsonRequired] double Top,
    [property: JsonRequired] double Width,
    [property: JsonRequired] double Height,
    [property: JsonRequired] bool Maximized,
    WindowMonitor? Monitor = null)
{
    private const uint NearestMonitor = 2;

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
        var scale = GetDpiForSystem() / 96.0;
        var left = Left;
        var top = Top;
        Rect workArea;
        if (Monitor is { HasValidOffsets: true } saved)
        {
            workArea = FindSavedMonitor(saved)?.GetWorkArea(scale) ?? SystemParameters.WorkArea;
            left = workArea.Left + saved.OffsetX;
            top = workArea.Top + saved.OffsetY;
        }
        else
        {
            var bounds = new Rect(left, top, Math.Max(minimumWidth, Width), Math.Max(minimumHeight, Height));
            workArea = FindNearestMonitor(bounds, scale)?.GetWorkArea(scale) ?? SystemParameters.WorkArea;
        }

        var width = Math.Max(minimumWidth, Math.Min(Width, workArea.Width));
        var height = Math.Max(minimumHeight, Math.Min(Height, workArea.Height));
        return new Rect(
            Math.Clamp(left, workArea.Left, Math.Max(workArea.Left, workArea.Right - width)),
            Math.Clamp(top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - height)),
            width, height);
    }

    internal static WindowLayout Capture(Rect bounds, bool maximized, IntPtr window)
    {
        var layout = new WindowLayout(bounds.Left, bounds.Top, bounds.Width, bounds.Height, maximized);
        if (!layout.IsValid)
            return layout;

        var scale = GetDpiForSystem() / 96.0;
        var normalDisplay = FindNearestMonitor(bounds, scale);
        // Windows uses the pre-minimize rectangle when the window is minimized.
        var display = ReadMonitor(MonitorFromWindow(window, NearestMonitor)) ?? normalDisplay;
        if (display is not { } current)
            return layout;

        var workArea = (normalDisplay ?? current).GetWorkArea(scale);
        var monitor = new WindowMonitor(current.DeviceName, GetMonitorDevicePath(current.DeviceName),
            bounds.Left - workArea.Left, bounds.Top - workArea.Top);
        return layout with { Monitor = monitor };
    }

    private static MonitorInfo? FindSavedMonitor(WindowMonitor saved)
    {
        MonitorInfo? found = null;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            if (ReadMonitor(monitor) is not { } display)
                return true;

            // The GDI name can change when Windows reorders monitors.
            var matches = saved.DevicePath is { Length: > 0 } path
                ? string.Equals(path, GetMonitorDevicePath(display.DeviceName), StringComparison.OrdinalIgnoreCase)
                : string.Equals(saved.DeviceName, display.DeviceName, StringComparison.OrdinalIgnoreCase);
            if (!matches)
                return true;

            found = display;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private static MonitorInfo? FindNearestMonitor(Rect bounds, double scale)
    {
        var nativeBounds = new NativeRect(ToPixels(bounds.Left), ToPixels(bounds.Top),
            ToPixels(bounds.Right), ToPixels(bounds.Bottom));
        return ReadMonitor(MonitorFromRect(in nativeBounds, NearestMonitor));
        int ToPixels(double position) => (int)Math.Clamp(Math.Round(position * scale), int.MinValue, int.MaxValue);
    }

    private static MonitorInfo? ReadMonitor(IntPtr monitor)
    {
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        return monitor != IntPtr.Zero && GetMonitorInfoW(monitor, ref info) ? info : null;
    }

    private static string? GetMonitorDevicePath(string deviceName)
    {
        const uint getDeviceInterfaceName = 1;
        const uint activeMonitor = 1;
        for (uint index = 0; ; index++)
        {
            var device = new DisplayDevice { Size = Marshal.SizeOf<DisplayDevice>() };
            if (!EnumDisplayDevicesW(deviceName, index, ref device, getDeviceInterfaceName))
                return null;
            if ((device.StateFlags & activeMonitor) != 0 && !string.IsNullOrWhiteSpace(device.DeviceId))
                return device.DeviceId;
        }
    }

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromRect(in NativeRect rect, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool MonitorCallback(IntPtr monitor, IntPtr context, IntPtr bounds, IntPtr data);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayMonitors(IntPtr context, IntPtr clip, MonitorCallback callback, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevicesW(string deviceName, uint index, ref DisplayDevice device, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativeRect(int Left, int Top, int Right, int Bottom);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect MonitorArea;
        public NativeRect WorkArea;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;

        internal readonly Rect GetWorkArea(double scale) => new(WorkArea.Left / scale, WorkArea.Top / scale,
            (WorkArea.Right - WorkArea.Left) / scale, (WorkArea.Bottom - WorkArea.Top) / scale);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }
}
