using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SciFile.App.Presentation;
using SciFile.Core.Domain;

namespace SciFile.App.Controls;

internal partial class RelationGraphCanvas
{
    private readonly GraphHover _hover = new();
    private readonly Stopwatch _hoverClock = Stopwatch.StartNew();
    private readonly DispatcherTimer _dwell = new(DispatcherPriority.Input);
    private readonly Dictionary<long, double> _nodeWeights = [];
    private readonly Dictionary<RelationGraphEdgeLane, double> _edgeWeights = [];
    private readonly HashSet<long> _adjacent = [];
    private bool _fading;
    private double _lastFade;
    private DrawingGroup? _nodeLift;
    internal bool HoverIdle => !_hover.Pending && !_hover.Animating;

    private void UpdateHover(object? sender = null, EventArgs? args = null)
    {
        double now = _hoverClock.Elapsed.TotalMilliseconds;
        if (args is RenderingEventArgs && now - _lastFade < 6) return;
        _dwell.Stop();
        if (_hover.Tick(now))
        {
            _lastFade = now;
            RedrawHighlight();
            if (LabelBudget > 0 && _drag is null && RelationGraphCanvasGeometry.LabelAppearance(_viewport.Scale).Opacity > 0) RedrawLabels();
            if (UsingGpu && (!_dragTimer.IsEnabled || !_hover.Animating)) RefreshGpuHover();
        }
        if (_hover.Pending && !_hover.Animating)
        {
            _dwell.Interval = TimeSpan.FromMilliseconds(_hover.Wait(now));
            _dwell.Start();
        }
        if (_fading == _hover.Animating) return;
        _fading = _hover.Animating;
        if (_fading) CompositionTarget.Rendering += UpdateHover;
        else CompositionTarget.Rendering -= UpdateHover;
    }

    private void ExitHover(bool drag = false)
    {
        _hoverId = null;
        NodeHint.IsOpen = false;
        if (_projection?.CenterObjectId is not null)
        {
            RedrawHighlight();
            if (_swap is not null) RefreshGpuHover();
            return;
        }
        _hover.Exit(_hoverClock.Elapsed.TotalMilliseconds, drag);
        UpdateHover();
    }

    private void ResetHover()
    {
        _dwell.Stop();
        if (_fading) CompositionTarget.Rendering -= UpdateHover;
        _fading = false;
        _hover.Clear();
        _nodeWeights.Clear();
        _edgeWeights.Clear();
        _nodeLift = null;
        _scene.Opacity = 1;
        _highlight.RenderOpen().Close();
    }

    private void DrawGlobalFocus(DrawingContext drawing, Rect viewport)
    {
        double amount = _hover.Amount;
        if (amount <= 0) return;
        foreach (var (id, weight) in _hover.Weights)
        {
            var group = _adjacent;
            group.Clear();
            group.Add(id);
            foreach (var lane in _neighbors![id])
            {
                var edge = lane.Edge;
                group.Add(edge.FromObjectId == id ? edge.ToObjectId : edge.FromObjectId);
                if (!UsingGpu && _paintedEdges.Contains(lane))
                    _edgeWeights[lane] = _edgeWeights.GetValueOrDefault(lane) + weight;
            }
            foreach (long member in group)
                _nodeWeights[member] = _nodeWeights.GetValueOrDefault(member) + weight;
        }

        if (UsingGpu) return;
        double fade = RelationGraphCanvasGeometry.SmoothVisibility(_viewport.Scale, 0.08, 2);
        foreach (var group in _edgeWeights.GroupBy(pair => pair.Value))
        {
            double weight = Math.Min(1, group.Key);
            Pen ordinary = MakeEdgePen(LineBrush, (0.22 + fade * 0.43) * weight);
            Pen source = MakeEdgePen(Accent, (0.28 + fade * 0.5) * weight);
            foreach (var (lane, _) in group)
                DrawEdge(drawing, lane, lane.Edge.Kind == RelationGraphEdgeKind.Derivation ? source : ordinary, viewport);
        }

        // 底图随边降到 12%。单独补一层原节点，把其余节点恢复到 20%，不重建布局或索引。
        if (_drag is null)
        {
            _nodeLift ??= MakeNodeLayer();
            drawing.PushOpacity((.20 - .12) / (1 - .12));
            drawing.DrawDrawing(_nodeLift);
            drawing.Pop();
        }
        foreach (var (id, weight) in _nodeWeights)
        {
            var node = GetScreenNode(id);
            if (!viewport.IntersectsWith(node.Bounds)) continue;
            if (weight < amount) drawing.PushOpacity(weight / amount);
            drawing.DrawEllipse(DragNodeBrush(id), null, node.Position, node.Radius, node.Radius);
            if (weight < amount) drawing.Pop();
        }
    }

    private DrawingGroup MakeNodeLayer()
    {
        var layer = new DrawingGroup();
        using (var drawing = layer.Open())
        {
            if (!IsOverviewRendering)
            {
                foreach (var node in _visibleNodes)
                    drawing.DrawEllipse(DragNodeBrush(node.ObjectId), null, node.Position, node.Radius, node.Radius);
            }
            else
            {
                var dpi = VisualTreeHelper.GetDpi(this);
                int width = (int)Math.Ceiling(_rasterBounds.Width * dpi.DpiScaleX);
                int height = (int)Math.Ceiling(_rasterBounds.Height * dpi.DpiScaleY);
                var pixels = new int[width * height];
                var target = new RasterTarget(pixels, _rasterBounds, dpi, width, height);
                int[] palette = GetOverviewPalette(NodeBrushes);
                var indices = new List<int>();
                var paintedWorld = new Rect(_paintedViewport.ToWorld(_rasterBounds.TopLeft),
                    _paintedViewport.ToWorld(_rasterBounds.BottomRight));
                _paintedIndex!.SelectNodes(paintedWorld, int.MaxValue, indices);
                foreach (var i in indices) PaintRasterNode(_paintedIndex.GetNode(i).ObjectId, target, palette);
                for (int i = 0; i < pixels.Length; i++)
                    if (pixels[i] != 0) pixels[i] |= unchecked((int)0xff000000);
                var image = BitmapSource.Create(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY,
                    PixelFormats.Bgra32, null, pixels, width * 4);
                image.Freeze();
                drawing.DrawImage(image, _rasterBounds);
            }
        }
        layer.Freeze();
        return layer;
    }
}
