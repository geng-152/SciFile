using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace SciFile.App.Dialogs;

internal static class DialogPlacement
{
    public static void KeepInWorkArea(Window window)
    {
        var handle = new WindowInteropHelper(window).Handle;
        var monitor = MonitorFromWindow(window.Owner is { IsVisible: true } owner
            ? new WindowInteropHelper(owner).Handle : handle, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (handle == IntPtr.Zero || monitor == IntPtr.Zero || !GetMonitorInfo(monitor, ref info) ||
            !GetWindowRect(handle, out var rect)) return;

        var dpi = VisualTreeHelper.GetDpi(window);
        double workWidth = (info.Work.Right - info.Work.Left) / dpi.DpiScaleX;
        double workHeight = (info.Work.Bottom - info.Work.Top) / dpi.DpiScaleY;
        window.MinWidth = Math.Min(window.MinWidth, workWidth);
        window.MinHeight = Math.Min(window.MinHeight, workHeight);
        window.MaxWidth = Math.Min(window.MaxWidth, workWidth);
        window.MaxHeight = Math.Min(window.MaxHeight, workHeight);
        int left = Math.Clamp(rect.Left, info.Work.Left, Math.Max(info.Work.Left, info.Work.Right - (rect.Right - rect.Left)));
        int top = Math.Clamp(rect.Top, info.Work.Top, Math.Max(info.Work.Top, info.Work.Bottom - (rect.Bottom - rect.Top)));
        if (left != rect.Left || top != rect.Top)
            SetWindowPos(handle, IntPtr.Zero, left, top, 0, 0, 0x0015); // No size, no z-order, no activation.
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public NativeRect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
