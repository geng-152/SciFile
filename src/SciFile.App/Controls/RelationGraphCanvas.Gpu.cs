using System.Diagnostics;
using System.Numerics;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using SciFile.App.Presentation;
using SciFile.App.Rendering;
using SciFile.Core.Domain;

namespace SciFile.App.Controls;

internal partial class RelationGraphCanvas
{
    internal string? GpuFallback { get; private set; }
    internal int GpuFrames { get; private set; }
    internal int GpuPointUploads { get; private set; }
    internal int GpuEdgeUploads { get; private set; }
    internal double GpuCreationMs { get; private set; }
    internal bool UsingGpu => _swap is not null;
    internal double GpuSubmitMs { get; private set; }
    private readonly Dictionary<long, int> _gpuIndex = [];
    private readonly List<long> _dynamicSlots = [];
    private Vector4[] _gpuPoints = [], _gpuEdges = [], _gpuMoving = [];
    private Vector4[] _gpuWeights = [];
    internal double BackgroundEdgeOpacity { get; private set; } = 1;
    private Dictionary<long, RelationGraphLayoutNode>? _uploaded;
    private RelationGraphDynamics? _uploadedDrag;
    private IReadOnlyList<SolidColorBrush>? _uploadedColors;
    private int _gpuSegments;
    private DpiScale _gpuDpi;

    private void ReleaseGpu()
    {
        _swap?.Dispose();
        _swap = null;
        _focusInk.Clear();
        _labelInk.Clear();
        _dragInk.Clear();
        _uploaded = null;
        _uploadedDrag = null;
        _uploadedColors = null;
        _gpuIndex.Clear();
        _dynamicSlots.Clear();
        _gpuSegments = 0;
        _gpuPoints = _gpuEdges = _gpuMoving = _gpuWeights = [];
        BackgroundEdgeOpacity = 1;
    }

    private void FallBack(Exception error)
    {
        GpuFallback = error.Message;
        Console.Error.WriteLine($"graph-render: D3D11 unavailable, using software drawing. {error}");
        ReleaseGpu();
        if (DirectGraph) HardwareFailed?.Invoke();
    }

    private bool TryPrepareGpu(Rect viewport, IReadOnlyList<SolidColorBrush> colors)
    {
        if (!DirectGraph || viewport.Width <= 0 || viewport.Height <= 0 || _positions.Count == 0 ||
            _surfaceResize.IsEnabled || GpuFallback is not null || SystemParameters.HighContrast || PresentationSource.FromVisual(this) is not HwndSource parent)
        {
            if (UsingGpu) ReleaseGpu();
            return false;
        }
        try
        {
            var previousDpi = _gpuDpi;
            _gpuDpi = VisualTreeHelper.GetDpi(this);
            int width = (int)Math.Ceiling(viewport.Width * _gpuDpi.DpiScaleX);
            int height = (int)Math.Ceiling(viewport.Height * _gpuDpi.DpiScaleY);
            if (_swap is null || _swap.Width != width || _swap.Height != height ||
                !previousDpi.Equals(_gpuDpi) || _gpuPoints.Length < _positions.Count)
            {
                ReleaseGpu();
                Console.WriteLine($"graph-render: creating D3D11 surface {width}x{height}");
                int capacity = Math.Max(256, _positions.Count);
                _swap = new GraphSwap(this, parent, width, height, (float)_gpuDpi.DpiScaleX,
                    capacity, EdgeBudget * 8, OnSwapFailed) { CanShow = CanShowGraph };
                _gpuPoints = new Vector4[capacity];
                _gpuMoving = new Vector4[capacity];
                _gpuWeights = new Vector4[capacity];
                _gpuEdges = new Vector4[EdgeBudget * 8];
            }
            _idleRaster = null;
            _rasterBounds = viewport;
            if (IsOverviewRendering) RasterNodes = _positions.Count;
            var motion = _drag is { IsPrepared: true } ? _drag : null;
            if (_uploaded != _positions || _uploadedDrag != motion || _uploadedColors != colors ||
                (motion is null && _dynamicSlots.Count != 0))
            {
                if (_uploaded != _positions || _uploadedColors != colors)
                {
                    _gpuIndex.Clear();
                    foreach (var (id, node) in _positions)
                    {
                        int slot = _gpuIndex.Count;
                        _gpuIndex.Add(id, slot);
                        Color color = colors[(int)_nodes[id].Kind].Color;
                        _gpuPoints[slot] = new Vector4((float)node.Position.X, (float)node.Position.Y, (float)node.GlyphRadius,
                            (color.R << 16) | (color.G << 8) | color.B);
                    }
                }
                else
                {
                    // The stable slot map survives a change of drag membership.
                    // Restore the previous slots first, including contacts that have just left.
                    foreach (long id in _dynamicSlots)
                    {
                        var node = _positions[id];
                        ref var point = ref _gpuPoints[_gpuIndex[id]];
                        point.X = (float)node.Position.X;
                        point.Y = (float)node.Position.Y;
                        point.Z = (float)node.GlyphRadius;
                    }
                }
                _dynamicSlots.Clear();
                if (motion is not null)
                {
                    foreach (long id in motion.NodeIds)
                    {
                        _dynamicSlots.Add(id);
                        _gpuPoints[_gpuIndex[id]].Z = -_dynamicSlots.Count;
                    }
                }
                _swap.Upload(0, _gpuPoints.AsSpan(0, _positions.Count));
                GpuPointUploads++;
                _uploaded = _positions;
                _uploadedDrag = motion;
                _uploadedColors = colors;
            }

            if (_drawingIndex is null) _paintedEdges.UnionWith(_lanes);
            else if (_retainedRasterEdges is not null) _paintedEdges.UnionWith(_retainedRasterEdges);
            else
            {
                _overviewEdges.Clear();
                Rect area = viewport;
                area.Inflate(viewport.Width * .14, viewport.Height * .14);
                _drawingIndex.SelectEdges(ToWorldBounds(area), EdgeBudget, _overviewEdges);
                foreach (int index in _overviewEdges)
                {
                    var lane = _lanes[index];
                    bool visible = _drag is null
                        ? lane.Offset == 0 ||
                            _drawingIndex.TryProjectEdge(index, lane.Offset, _paintedViewport, area, out _)
                        : TryGetCurve(lane, area, out _);
                    if (visible) _paintedEdges.Add(lane);
                }
            }
            DrawnEdges = _paintedEdges.Count;
            // 保持原来的视口裁剪与配额。端点槽位、方向、弯曲和顺序都不变时沿用显存中的线段。
            int previousSegments = _gpuSegments;
            bool changed = false;
            _gpuSegments = 0;
            foreach (var lane in _paintedEdges)
            {
                var edge = lane.Edge;
                long a = edge.FromObjectId, b = edge.ToObjectId;
                float offset = (float)(a < b ? lane.Offset : -lane.Offset);
                int directed = edge.Kind == RelationGraphEdgeKind.Derivation ? 1 : 0;
                for (int segment = 0; segment < (offset == 0 ? 1 : 8); segment++)
                {
                    var value = new Vector4(_gpuIndex[a], _gpuIndex[b], offset, directed + segment * 2);
                    if (_gpuEdges[_gpuSegments] != value) changed = true;
                    _gpuEdges[_gpuSegments++] = value;
                }
            }
            if (_gpuSegments > 0 && (changed || previousSegments != _gpuSegments))
            {
                _swap.Upload(1, _gpuEdges.AsSpan(0, _gpuSegments));
                GpuEdgeUploads++;
            }
            // 标题与高亮排版完成后再一起提交。
            return true;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            FallBack(error);
            _paintedEdges.Clear();
            DrawnEdges = 0;
            return false;
        }
    }

    private void RefreshGpuHover()
    {
        try
        {
            SubmitGpu(_uploadedDrag);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            FallBack(error);
            Redraw();
        }
    }

    private void SubmitGpu(RelationGraphDynamics? motion)
    {
        long started = Stopwatch.GetTimestamp();
        var swap = _swap!;
        if (motion is not null)
        {
            int i = 0;
            foreach (long id in motion.NodeIds)
            {
                var node = _positions[id];
                _gpuMoving[i++] = new Vector4((float)node.Position.X, (float)node.Position.Y,
                    (float)node.GlyphRadius, _gpuPoints[_gpuIndex[id]].W);
            }
            swap.Upload(2, _gpuMoving.AsSpan(0, i));
        }
        // 用已提交的端点索引淡变，避免在远景悬停时为五万个节点另画一张位图。
        double dim = _hover.Amount;
        if (dim > 0)
        {
            var weights = _gpuWeights.AsSpan(0, _positions.Count);
            weights.Clear();
            foreach (var (id, weight) in _nodeWeights) weights[_gpuIndex[id]].X = (float)weight;
            foreach (var (id, weight) in _hover.Weights) weights[_gpuIndex[id]].Y = (float)weight;
            swap.Upload(3, weights);
        }
        var camera = _paintedViewport;
        double fade = RelationGraphCanvasGeometry.SmoothVisibility(camera.Scale, 0.08, 2);
        double marker = RelationGraphCanvasGeometry.SmoothVisibility(camera.Scale, 0.38, 1.5);
        Vector4[] frame = [
            new(swap.Width, swap.Height, (float)_gpuDpi.DpiScaleX, (float)camera.Scale),
            new((float)camera.Offset.X, (float)camera.Offset.Y, (float)marker, _gpuSegments),
            Rgba(LineBrush, IsOverviewRendering ? .14 + .22 * fade : .25 + .36 * fade),
            Rgba(Accent, IsOverviewRendering ? .20 + .23 * fade : .31 + .37 * fade),
            Rgba(Surface, 1), new((float)dim, motion == null ? .20f : -1 - _gpuIndex[motion.RootId], .12f, _positions.Count)];
        swap.Submit(frame, [.. _focusInk, .. _labelInk, .. _dragInk]);
        GpuCreationMs = swap.DeviceMs;
        BackgroundEdgeOpacity = 1 - dim * .88;
        GpuSubmitMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        GpuFrames++;

        static Vector4 Rgba(Brush brush, double alpha)
        {
            Color c = ((SolidColorBrush)brush).Color;
            return new(c.R / 255f, c.G / 255f, c.B / 255f, (float)alpha);
        }
    }
}
