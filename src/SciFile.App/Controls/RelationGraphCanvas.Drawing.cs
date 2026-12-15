using System.Globalization;
using System.Windows;
using System.Windows.Media;
using SciFile.App.Presentation;
using SciFile.Core.Domain;

namespace SciFile.App.Controls;

internal partial class RelationGraphCanvas
{
    private readonly Dictionary<long, RelationGraphScreenNode> _screen = new();
    private RelationGraphScreenNode[] _visibleNodes = [];
    private Rect _paintedNodeArea;
    private readonly List<long> _visibleIds = new();
    private readonly List<int> _visibleIndices = new();
    private readonly List<int> _hitCandidates = new();
    private RelationGraphDrawingIndex? _paintedIndex;
    private readonly Dictionary<(long Id, int Size), FormattedText> _labelCache = new();
    private readonly Queue<(long Id, int Size)> _labelOrder = new();
    private readonly List<int> _labelIndices = new();
    private readonly List<long> _paintedLabelIds = new();
    private long[] _dragLabelSeed = [];
    private readonly List<(long Id, FormattedText Text)> _dragLabels = new();
    private double _dragLabelOpacity;
    private readonly HashSet<RelationGraphEdgeLane> _paintedEdges = new();
    private Brush? _labelBrush;
    private double _labelDpi;
    private int NodeBudget => _overview ? 600 : 3000;
    private int EdgeBudget => _overview ? 1000 : 4000;
    private int LabelBudget => PassiveOverview ? 0 : _overview ? 24 : 120;
    internal bool DragAnchorLabelVisible { get; private set; }
    internal int DrawnDragLabels { get; private set; }

    private Brush Surface => SystemParameters.HighContrast
        ? SystemColors.WindowBrush : (Brush?)GetValue(SurfaceProperty) ?? SystemColors.WindowBrush;
    private Brush TextBrush => SystemParameters.HighContrast
        ? SystemColors.WindowTextBrush : (Brush?)GetValue(TextBrushProperty) ?? SystemColors.WindowTextBrush;
    private Brush LineBrush => SystemParameters.HighContrast
        ? SystemColors.WindowTextBrush : (Brush?)GetValue(LineBrushProperty) ?? SystemColors.GrayTextBrush;
    private Brush Accent => SystemParameters.HighContrast
        ? SystemColors.HighlightBrush : (Brush?)GetValue(AccentProperty) ?? SystemColors.HighlightBrush;
    private IReadOnlyList<SolidColorBrush> NodeBrushes =>
        RelationGraphPalette.GetNodeBrushes((Application.Current as App)?.IsDarkPaletteActive == true);

    internal long? HitNode(Point point)
    {
        if (!new Rect(RenderSize).Contains(point))
        {
            return null;
        }

        Point world = _viewport.ToWorld(point);
        if (_releaseRequested && _drag is { } returning)
        {
            var root = _positions[returning.RootId];
            if ((root.Position - world).Length <= root.GlyphRadius + 2 / _viewport.Scale) return returning.RootId;
            foreach (long movingId in returning.NodeIds)
            {
                var neighbor = _positions[movingId];
                if ((neighbor.Position - world).Length <= neighbor.GlyphRadius + 2 / _viewport.Scale) return movingId;
            }
        }
        Point painted = _paintedViewport.ToView(world);
        if (_activeId is long active && _screen.TryGetValue(active, out RelationGraphScreenNode node) &&
            (node.Position - painted).LengthSquared <= node.Radius * node.Radius)
        {
            return active;
        }
        if (IsOverviewRendering && _rasterBounds.Contains(_paintedViewport.ToView(world)))
        {
            var hit = _paintedIndex!.HitNode(world, 2 / _viewport.Scale, _activeId, _hitCandidates)?.ObjectId;
            return _releaseRequested && hit is long candidate && _drag?.Includes(candidate) == true ? null : hit;
        }

        return RelationGraphCanvasGeometry.HitTest(_visibleNodes, painted, _activeId);
    }


    private RelationGraphScreenNode GetScreenNode(long id)
    {
        if (!_screen.TryGetValue(id, out RelationGraphScreenNode screen))
        {
            RelationGraphLayoutNode node = _paintedPositions[id];
            screen = new RelationGraphScreenNode(id, _paintedViewport.ToView(node.Position),
                _paintedViewport.DisplayRadius(node.GlyphRadius));
            _screen.Add(id, screen);
        }
        return screen;
    }

    internal void Redraw() => Redraw(reference: false);

    internal void Redraw(bool reference, bool zoom = false)
    {
        CancelCameraFrame();
        if (!IsLoaded || !IsVisible)
        {
            return;
        }

        var viewport = new Rect(RenderSize);
        bool retainedCamera = _retainedRasterEdges is not null && _retainedRasterViewport == _viewport &&
            _retainedRasterSize == RenderSize;
        if (!retainedCamera)
        {
            _retainedRasterEdges = null;
        }
        _paintedViewport = _viewport;
        _paintedPositions = _positions;
        _nodeLift = null;
        if (_paintedIndex != _drawingIndex) _ink = [];
        _paintedIndex = _drawingIndex;
        _scene.Transform = _highlight.Transform = Transform.Identity;
        _screen.Clear();
        _visibleIndices.Clear();
        var nodes = _visibleIds;
        nodes.Clear();
        var hitArea = viewport;
        hitArea.Inflate(2, 2);
        bool wasOverview = IsOverviewRendering;
        IsOverviewRendering = false;
        if (_drawingIndex is null)
        {
            nodes.AddRange(_positions.Keys);
        }
        else
        {
            Rect visible = viewport;
            visible.Inflate(26, 26);
            int readableCount = Math.Min(NodeBudget, Math.Max(16, (int)(viewport.Width * viewport.Height / (52 * 52))));
            _drawingIndex.SelectNodes(ToWorldBounds(visible), retainedCamera && !wasOverview ? NodeBudget : readableCount + 1, _visibleIndices);
            IsOverviewRendering = retainedCamera ? wasOverview : _visibleIndices.Count > readableCount;
            if (!IsOverviewRendering)
            {
                // 稀疏视口的点也是矢量，平移时要和边的位图拥有相同的预绘范围。
                if (!UsingGpu && _drag is null)
                {
                    hitArea.Inflate(viewport.Width * RasterMargin, viewport.Height * RasterMargin);
                    var area = ToWorldBounds(hitArea);
                    area.Inflate(_drawingIndex.MaxGlyphRadius, _drawingIndex.MaxGlyphRadius);
                    _visibleIndices.Clear();
                    _drawingIndex.SelectNodes(area, NodeBudget + 1, _visibleIndices);
                    if (_visibleIndices.Count > NodeBudget)
                    {
                        hitArea = viewport;
                        hitArea.Inflate(2, 2);
                        _visibleIndices.Clear();
                        _drawingIndex.SelectNodes(ToWorldBounds(visible), NodeBudget, _visibleIndices);
                    }
                }
                nodes.AddRange(_visibleIndices.Select(index => _drawingIndex.GetNode(index).ObjectId));
            }
        }
        foreach (long? focus in new[] { _activeId, _hoverId })
        {
            if (focus is long id && !nodes.Contains(id))
            {
                nodes.Insert(0, id);
            }
        }
        _paintedNodeArea = hitArea;
        _visibleNodes = nodes.Where(id => _drag?.Includes(id) != true)
            .Select(GetScreenNode).Where(node => hitArea.IntersectsWith(node.Bounds)).Take(NodeBudget).ToArray();
        VectorNodes = _visibleNodes.Length;
        RasterNodes = 0;
        DrawnEdges = 0;
        _paintedEdges.Clear();
        using (DrawingContext drawing = _scene.RenderOpen())
        {
            double fade = RelationGraphCanvasGeometry.SmoothVisibility(_viewport.Scale, 0.08, 2);
            var colors = NodeBrushes;
            if (_drawingIndex is not null)
            {
                if (!TryPrepareGpu(viewport, colors))
                    DrawIndexedScene(drawing, viewport, colors, reference, zoom);
            }
            else if (!DirectGraph || _lanes.Length == 0 || _lanes.Length > EdgeBudget ||
                !TryPrepareGpu(viewport, colors))
            {
                if (UsingGpu) ReleaseGpu();
                Pen ordinary = MakeEdgePen(LineBrush, 0.22 + fade * 0.43);
                Pen source = MakeEdgePen(Accent, 0.28 + fade * 0.5);
                foreach (RelationGraphEdgeLane lane in _lanes)
                {
                    if (!IsMovingEdge(lane) &&
                        DrawEdge(drawing, lane, lane.Edge.Kind == RelationGraphEdgeKind.Derivation ? source : ordinary, viewport))
                    {
                        _paintedEdges.Add(lane);
                        DrawnEdges++;
                    }
                }
            }

            if (!UsingGpu && (!IsOverviewRendering || _dragBitmap is null))
            {
                foreach (RelationGraphScreenNode node in _visibleNodes)
                {
                    Brush fill = SystemParameters.HighContrast ? TextBrush : colors[(int)_nodes[node.ObjectId].Kind];
                    drawing.DrawEllipse(fill, null, node.Position, node.Radius, node.Radius);
                }
            }
        }

        RedrawHighlight();
        RedrawLabels();
        RedrawDragLayer();
        if (_swap is not null) RefreshGpuHover();
    }

    private void RedrawHighlight()
    {
        if (!IsLoaded || !IsVisible)
        {
            return;
        }

        Rect viewport = new(_paintedViewport.ToView(_viewport.ToWorld(new Point())),
            _paintedViewport.ToView(_viewport.ToWorld(new Point(ActualWidth, ActualHeight))));
        using DrawingContext drawing = _highlight.RenderOpen();
        _focusInk.Clear();
        _nodeWeights.Clear();
        _edgeWeights.Clear();
        bool global = _projection?.CenterObjectId is null;
        bool dim = global && _hover.Amount > 0;
        _scene.Opacity = dim && !UsingGpu ? _hover.Opacity(.12) : 1;
        if (dim && (_drag is null || UsingGpu)) DrawGlobalFocus(drawing, viewport);
        var focusPen = MakeEdgePen(Accent, 0.76);
        if (!global && _hoverId is long hover)
        {
            RelationGraphScreenNode hovered = GetScreenNode(hover);
            if (_neighbors is not null && _viewport.Scale >= 0.28)
            {
                foreach (RelationGraphEdgeLane lane in _neighbors[hover].Take(72))
                {
                    if (_paintedEdges.Contains(lane))
                    {
                        DrawEdge(drawing, lane, focusPen, viewport, showArrow: false);
                    }
                }
            }

            if (hovered.Radius >= 1.25 && hover != _projection?.CenterObjectId)
            {
                DrawRing(drawing, hovered, focusPen);
            }
        }

        if (!dim && _drag is null && _activeId is long active && active != _projection?.CenterObjectId &&
            (global || active != _hoverId) && _screen.TryGetValue(active, out RelationGraphScreenNode selected))
        {
            DrawRing(drawing, selected, focusPen);
        }
    }

    private void RedrawLabels()
    {
        using DrawingContext drawing = _labels.RenderOpen();
        _labelInk.Clear();
        _dragInk.Clear();
        DrawnLabels = 0;
        var appearance = RelationGraphCanvasGeometry.LabelAppearance(_viewport.Scale);
        _paintedLabelIds.Clear();
        _dragLabels.Clear();
        // 即使远景不显示标题、点线暂时复用位图，也按当前视角标出局部图中心。
        long? centerId = _projection?.CenterObjectId;
        RelationGraphCenterMark? mark = centerId is long center && _positions.ContainsKey(center)
            ? RelationGraphCenterMark.Create(GetLabelNode(center), RenderSize, _overview) : null;
        if (mark is { } marker) DrawCenterMark(drawing, marker);
        if (LabelBudget > 0 && (UsingGpu || _dragBitmap is not null) && _drag is { IsPrepared: true } drag)
        {
            PrepareDragLabels(drawing, drag, appearance.FontSize, appearance.Opacity);
            return;
        }

        _movingLabels.RenderOpen().Close();
        DragAnchorLabelVisible = false;
        DrawnDragLabels = 0;
        if (LabelBudget == 0 || appearance.Opacity <= 0)
        {
            return;
        }

        Rect viewport = new(RenderSize);
        IEnumerable<long> ids = _positions.Keys;
        _labelIndices.Clear();
        if (_drawingIndex is not null)
        {
            _drawingIndex.SelectLabelNodes(ToWorldBounds(viewport), LabelBudget * 3, _labelIndices);
            ids = _labelIndices.Select(index => _drawingIndex.GetNode(index).ObjectId);
        }
        else if (_positions.Count > LabelBudget)
        {
            // 小图过渡中坐标逐帧改变，还没有持久绘制索引。
            var small = _positions.Values.ToArray();
            var tree = new RelationGraphSpatialTree(small.Select(node => node.Position).ToArray());
            tree.CollectLabels(ToWorldBounds(viewport), LabelBudget * 3, _labelIndices);
            ids = _labelIndices.Select(index => small[index].ObjectId);
        }
        if (_activeId is long active)
        {
            ids = ids.Prepend(active).Distinct();
        }
        RelationGraphScreenNode[] nodes = ids.Select(GetLabelNode).ToArray();
        var occupied = nodes.Select(node => node.Bounds).ToList();
        Typeface typeface = RefreshLabelStyle();
        if (mark is { } visible && centerId is long id)
        {
            var name = GetLabelText(id, _overview ? 44 : 52, typeface);
            name.SetFontWeight(FontWeights.SemiBold);
            var bounds = visible.NameBounds(new Size(name.Width, name.Height));
            if (RelationGraphCanvasGeometry.CanPlaceLabel(viewport, bounds, occupied))
            {
                name.SetForegroundBrush(SystemParameters.HighContrast ? SystemColors.HighlightTextBrush : TextBrush);
                var background = SystemParameters.HighContrast ? SystemColors.HighlightBrush :
                    (Brush?)GetValue(CenterLabelBackgroundProperty) ?? Surface;
                drawing.DrawRoundedRectangle(background, null, bounds, 5, 5);
                AddBox(_labelInk, bounds, background, 5);
                AddName(_labelInk, id, bounds.TopLeft + new Vector(7, 3), name, TextBrush, _overview ? 11 : 13, true);
                drawing.DrawText(name, bounds.TopLeft + new Vector(7, 3));
                occupied.Add(bounds);
                DrawnLabels++;
            }
            occupied.Add(visible.Bounds);
        }

        int attempts = 0;
        int fontSize = (int)Math.Round(appearance.FontSize * 4);
        // 透明度直接交给字形画刷，避免软件模式为每个标题合成一层离屏图像。
        var brushes = new Dictionary<double, Brush>();
        foreach (RelationGraphScreenNode node in nodes)
        {
            if (node.ObjectId == centerId) continue;
            if (DrawnLabels == LabelBudget || ++attempts > LabelBudget * 2)
            {
                break;
            }
            FormattedText text = GetLabelText(node.ObjectId, fontSize, typeface);
            var bounds = RelationGraphCanvasGeometry.LabelBounds(viewport, node.Bounds, text.Width, text.Height);
            if (RelationGraphCanvasGeometry.CanPlaceLabel(viewport, bounds, occupied))
            {
                double alpha = appearance.Opacity * _hover.Opacity(.15, _nodeWeights.GetValueOrDefault(node.ObjectId));
                if (!brushes.TryGetValue(alpha, out var brush))
                    brushes[alpha] = brush = LabelBrush(alpha);
                text.SetForegroundBrush(brush);
                AddName(_labelInk, node.ObjectId, bounds.TopLeft, text, brush, fontSize / 4.0);
                drawing.DrawText(text, bounds.TopLeft);
                occupied.Add(bounds);
                _paintedLabelIds.Add(node.ObjectId);
                DrawnLabels++;
            }
        }
    }

    private Brush CenterBrush => SystemParameters.HighContrast
        ? SystemColors.HighlightBrush : RelationGraphPalette.Center((Application.Current as App)?.IsDarkPaletteActive == true);

    private void DrawCenterMark(DrawingContext drawing, RelationGraphCenterMark mark)
    {
        var color = CenterBrush;
        double thickness = SystemParameters.HighContrast ? 3 : 1.5;
        var outline = new Pen(Surface, thickness + 2);
        AddCircle(_labelInk, mark.Center, mark.Radius, outline);
        AddCircle(_labelInk, mark.Center, mark.Radius, new Pen(color, thickness));
        AddInk(_labelInk, 2, color, mark.Tip, mark.PointerBase - new Vector(4, 0), mark.PointerBase + new Vector(4, 0));
        drawing.DrawEllipse(null, outline, mark.Center, mark.Radius, mark.Radius);
        drawing.DrawEllipse(null, new Pen(color, thickness), mark.Center, mark.Radius, mark.Radius);
        var pointer = new StreamGeometry();
        using (var path = pointer.Open())
        {
            path.BeginFigure(mark.Tip, true, true);
            path.LineTo(mark.PointerBase - new Vector(4, 0), true, false);
            path.LineTo(mark.PointerBase + new Vector(4, 0), true, false);
        }
        pointer.Freeze();
        drawing.DrawGeometry(color, null, pointer);
    }

    private Brush LabelBrush(double opacity)
    {
        if (opacity >= 1) return _labelBrush!;
        var brush = _labelBrush!.CloneCurrentValue();
        brush.Opacity *= opacity;
        brush.Freeze();
        return brush;
    }

    private Typeface RefreshLabelStyle()
    {
        var font = (FontFamily?)TryFindResource("App.Font.Ui") ?? SystemFonts.MessageFontFamily;
        double pixelsPerDip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (!ReferenceEquals(_labelBrush, TextBrush) || _labelDpi != pixelsPerDip)
        {
            _labelCache.Clear();
            _labelBrush = TextBrush;
            _labelDpi = pixelsPerDip;
        }
        return new Typeface(font, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    }

    private FormattedText GetLabelText(long id, int fontSize, Typeface typeface)
    {
        var key = (id, fontSize);
        if (!_labelCache.TryGetValue(key, out FormattedText? text))
        {
            // 同帧可能请求数百个标题，逐个淘汰，避免反向滚动时整批重新排版。
            if (_labelCache.Count == 0) _labelOrder.Clear();
            if (_labelOrder.Count >= 2048) _labelCache.Remove(_labelOrder.Dequeue());
            text = new FormattedText(_nodes[id].Name, CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight, typeface, fontSize / 4.0, _labelBrush!, _labelDpi)
            {
                MaxTextWidth = 160,
                MaxLineCount = 1,
                Trimming = TextTrimming.CharacterEllipsis
            };
            _labelCache[key] = text;
            _labelOrder.Enqueue(key);
        }
        return text;
    }

    private RelationGraphScreenNode GetLabelNode(long id)
    {
        RelationGraphLayoutNode node = _positions[id];
        return new RelationGraphScreenNode(id, _viewport.ToView(node.Position), _viewport.DisplayRadius(node.GlyphRadius));
    }

    private void PrepareDragLabels(DrawingContext drawing, RelationGraphDynamics drag, double fontSize, double opacity)
    {
        // 沿用起拖前已经排好的标题，移动标题跟随与位图同一帧的位置。
        var typeface = RefreshLabelStyle();
        int size = (int)Math.Round(fontSize * 4);
        var title = GetLabelText(drag.RootId, Math.Max(size, 44), typeface);
        title.SetForegroundBrush(_labelBrush!);
        _dragLabels.Add((drag.RootId, title));
        _dragLabelOpacity = opacity;
        var brush = LabelBrush(opacity);
        foreach (long id in _dragLabelSeed.Where(id => id != drag.RootId).Take(LabelBudget - 1))
        {
            FormattedText text = GetLabelText(id, size, typeface);
            text.SetForegroundBrush(brush);
            if (UsesMovingLayer(id))
            {
                _dragLabels.Add((id, text));
            }
            else
            {
                var node = GetLabelNode(id);
                var bounds = RelationGraphCanvasGeometry.LabelBounds(new Rect(RenderSize), node.Bounds, text.Width, text.Height);
                AddName(_labelInk, id, bounds.TopLeft, text, brush, size / 4.0);
                drawing.DrawText(text, bounds.TopLeft);
                DrawnLabels++;
            }
        }
    }

    private void RedrawMovingLabels(RelationGraphDynamics drag)
    {
        using DrawingContext drawing = _movingLabels.RenderOpen();
        _dragInk.Clear();
        DragAnchorLabelVisible = false;
        DrawnDragLabels = 0;
        var viewport = new Rect(RenderSize);
        foreach (var (id, text) in _dragLabels)
        {
            var node = GetLabelNode(id);
            bool anchor = id == drag.RootId;
            if (!viewport.IntersectsWith(node.Bounds) || (!anchor && _dragLabelOpacity <= 0))
            {
                continue;
            }
            var bounds = RelationGraphCanvasGeometry.LabelBounds(viewport, node.Bounds, text.Width, text.Height);
            double x = bounds.X;
            double y = bounds.Y;
            if (anchor)
            {
                x = Math.Clamp(x, 4, Math.Max(4, viewport.Right - text.Width - 4));
                y = Math.Clamp(y, 2, Math.Max(2, viewport.Bottom - text.Height - 2));
                drawing.DrawRoundedRectangle(Surface, null, new Rect(x - 3, y - 1, text.Width + 6, text.Height + 2), 3, 3);
                AddBox(_dragInk, new Rect(x - 3, y - 1, text.Width + 6, text.Height + 2), Surface, 3);
                drawing.DrawText(text, new Point(x, y));
                DragAnchorLabelVisible = true;
            }
            else
            {
                drawing.DrawText(text, new Point(x, y));
            }
            if (_swap is not null)
            {
                double fontSize = Math.Round(RelationGraphCanvasGeometry.LabelAppearance(_viewport.Scale).FontSize * 4) / 4;
                AddName(_dragInk, id, new Point(x, y), text, anchor ? TextBrush : LabelBrush(_dragLabelOpacity),
                    anchor ? Math.Max(11, fontSize) : fontSize);
            }
            DrawnDragLabels++;
        }
    }

    private Pen MakeEdgePen(Brush brush, double opacity)
    {
        Brush tint = brush.CloneCurrentValue();
        tint.Opacity *= SystemParameters.HighContrast ? 1 : opacity;
        var pen = new Pen(tint, 0.9);
        pen.Freeze();
        return pen;
    }

    private bool DrawEdge(DrawingContext drawing, RelationGraphEdgeLane lane, Pen pen, Rect viewport, bool showArrow = true)
    {
        RelationGraphEdge edge = lane.Edge;
        if (!TryGetCurve(lane, viewport, out RelationGraphCurve curve))
        {
            return false;
        }

        if (!showArrow) AddInk(_focusInk, 3, pen.Brush, curve.Start, curve.Control, curve.End, pen.Thickness);
        var line = new StreamGeometry();
        using (StreamGeometryContext path = line.Open())
        {
            AddCurve(path, curve);
        }
        line.Freeze();
        drawing.DrawGeometry(null, pen, line);
        double arrowScale = RelationGraphCanvasGeometry.SmoothVisibility(_viewport.Scale, 0.38, 1.5);
        if (edge.Kind != RelationGraphEdgeKind.Derivation || !showArrow || arrowScale <= 0)
        {
            return true;
        }

        var arrow = new StreamGeometry();
        using (StreamGeometryContext triangle = arrow.Open())
        {
            AddArrow(triangle, curve, arrowScale);
        }
        arrow.Freeze();
        drawing.DrawGeometry(pen.Brush, null, arrow);
        return true;
    }

    private bool TryGetCurve(RelationGraphEdgeLane lane, Rect viewport, out RelationGraphCurve curve)
    {
        RelationGraphCurve? shape = RelationGraphCanvasGeometry.Curve(
            GetScreenNode(lane.Edge.FromObjectId), GetScreenNode(lane.Edge.ToObjectId), lane.Offset);
        curve = shape.GetValueOrDefault();
        return shape.HasValue && viewport.IntersectsWith(curve.Bounds);
    }

    private static void AddCurve(StreamGeometryContext path, RelationGraphCurve curve)
    {
        path.BeginFigure(curve.Start, false, false);
        path.QuadraticBezierTo(curve.Control, curve.End, true, false);
    }

    private static void AddArrow(StreamGeometryContext path, RelationGraphCurve curve, double scale)
    {
        var (left, right) = ArrowWings(curve, scale);
        path.BeginFigure(curve.End, true, true);
        path.LineTo(left, true, false);
        path.LineTo(right, true, false);
    }

    private static (Point Left, Point Right) ArrowWings(RelationGraphCurve curve, double scale)
    {
        Vector direction = curve.End - curve.Control;
        direction.Normalize();
        Point arrowBase = curve.End - direction * (6 * scale);
        var wing = new Vector(-direction.Y, direction.X) * (2.5 * scale);
        return (arrowBase + wing, arrowBase - wing);
    }

    private void DrawRing(DrawingContext drawing, RelationGraphScreenNode node, Pen pen)
    {
        double radius = node.Radius + Math.Clamp(node.Radius * 0.12, 0.7, 1.5);
        AddCircle(_focusInk, node.Position, radius, pen);
        drawing.DrawEllipse(null, pen, node.Position, radius, radius);
    }

}
