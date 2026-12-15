using System.Diagnostics;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using SciFile.App.Presentation;
using SciFile.Core.Domain;

namespace SciFile.App.Controls;

/// <summary>独立关系图视口。节点操作只发布记录身份，由宿主决定如何打开。</summary>
internal partial class RelationGraphCanvas : FrameworkElement
{
    private static readonly DependencyProperty SurfaceProperty = RegisterBrush("GraphSurface");
    private static readonly DependencyProperty TextBrushProperty = RegisterBrush("GraphText");
    private static readonly DependencyProperty LineBrushProperty = RegisterBrush("GraphLine");
    private static readonly DependencyProperty AccentProperty = RegisterBrush("GraphAccent");
    private static readonly DependencyProperty CenterLabelBackgroundProperty = RegisterBrush("GraphCenterLabelBackground");
    private readonly DrawingVisual _scene = new();
    private readonly DrawingVisual _highlight = new();
    private readonly DrawingVisual _moving = new();
    private readonly DrawingVisual _labels = new();
    private readonly DrawingVisual _movingLabels = new();
    private readonly VisualCollection _visuals;
    private RelationGraphProjection? _projection;
    private RelationGraphLayout? _layout = new();
    private Dictionary<long, RelationGraphNode> _nodes = new();
    private Dictionary<long, RelationGraphLayoutNode> _positions = new();
    private Dictionary<long, RelationGraphLayoutNode> _paintedPositions = new();
    private RelationGraphEdgeLane[] _lanes = [];
    private ILookup<long, RelationGraphEdgeLane>? _neighbors;
    private RelationGraphDrawingIndex? _drawingIndex;
    private readonly bool _overview;
    private RelationGraphViewport _viewport = RelationGraphViewport.Identity;
    private RelationGraphViewport _paintedViewport = RelationGraphViewport.Identity;
    private readonly DispatcherTimer _cameraIdle;
    private bool _cameraPending;
    private readonly DragFrames _dragTimer;
    private CancellationTokenSource? _layoutCancellation;
    private Task? _layoutTask;
    private CancellationTokenSource? _preparing;
    private RelationGraphLayoutNode[]? _tweenTarget;
    private int _durationMs;
    private bool _fadeOnLoad;
    private bool _settled = true;
    private bool _layoutFrozen;
    private bool _fitOnArrange;
    private bool _followLayout;
    private bool PassiveOverview => _overview && _projection?.CenterObjectId is null;
    private long? _activeId;
    private long? _hoverId;

    public RelationGraphCanvas(bool overview = false)
    {
        _overview = overview;
        _retireSurface.Tick += (_, _) =>
        {
            _retireSurface.Stop();
            if (!IsVisible) ReleaseGpu();
        };
        _surfaceResize.Tick += (_, _) =>
        {
            _surfaceResize.Stop();
            Redraw();
        };
        _visuals = new VisualCollection(this) { _scene, _highlight, _moving, _labels, _movingLabels };
        RenderOptions.SetBitmapScalingMode(_scene, BitmapScalingMode.NearestNeighbor);
        _cameraIdle = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(140) };
        _cameraIdle.Tick += (_, _) =>
        {
            _cameraIdle.Stop();
            Redraw();
        };
        _dragTimer = new DragFrames(AdvanceDrag);
        Focusable = true;
        ClipToBounds = true;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        SetResourceReference(SurfaceProperty, "App.Card.Background");
        SetResourceReference(TextBrushProperty, "App.Button.Foreground");
        SetResourceReference(LineBrushProperty, "App.Text.Secondary");
        SetResourceReference(AccentProperty, "App.Focus.Brush");
        SetResourceReference(CenterLabelBackgroundProperty, "App.Chip.Background");
        _dwell.Tick += UpdateHover;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                _retireSurface.Stop();
                if (IsLoaded) { Redraw(); StartEntrance(); EnsureLayout(); }
                return;
            }
            CancelCameraFrame();
            _layoutCancellation?.Cancel();
            CancelPointer();
            FinishDrag();
            ClearNodeHint();
            if (_swap is not null)
            {
                // Projection changes briefly hide the same host. Keep its device during the switch.
                if (Visibility == Visibility.Hidden || _retireSurface.IsEnabled) _swap.Suspend();
                else ReleaseGpu();
            }
        };
        Loaded += OnCanvasLoaded;
        Unloaded += OnCanvasUnloaded;
    }

    public event Action<RelationGraphNode>? NodeInvoked;
    internal IReadOnlyDictionary<long, RelationGraphLayoutNode> Positions => _positions;
    internal long CameraRevision { get; private set; }
    internal int LayoutSteps { get; private set; }
    internal bool IsOverviewRendering { get; private set; }
    internal int RasterNodes { get; private set; }
    internal int VectorNodes { get; private set; }
    internal int DrawnEdges { get; private set; }
    internal int DrawnLabels { get; private set; }

    protected override int VisualChildrenCount => _visuals.Count;
    protected override Visual GetVisualChild(int index) => _visuals[index];

    internal event Action? PositionsChanged;
    internal event Action? PointerStarting;

    internal void StopMotion()
    {
        _preparing?.Cancel();
        FinishDrag();
        FreezeLayout();
    }

    // Give a quick return from the file list a chance to reuse the same device.
    private readonly DispatcherTimer _retireSurface = new() { Interval = TimeSpan.FromSeconds(3) };
    internal void SuspendForReturn()
    {
        if (_swap != null) _retireSurface.Start();
    }

    internal bool ReusedPreparation { get; private set; }
    internal double PreparationMs { get; private set; }

    internal void SaveView(WorkspaceGraphState state)
    {
        FinishDrag();
        state.Remember(_positions);
        if (_projection != null && _drawingIndex != null && _neighbors != null)
            state.SavePrepared(_projection, new(_nodes, _lanes, _neighbors, _drawingIndex));
        if (_fitOnArrange) return;
        if (_overview) state.SidebarCamera = _followLayout ? null : _viewport;
        else state.Camera = _followLayout ? null : _viewport;
    }

    // 两个视口共用同一份坐标和索引。只有绑定新图时才恢复视角。
    internal void Mirror(RelationGraphCanvas source, WorkspaceGraphState? bind = null)
    {
        if (bind is not null)
        {
            CancelPointer();
            CancelDrag();
            _activeId = null;
            ClearNodeHint();
            _labelCache.Clear();
        }
        _preparing?.Cancel();
        _layoutCancellation?.Cancel();
        _tweenTarget = source._tweenTarget;
        _layoutFrozen = true;
        _projection = source._projection;
        _nodes = source._nodes;
        _positions = source._positions;
        // The other canvas can move a small neighborhood in the same dictionary.
        _uploaded = null;
        _drawingIndex = source._drawingIndex;
        _lanes = source._lanes;
        _neighbors = source._neighbors;
        _retainedRasterEdges = null;
        if (bind is not null) RestoreCamera(bind);
        else Redraw();
    }

    private void RestoreCamera(WorkspaceGraphState? state)
    {
        var camera = _overview ? state?.SidebarCamera : state?.Camera;
        _followLayout = _projection?.CenterObjectId is not null && camera is null;
        if (!PassiveOverview && camera is { } saved)
        {
            _fitOnArrange = false;
            SetViewport(saved);
        }
        else Fit();
    }

    public async Task SetProjectionAsync(RelationGraphProjection projection, WorkspaceGraphState? state = null,
        bool resume = true, CancellationToken token = default, bool reset = false)
    {
        _preparing?.Cancel();
        using var work = CancellationTokenSource.CreateLinkedTokenSource(token);
        _preparing = work;
        FreezeLayout();
        CancelPointer();
        CancelDrag();
        ClearNodeHint();
        CancelCameraFrame();
        try
        {
            long started = Stopwatch.GetTimestamp();
            var plan = !resume && !reset ? state?.Restore(projection) : null;
            ReusedPreparation = plan != null;
            if (plan == null)
            {
                var saved = state?.Positions.Count > 0 ? new Dictionary<long, RelationGraphLayoutNode>(state.Positions) : [];
                plan = await Task.Run(() => GraphLayoutMotion.PrepareAsync(projection, saved, resume, work.Token), work.Token);
            }
            PreparationMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            work.Token.ThrowIfCancellationRequested();
            _durationMs = reset || state?.Rearranging == true ? 420 : _projection is null ? 560 :
                projection.CenterObjectId != _projection.CenterObjectId ? 220 : 260;
            if (state is not null) state.Rearranging = false;
            _retainedRasterEdges = null;
            _layoutCancellation?.Cancel();
            _projection = projection;
            _layout = plan.Layout;
            _nodes = plan.Nodes;
            _lanes = plan.Lanes;
            _neighbors = plan.Neighbors;
            _drawingIndex = plan.Index;
            _tweenTarget = plan.Target;
            if (_tweenTarget is not null && _drawingIndex is null && _durationMs <= 420)
            {
                // 换中心、改变深度和重排时，让仍可见的节点从眼前的位置出发。
                foreach (var (id, node) in plan.Start)
                    if (!node.IsFixed && _positions.TryGetValue(id, out var old))
                        plan.Start[id] = node with { Position = old.Position };
                var shared = plan.Start.Values.ToArray();
                GraphSpacing.Separate(shared, work.Token);
                foreach (var node in shared) plan.Start[node.ObjectId] = node;
            }
            _positions = plan.Start;
            LayoutSteps = plan.Steps;
            _labelCache.Clear();
            _layoutFrozen = !resume;
            _activeId = null;
            _settled = _tweenTarget is null && _layout?.IsSettled != false;
            _fadeOnLoad = resume && !reset;
            RestoreCamera(state);
            if (IsLoaded) StartEntrance();
            EnsureLayout();
        }
        finally
        {
            if (_preparing == work) _preparing = null;
        }
    }

    public async Task ResetLayoutAsync()
    {
        if (_projection is null) return;
        try
        {
            await SetProjectionAsync(_projection, reset: true);
            PositionsChanged?.Invoke();
        }
        catch (OperationCanceledException) { }
    }

    private void StartEntrance()
    {
        if (!_fadeOnLoad || !IsVisible) return;
        _fadeOnLoad = false;
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(200))
            { FillBehavior = FillBehavior.Stop });
    }

    public void Fit()
    {
        FinishDrag();
        _fitOnArrange = RenderSize.Width <= 0 || RenderSize.Height <= 0;
        SetViewport(RelationGraphViewport.Fit(_tweenTarget is null ? _positions.Values : _tweenTarget, RenderSize));
    }

    public void RevealNode(long objectId)
    {
        StopMotion();
        if (_positions.TryGetValue(objectId, out RelationGraphLayoutNode node))
        {
            _activeId = objectId;
            SetViewport(_viewport.Center(node.Position, RenderSize));
        }
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        DelaySurfaceResize();
        if (_fitOnArrange || PassiveOverview || _followLayout)
        {
            Fit();
        }
        else
        {
            Redraw();
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        Redraw();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        drawing.DrawRectangle(Surface, null, new Rect(RenderSize));
    }

    private static DependencyProperty RegisterBrush(string name) => DependencyProperty.Register(
        name, typeof(Brush), typeof(RelationGraphCanvas),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender,
            static (owner, _) => ((RelationGraphCanvas)owner).Redraw()));

    private void OnCanvasLoaded(object sender, RoutedEventArgs e)
    {
        SystemParameters.StaticPropertyChanged += OnSystemParametersChanged;
        Redraw();
        StartEntrance();
        EnsureLayout();
        if (IsVisible && _drawingIndex is not null && !UsingGpu)
        {
            Dispatcher.BeginInvoke(new Action(WarmDragBitmap), DispatcherPriority.Background);
        }
    }

    private void OnCanvasUnloaded(object sender, RoutedEventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= OnSystemParametersChanged;
        _surfaceResize.Stop();
        _preparing?.Cancel();
        BeginAnimation(OpacityProperty, null);
        ClearNodeHint();
        CancelCameraFrame();
        CancelPointer();
        CancelDrag();
        _retireSurface.Stop();
        _reusableDragBitmap = null;
        ReleaseGpu();
        _layoutCancellation?.Cancel();
    }

    private void OnSystemParametersChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.HighContrast))
        {
            InvalidateVisual();
            Redraw();
        }
    }

    private void SetViewport(RelationGraphViewport viewport, bool interactive = false)
    {
        if (viewport != _viewport && (_hoverId.HasValue || !HoverIdle || _hover.Target.HasValue)) ClearNodeHint();
        _viewport = viewport;
        CameraRevision++;
        if (interactive && (_drawingIndex is not null || _swap is not null) && IsLoaded && IsVisible)
        {
            if (_cameraPending) return;
            _cameraIdle.Stop();
            // 只平移原分辨率底图，缩放始终按实际 DPI 重画，避免放大单个像素。
            bool complete = IsOverviewRendering && RasterNodes == _positions.Count && _idleRaster is { InsetX: 0, InsetY: 0 };
            var coverage = IsOverviewRendering ? _rasterBounds : Rect.Intersect(_rasterBounds, _paintedNodeArea);
            if (!UsingGpu && _drag is null && _paintedViewport.CanTranslateTo(viewport, coverage, RenderSize, complete))
            {
                Vector delta = viewport.Offset - _paintedViewport.Offset;
                var transform = new TranslateTransform(delta.X, delta.Y);
                transform.Freeze();
                _scene.Transform = _highlight.Transform = transform;
                RedrawLabels();
                if (_viewport != _paintedViewport) _cameraIdle.Start();
                return;
            }
            // 每次输入立即累计到逻辑视角，同一帧只为最后的视角绘制一次。
            _cameraPending = true;
            CompositionTarget.Rendering += OnCameraFrame;
            return;
        }
        Redraw();
    }

    private void CancelCameraFrame()
    {
        _cameraIdle.Stop();
        if (!_cameraPending) return;
        CompositionTarget.Rendering -= OnCameraFrame;
        _cameraPending = false;
    }

    private void OnCameraFrame(object? sender, EventArgs e) => FlushCamera();

    private void FlushCamera()
    {
        if (!_cameraPending) return;
        CancelCameraFrame();
        double scale = _viewport.Scale / _paintedViewport.Scale;
        Redraw(reference: false, zoom: scale != 1);
    }

    private void FreezeLayout()
    {
        _followLayout = false;
        BeginAnimation(OpacityProperty, null);
        _tweenTarget = null;
        if (_layoutFrozen || _settled)
        {
            return;
        }

        _layoutFrozen = true;
        _layoutCancellation?.Cancel();
        if (IsLoaded)
        {
            _positions = _paintedPositions;
            _drawingIndex = _paintedIndex;
        }
    }

    private void EnsureLayout()
    {
        if (!IsLoaded || !IsVisible || _layoutFrozen || _layoutCancellation is not null || _settled)
        {
            return;
        }

        var cancellation = new CancellationTokenSource();
        _layoutCancellation = cancellation;
        _layoutTask = RefineLayoutAsync(_layout, _lanes, cancellation);
    }

    private static RelationGraphDrawingIndex? CreateDrawingIndex(
        RelationGraphLayoutNode[] positions, RelationGraphEdgeLane[] lanes, CancellationToken token = default) =>
        GraphLayoutMotion.IndexFor(positions, lanes, token);

    private async Task RefineLayoutAsync(RelationGraphLayout? layout, RelationGraphEdgeLane[] lanes, CancellationTokenSource cancellation)
    {
        CancellationToken token = cancellation.Token;
        var target = _tweenTarget;
        var from = _drawingIndex is null ? _positions : new Dictionary<long, RelationGraphLayoutNode>(_positions);
        int duration = _durationMs;
        try
        {
            if (target is null)
            {
                var projection = _projection!;
                var result = await Task.Run(() =>
                {
                    if (layout is null)
                    {
                        layout = new RelationGraphLayout();
                        layout.Update(projection.Nodes, projection.Edges, projection.CenterObjectId, cancellationToken: token);
                        layout.RestorePositions(from.Values.ToArray());
                    }
                    int steps = GraphLayoutMotion.Solve(layout, from.Count, token);
                    return (layout.CapturePositions(), steps);
                }, token);
                token.ThrowIfCancellationRequested();
                _layout = layout;
                target = result.Item1;
                LayoutSteps += result.steps;
            }
            var clock = Stopwatch.StartNew();
            while (true)
            {
                await NextLayoutFrameAsync(token);
                token.ThrowIfCancellationRequested();
                double t = clock.Elapsed.TotalMilliseconds / duration;
                var frame = from.Count > 256 || lanes.Length > 512
                    ? await Task.Run(CreateFrame, token) : CreateFrame();
                token.ThrowIfCancellationRequested();
                (_positions, _drawingIndex) = frame;
                Redraw();
                PositionsChanged?.Invoke();
                if (t >= 1) break;

                (Dictionary<long, RelationGraphLayoutNode>, RelationGraphDrawingIndex?) CreateFrame()
                {
                    var nodes = GraphLayoutMotion.Interpolate(from, target, t);
                    GraphSpacing.Separate(nodes, token);
                    return (nodes.ToDictionary(node => node.ObjectId), CreateDrawingIndex(nodes, lanes, token));
                }
            }
            _settled = true;
            _tweenTarget = null;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            _layoutCancellation = null;
            cancellation.Dispose();
            if (token.IsCancellationRequested) EnsureLayout();
        }
    }

    private static async Task NextLayoutFrameAsync(CancellationToken token)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Render(object? sender, EventArgs args) => ready.TrySetResult();
        CompositionTarget.Rendering += Render;
        try { await ready.Task.WaitAsync(token); }
        finally { CompositionTarget.Rendering -= Render; }
    }
}
