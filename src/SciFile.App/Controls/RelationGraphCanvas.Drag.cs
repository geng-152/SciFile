using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using SciFile.App.Presentation;
using SciFile.Core.Domain;

namespace SciFile.App.Controls;

internal partial class RelationGraphCanvas
{
    // 背景优先级的计时器会被密集的 WPF 渲染消息饿死。仅在拖动和回程中订阅帧事件。
    private sealed class DragFrames
    {
        // 指针停下后 WPF 有时合并多个渲染周期。仅在 GPU 拖动和回移时补一次唤醒，
        // 仍由 AdvanceDrag 统一限频，结束或重新抓取时一并停止。
        private readonly DispatcherTimer _wake = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(12) };
        private readonly Action _advance;
        public DragFrames(Action advance)
        {
            _advance = advance;
            _wake.Tick += Tick;
        }
        public bool IsEnabled { get; private set; }
        public void Start(bool wakeBetweenFrames = false)
        {
            if (IsEnabled) return;
            IsEnabled = true;
            CompositionTarget.Rendering += Tick;
            if (wakeBetweenFrames) _wake.Start();
        }
        public void Stop()
        {
            if (!IsEnabled) return;
            IsEnabled = false;
            _wake.Stop();
            CompositionTarget.Rendering -= Tick;
        }
        private void Tick(object? sender, EventArgs args)
        {
            if (IsEnabled) _advance();
        }
    }

    private static readonly TimeSpan PointerFrame = TimeSpan.FromMilliseconds(16);
    private RelationGraphDynamics? _drag, _handoff;
    private RelationGraphEdgeLane[] _dragLanes = [];
    private Stopwatch? _rebound;
    private long _lastNeighborhoodUpdate;
    private CancellationTokenSource? _dragPreparation;
    private CancellationTokenSource? _dragIndexBuild;
    private RelationGraphEdgeLane[]? _retainedRasterEdges;
    private RelationGraphViewport _retainedRasterViewport;
    private Size _retainedRasterSize;
    private int _dragFrameGeneration;
    private bool _rasterizingDrag;

    internal long DragLayerRevision { get; private set; }
    internal long DragLayerPublishedAt { get; private set; }
    internal (double Culling, double Geometry, double Raster) LastDragRasterWork { get; private set; }
    internal double LastDragUploadMs { get; private set; }
    internal double DragPreparationMs { get; private set; }
    internal double DragBackdropMs { get; private set; }
    internal double DragIndexMs { get; private set; }
    internal double LastDragContactMs { get; private set; }
    internal Point? PaintedDragPosition { get; private set; }

    private void PullNode(long id, Point target, RelationGraphDynamics? previous)
    {
        if (_drag is null)
        {
            if (_paintedViewport != _viewport)
            {
                Redraw();
            }
            _activeId = id;
            _layoutFrozen = true;
            _dragLabelSeed = _paintedLabelIds.ToArray();
            var root = _positions[id];
            _drag = new RelationGraphDynamics(root, _viewport.Scale);
            _cameraIdle.Stop();
            _lastNeighborhoodUpdate = 0;
            PaintedDragPosition = null;
            LastDragRasterWork = default;
            LastDragUploadMs = LastDragContactMs = 0;
            DragPreparationMs = DragBackdropMs = DragIndexMs = DragReleasePlanMs = 0;
            _dragPreparation = new CancellationTokenSource();
            var displayed = _paintedEdges.ToArray();
            _retainedRasterEdges = _drawingIndex is null ? null : displayed;
            _retainedRasterViewport = _viewport;
            _retainedRasterSize = RenderSize;
            _handoff = previous;
            _ = PrepareDragAsync(_drag, previous, root, _viewport.Scale, _positions, _neighbors!,
                _drawingIndex is null ? _lanes : displayed, ToWorldBounds(new Rect(RenderSize)), _dragPreparation);
        }
        _drag.FollowPointer(target);
        if (_drag.IsPrepared)
        {
            _dragTimer.Start(wakeBetweenFrames: UsingGpu);
        }
    }

    private async Task PrepareDragAsync(
        RelationGraphDynamics pending, RelationGraphDynamics? previous, RelationGraphLayoutNode root, double scale,
        IReadOnlyDictionary<long, RelationGraphLayoutNode> positions, ILookup<long, RelationGraphEdgeLane> neighbors,
        RelationGraphEdgeLane[] displayedEdges, Rect visibleWorld, CancellationTokenSource cancellation)
    {
        CancellationToken token = cancellation.Token;
        long started = Stopwatch.GetTimestamp();
        try
        {
            var (prepared, lanes) = await Task.Run(() =>
            {
                var motion = new RelationGraphDynamics(root, scale);
                motion.PrepareNeighborhood(positions, key => neighbors[key]
                    .Select(lane => lane.Edge.FromObjectId == key ? lane.Edge.ToObjectId : lane.Edge.FromObjectId), token, visibleWorld, previous);
                // 拖动只改变现有连线的端点，静止和拖动共用同一组连线。
                var moving = displayedEdges.Where(lane => motion.Includes(lane.Edge.FromObjectId) || motion.Includes(lane.Edge.ToObjectId))
                    .ToArray();
                token.ThrowIfCancellationRequested();
                return (motion, moving);
            }, token);
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(_drag, pending))
            {
                return;
            }
            prepared.ContinueFrom(pending.RootPosition);
            _drag = prepared;
            _handoff = null;
            _dragLanes = lanes;
            long physicsStarted = Stopwatch.GetTimestamp();
            prepared.SetSurroundings(_drawingIndex);
            prepared.AdvanceNeighborhood(PointerFrame);
            LastDragContactMs = Stopwatch.GetElapsedTime(physicsStarted).TotalMilliseconds;
            DragPreparationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            long backdropStarted = Stopwatch.GetTimestamp();
            prepared.CopyPositionsTo(_positions);
            _releaseAfterPublishedFrame = _releaseRequested;
            Redraw();
            DragBackdropMs = Stopwatch.GetElapsedTime(backdropStarted).TotalMilliseconds;
            if (_rebound is null)
            {
                // 刚发布过第一帧，避免下一次合成在同一时刻再算一轮邻域。
                if (UsingGpu) _lastNeighborhoodUpdate = Stopwatch.GetTimestamp();
                _dragTimer.Start(wakeBetweenFrames: UsingGpu);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_dragPreparation, cancellation))
            {
                _dragPreparation = null;
            }
            cancellation.Dispose();
        }
    }

    private void AdvanceDrag()
    {
        if (_drag is not { IsPrepared: true } drag || _rasterizingDrag)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        TimeSpan frame = PointerFrame;
        TimeSpan elapsed = _lastNeighborhoodUpdate == 0 ? frame : Stopwatch.GetElapsedTime(_lastNeighborhoodUpdate, now);
        double minimumMs = UsingGpu ? 7 : 15;
        if (elapsed.TotalMilliseconds < minimumMs)
        {
            return;
        }
        if (_rebound is not null)
        {
            bool releasing = AdvanceReleaseFrame(drag, _rebound.Elapsed);
            if (!releasing)
            {
                drag.CopyPositionsTo(_positions);
                _finishOnPublishedFrame = true;
                RedrawDragLayer(allowBackground: true);
                return;
            }
        }
        _lastNeighborhoodUpdate = now;
        bool neighborhoodMoved = true;
        if (_rebound is null)
        {
            long physicsStarted = Stopwatch.GetTimestamp();
            neighborhoodMoved = drag.AdvanceNeighborhood(elapsed);
            LastDragContactMs = Stopwatch.GetElapsedTime(physicsStarted).TotalMilliseconds;
        }
        drag.CopyPositionsTo(_positions);
        _releaseAfterPublishedFrame = _releaseRequested && _rebound is null;
        bool painted = RedrawDragLayer(allowBackground: true);
        if (_dragBitmap is null && !UsingGpu)
        {
            RedrawLabels();
        }
        if (_rebound is null && !neighborhoodMoved && painted)
        {
            _dragTimer.Stop();
        }
    }

    private void QueueDragFinish(RelationGraphDynamics drag)
    {
        _dragTimer.Stop();
        if (_drawingIndex is null)
        {
            CompleteDrag(drag, null);
            return;
        }
        _dragIndexBuild = new CancellationTokenSource();
        _ = CompleteDragIndexAsync(drag, _positions.Values.ToArray(), _lanes, _dragIndexBuild);
    }

    private async Task CompleteDragIndexAsync(
        RelationGraphDynamics drag, RelationGraphLayoutNode[] positions, RelationGraphEdgeLane[] lanes,
        CancellationTokenSource cancellation)
    {
        CancellationToken token = cancellation.Token;
        long started = Stopwatch.GetTimestamp();
        try
        {
            RelationGraphDrawingIndex? index = await Task.Run(() => CreateDrawingIndex(positions, lanes, token), token);
            token.ThrowIfCancellationRequested();
            if (ReferenceEquals(_drag, drag))
            {
                DragIndexMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                CompleteDrag(drag, index);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_dragIndexBuild, cancellation))
            {
                _dragIndexBuild = null;
            }
            cancellation.Dispose();
        }
    }

    private void FinishDrag()
    {
        if (_drag is not RelationGraphDynamics drag)
        {
            return;
        }

        if (!drag.IsPrepared)
        {
            _positions = new Dictionary<long, RelationGraphLayoutNode>(_positions);
            if (_handoff is null)
            {
                CancelDrag();
                return;
            }
            drag = _handoff;
        }
        if (_releaseRequested && PaintedDragPosition.HasValue)
        {
            drag.RestorePaintedPositions();
        }
        drag.FinishContacts();
        drag.CopyPositionsTo(_positions);
        CompleteDrag(drag, CreateDrawingIndex(_positions.Values.ToArray(), _lanes));
    }

    private void CompleteDrag(RelationGraphDynamics drag, RelationGraphDrawingIndex? index)
    {
        _drawingIndex = index;
        PositionsChanged?.Invoke();
        bool keepDrawnFrame = _dragBitmap is not null && IsOverviewRendering &&
            PaintedDragPosition == drag.RootPosition && _paintedViewport == _viewport && _retainedRasterSize == RenderSize;
        CancelDrag();
        if (keepDrawnFrame)
        {
            _paintedIndex = index;
            _idleRaster = _dragRaster;
            _imagePixels = _dragRaster.Pixels;
            RedrawLabels();
            RedrawHighlight();
        }
        else
        {
            Redraw();
        }
    }

    private void CancelDrag()
    {
        _dragFrameGeneration++;
        _drag = _handoff = null;
        _dragLanes = [];
        _rebound = null;
        _releaseRequested = _releaseAfterPublishedFrame = _finishOnPublishedFrame = false;
        _dragBitmap = null;
        _dragLabelSeed = [];
        _dragTimer.Stop();
        _dragPreparation?.Cancel();
        _dragPreparation = null;
        _dragIndexBuild?.Cancel();
        _dragIndexBuild = null;
    }

    private bool UsesMovingLayer(long id) => _drag?.Includes(id) == true;

    private static IEnumerable<long> MovingLayerIds(RelationGraphDynamics drag) => drag.NodeIds.Skip(1).Append(drag.RootId);

    private bool IsMovingEdge(RelationGraphEdgeLane lane) => _drag is not null &&
        (UsesMovingLayer(lane.Edge.FromObjectId) || UsesMovingLayer(lane.Edge.ToObjectId));

    private Brush DragNodeBrush(long id)
    {
        return SystemParameters.HighContrast ? TextBrush : NodeBrushes[(int)_nodes[id].Kind];
    }

    private bool RedrawDragLayer(bool allowBackground = false)
    {
        if (_drag is not { IsPrepared: true } drag)
        {
            _moving.RenderOpen().Close();
            return false;
        }

        foreach (long id in drag.NodeIds)
        {
            _screen.Remove(id);
        }
        if (UsingGpu)
        {
            try
            {
                RedrawMovingLabels(drag);
                if (allowBackground) SubmitGpu(drag);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                FallBack(error);
                Redraw();
                return true;
            }
            RememberDragFrame(drag);
            return true;
        }
        if (_dragBitmap is not null)
        {
            if (!PaintDenseDrag(drag, _dragBitmap, allowBackground))
            {
                return false;
            }
            PublishRasterDragFrame(drag);
            return true;
        }

        DrawVectorDrag(drag);
        RememberDragFrame(drag);
        return true;
    }

    private void DrawVectorDrag(RelationGraphDynamics drag)
    {
        using DrawingContext drawing = _moving.RenderOpen();
        Rect viewport = new(RenderSize);
        double fade = RelationGraphCanvasGeometry.SmoothVisibility(_viewport.Scale, 0.08, 2);
        double marker = RelationGraphCanvasGeometry.SmoothVisibility(_viewport.Scale, 0.38, 1.5);
        Pen ordinary = MakeEdgePen(LineBrush, 0.22 + fade * 0.43);
        Pen source = MakeEdgePen(Accent, 0.28 + fade * 0.5);
        var ordinaryLines = new StreamGeometry();
        var sourceLines = new StreamGeometry();
        var arrows = new StreamGeometry();
        using (StreamGeometryContext ordinaryPath = ordinaryLines.Open())
        using (StreamGeometryContext sourcePath = sourceLines.Open())
        using (StreamGeometryContext arrowPath = arrows.Open())
        {
            foreach (RelationGraphEdgeLane lane in _dragLanes)
            {
                if (!TryGetCurve(lane, viewport, out RelationGraphCurve curve))
                {
                    continue;
                }
                bool directed = lane.Edge.Kind == RelationGraphEdgeKind.Derivation;
                StreamGeometryContext path = directed ? sourcePath : ordinaryPath;
                if (lane.Offset == 0)
                {
                    path.BeginFigure(curve.Start, false, false);
                    path.LineTo(curve.End, true, false);
                }
                else
                {
                    AddCurve(path, curve);
                }
                if (directed && marker > 0)
                {
                    AddArrow(arrowPath, curve, marker);
                }
            }
        }
        ordinaryLines.Freeze();
        sourceLines.Freeze();
        arrows.Freeze();
        drawing.DrawGeometry(null, ordinary, ordinaryLines);
        drawing.DrawGeometry(null, source, sourceLines);
        drawing.DrawGeometry(source.Brush, null, arrows);

        DrawMovingNodes(drawing, drag, viewport);
    }

    private void DrawMovingNodes(DrawingContext drawing, RelationGraphDynamics drag, Rect viewport)
    {
        foreach (long id in MovingLayerIds(drag))
        {
            RelationGraphScreenNode node = GetScreenNode(id);
            if (viewport.IntersectsWith(node.Bounds))
            {
                drawing.DrawEllipse(DragNodeBrush(id), null, node.Position, node.Radius, node.Radius);
            }
        }
    }

    private void PublishRasterDragFrame(RelationGraphDynamics drag)
    {
        using (DrawingContext drawing = _moving.RenderOpen())
        {
            if (!IsOverviewRendering)
            {
                DrawMovingNodes(drawing, drag, new Rect(RenderSize));
            }
        }
        RedrawMovingLabels(drag);
        RememberDragFrame(drag);
    }

    private void RememberDragFrame(RelationGraphDynamics drag)
    {
        TimeSpan interval = PaintedDragPosition.HasValue ? Stopwatch.GetElapsedTime(DragLayerPublishedAt) : default;
        drag.RememberFrame(_positions, interval);
        PaintedDragPosition = _positions[drag.RootId].Position;
        DragLayerPublishedAt = Stopwatch.GetTimestamp();
        DragLayerRevision++;
        // 小图直接共享每一帧。索引图等待新坐标和命中索引一起发布。
        if (_projection?.CenterObjectId is not null && _drawingIndex is null)
            PositionsChanged?.Invoke();
        if (_finishOnPublishedFrame)
        {
            _finishOnPublishedFrame = false;
            QueueDragFinish(drag);
        }
        else if (_releaseAfterPublishedFrame)
        {
            _releaseAfterPublishedFrame = false;
            BeginRelease(drag);
        }
    }

}
