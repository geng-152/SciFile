using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace SciFile.App;

public partial class MainWindow
{
    private const uint DefaultFrameColor = uint.MaxValue;
    private const uint FrameRedrawFlags = 0x0001 | 0x0040 | 0x0400; // RDW_INVALIDATE | RDW_NOCHILDREN | RDW_FRAME

    private enum FrameColorAttribute
    {
        Border = 34,
        Caption = 35,
        Text = 36
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyNativeFramePalette();
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
        ApplyNativeFramePalette();
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        ApplyNativeFramePalette();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState != WindowState.Minimized) ApplyNativeFramePalette();
    }

    internal void ApplyNativeFramePalette()
    {
        IntPtr handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero) return;

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
        {
            SetColor(FrameColorAttribute.Caption, "App.Header.Background");
            SetColor(FrameColorAttribute.Text, IsActive ? "App.Button.Foreground" : "App.Text.Secondary");
            SetColor(FrameColorAttribute.Border, IsActive ? "App.Card.Border" : "App.Header.Background");
        }
        RedrawWindow(handle, IntPtr.Zero, IntPtr.Zero, FrameRedrawFlags);

        void SetColor(FrameColorAttribute attribute, string resource)
        {
            uint color = !SystemParameters.HighContrast && TryFindResource(resource) is SolidColorBrush brush
                ? ToColorRef(brush.Color)
                : DefaultFrameColor;
            DwmSetWindowAttribute(handle, attribute, in color, sizeof(uint));
        }
    }

    private static uint ToColorRef(Color color) => (uint)(color.R | color.G << 8 | color.B << 16);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr window, FrameColorAttribute attribute, in uint value, int size);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RedrawWindow(IntPtr window, IntPtr updateRect, IntPtr updateRegion, uint flags);

    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(IntPtr hwnd, out NativeRect rect);
}
