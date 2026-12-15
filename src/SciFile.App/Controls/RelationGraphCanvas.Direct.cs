using System.Windows;
using System.Windows.Media;
using SciFile.App.Rendering;

namespace SciFile.App.Controls;

internal partial class RelationGraphCanvas
{
    private GraphSwap? _swap;
    private readonly System.Windows.Threading.DispatcherTimer _surfaceResize = new()
        { Interval = TimeSpan.FromMilliseconds(100) };

    private void DelaySurfaceResize()
    {
        if (!DirectGraph || _swap is null && !_surfaceResize.IsEnabled) return;
        // Reattaching a suspended graph also raises SizeChanged. Reuse its surface
        // when it fits, or let the first visible draw allocate the correct size.
        if (_swap is { Visible: false } || !IsVisible) return;
        // During continuous resizing avoid starting a device and a worker for every pixel.
        // Use the regular canvas until the new client area has settled.
        _surfaceResize.Stop();
        _surfaceResize.Start();
        if (_swap != null) ReleaseGpu();
    }
    private readonly List<GraphSwap.Mark> _focusInk = [], _labelInk = [], _dragInk = [];
    internal bool DirectGraph { get; private set; }
    internal Func<bool>? CanShowGraph { get; set; }
    internal event Action? HardwareFailed;

    internal void SetHardwareAcceleration(bool enabled)
    {
        if (DirectGraph == enabled && GpuFallback is null) return;
        FinishDrag();
        _surfaceResize.Stop();
        ReleaseGpu();
        GpuFallback = null;
        DirectGraph = enabled;
        Redraw();
    }

    private void OnSwapFailed(GraphSwap swap, Exception error)
    {
        if (_swap != swap) return;
        FallBack(error);
        Redraw();
    }


    private void AddCircle(List<GraphSwap.Mark> list, Point center, double radius, Pen pen) =>
        AddInk(list, 0, pen.Brush, center, new Point(radius, 0), default, pen.Thickness);

    private void AddBox(List<GraphSwap.Mark> list, Rect rect, Brush brush, double radius) =>
        AddInk(list, 1, brush, rect.TopLeft, rect.BottomRight, default, radius);

    private void AddName(List<GraphSwap.Mark> list, long id, Point origin, FormattedText text, Brush brush,
        double size, bool bold = false)
    {
        if (_swap is null) return;
        var end = origin + new Vector(Math.Min(160, text.WidthIncludingTrailingWhitespace + 5), text.Height + 2);
        AddInk(list, bold ? 5 : 4, brush, origin, end, default, size, _nodes[id].Name);
    }

    private void AddInk(List<GraphSwap.Mark> list, int kind, Brush brush, Point a, Point b, Point c,
        double size = 0, string? text = null)
    {
        if (_swap is null || brush is not SolidColorBrush solid) return;
        var color = solid.Color;
        uint rgb = (uint)(color.R << 16 | color.G << 8 | color.B);
        list.Add(new(new((float)a.X, (float)a.Y, (float)b.X, (float)b.Y, (float)c.X, (float)c.Y,
            (float)size, rgb, (float)(solid.Opacity * color.A / 255), kind), text));
    }
}
