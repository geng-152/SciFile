using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SciFile.App.Presentation;
using SciFile.Core.Domain;

namespace SciFile.App.Controls;

internal partial class RelationGraphCanvas
{
    private const int CoverageLevels = 16;
    private const double RasterMargin = .14;
    private const int LineCoverageLevels = 64;
    private const int NodeCoverageOffset = 80;
    private readonly List<int> _overviewEdges = new();
    private int[] _imagePixels = [];
    private (double X, double Y, double Radius, int Color)[] _ink = [];
    private readonly List<int>[] _nodeBands = Enumerable.Range(0, Math.Min(8, Environment.ProcessorCount))
        .Select(_ => new List<int>()).ToArray();
    private int[] _dragBackgroundPixels = [];
    private readonly List<(RelationGraphEdgeLane Lane, RelationGraphScreenNode From, RelationGraphScreenNode To)> _dragCandidates = new();
    private List<(RelationGraphEdgeLane Lane, RelationGraphCurve Curve)> _dragCurves = new();
    private List<(RelationGraphEdgeLane Lane, RelationGraphCurve Curve)> _rasterCurves = new();
    private readonly List<(RelationGraphScreenNode Node, int Color)> _rasterPoints = new();
    private readonly List<(RelationGraphEdgeLane Lane, RelationGraphCurve Curve)> _staticCurves = new();
    private WriteableBitmap? _dragBitmap;
    private WriteableBitmap? _reusableDragBitmap;
    private RasterTarget _dragRaster;
    private RasterTarget? _idleRaster;
    private RasterStrokes _dragStrokes;
    private Rect _rasterBounds;
    private int[]? _overviewPalette;
    private IReadOnlyList<SolidColorBrush>? _paletteColors;
    private Color? _paletteSystemColor;
    private Color _paletteBackground;

    private void DrawIndexedScene(DrawingContext drawing, Rect viewport, IReadOnlyList<SolidColorBrush> colors, bool reference, bool zoom)
    {
        if (viewport.Width <= 0 || viewport.Height <= 0)
        {
            return;
        }

        bool denseDrag = _drag is { IsPrepared: true };
        _rasterBounds = viewport;
        if (!denseDrag || _drag!.NodeCount <= 40)
        {
            _rasterBounds.Inflate(viewport.Width * RasterMargin, viewport.Height * RasterMargin);
        }
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX;
        double scaleY = dpi.DpiScaleY;
        double left = Math.Floor(_rasterBounds.Left * scaleX);
        double top = Math.Floor(_rasterBounds.Top * scaleY);
        int width = (int)(Math.Ceiling(_rasterBounds.Right * scaleX) - left);
        int height = (int)(Math.Ceiling(_rasterBounds.Bottom * scaleY) - top);
        _rasterBounds = new Rect(left / scaleX, top / scaleY, width / scaleX, height / scaleY);
        Rect world = ToWorldBounds(_rasterBounds);
        // 选边与插值仍使用完整的预绘范围。滚轮只写入可视区和两像素保护边，平移越界才补外围。
        var lineBounds = _rasterBounds;
        int insetX = 0, insetY = 0;
        if (zoom && _drag is null && IsOverviewRendering)
        {
            insetX = Math.Max(0, (int)-left - 2);
            insetY = Math.Max(0, (int)-top - 2);
            width -= 2 * insetX;
            height -= 2 * insetY;
            _rasterBounds = new Rect((left + insetX) / scaleX, (top + insetY) / scaleY, width / scaleX, height / scaleY);
        }

        // 一张位图批量绘制原坐标上的全部可见节点。亚像素点按覆盖率淡出。
        bool rasterNodes = IsOverviewRendering;
        if (rasterNodes)
        {
            _visibleIndices.Clear();
            _drawingIndex!.SelectNodes(world, int.MaxValue, _visibleIndices);
            RasterNodes = _visibleIndices.Count;
        }
        int count = width * height;
        if (denseDrag && !_rasterizingDrag && _dragBitmap is not null && _dragBackgroundPixels.Length == count)
            _imagePixels = _dragBackgroundPixels;
        if (_imagePixels.Length < count)
        {
            _imagePixels = new int[count];
        }

        int[] palette = GetOverviewPalette(colors);
        var target = new RasterTarget(_imagePixels, _rasterBounds, dpi, width, height, insetX, insetY, lineBounds);
        RasterStrokes strokes = GetRasterStrokes();
        if (denseDrag && _drag!.NodeCount <= 40 && rasterNodes && TryRestoreDragBackdrop(_drag, target, strokes, palette))
        {
            _paintedEdges.UnionWith(_retainedRasterEdges!);
            DrawnEdges = _paintedEdges.Count;
        }
        else
        {
            PrepareIndexedEdges(world, target, reference);
            bool staticScene = rasterNodes && _drag is null && !reference;
            if (staticScene)
            {
                // 只复用不可变索引对应的坐标、半径和调色板位置，像素覆盖度由本帧计算。
                if (_ink.Length == 0)
                {
                    _ink = new (double, double, double, int)[_positions.Count];
                    for (int i = 0; i < _ink.Length; i++)
                    {
                        var node = _drawingIndex!.GetNode(i);
                        _ink[i] = (node.Position.X, node.Position.Y, node.GlyphRadius,
                            2 + (int)_nodes[node.ObjectId].Kind * CoverageLevels);
                    }
                }
                PaintStaticScene(target, world, palette, strokes);
            }
            else
            {
                Array.Fill(_imagePixels, palette[0], 0, count);
                PaintRasterCurves(_staticCurves, target, strokes);
            }
            if (rasterNodes && !staticScene)
            {
                foreach (int index in _visibleIndices)
                {
                    long id = _drawingIndex!.GetNode(index).ObjectId;
                    if (!UsesMovingLayer(id))
                    {
                        PaintRasterNode(id, target, palette);
                    }
                }
            }
        }

        if (denseDrag)
        {
            _dragFrameGeneration++;
            _idleRaster = null;
            _dragBackgroundPixels = _imagePixels;
            _imagePixels = [];
            int[] pixels = !_rasterizingDrag && _dragBitmap is not null && _dragRaster.Pixels.Length == count
                && !ReferenceEquals(_dragRaster.Pixels, _dragBackgroundPixels) ? _dragRaster.Pixels : new int[count];
            _dragRaster = target with { Pixels = pixels };
            _dragStrokes = strokes;
            _dragBitmap = GetDragBitmap(width, height, dpi);
            drawing.DrawImage(_dragBitmap, _rasterBounds);
            return;
        }

        var image = BitmapSource.Create(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY,
            PixelFormats.Bgr32, null, _imagePixels, width * 4);
        image.Freeze();
        drawing.DrawImage(image, _rasterBounds);
        _idleRaster = target;
    }

    private readonly List<int> _patchNodes = [];

    private bool TryRestoreDragBackdrop(RelationGraphDynamics drag, RasterTarget target, RasterStrokes strokes, int[] palette)
    {
        if (_idleRaster is not { } idle || _retainedRasterEdges is not { } retained ||
            idle.Bounds != target.Bounds || !idle.Dpi.Equals(target.Dpi))
        {
            return false;
        }

        Rect patch = Rect.Empty;
        foreach (long id in MovingLayerIds(drag))
        {
            patch.Union(OriginalNode(id).Bounds);
        }
        foreach (RelationGraphEdgeLane lane in _dragLanes)
        {
            var from = OriginalNode(lane.Edge.FromObjectId);
            var to = OriginalNode(lane.Edge.ToObjectId);
            if (RelationGraphCanvasGeometry.Curve(from, to, lane.Offset) is { } curve)
            {
                patch.Union(Rect.Intersect(curve.Bounds, target.Bounds));
            }
        }
        patch.Inflate(6, 6);
        patch.Intersect(target.Bounds);
        if (patch.IsEmpty || patch.Width * patch.Height > target.Bounds.Width * target.Bounds.Height / 4)
        {
            return false;
        }

        double scaleX = target.Dpi.DpiScaleX;
        double scaleY = target.Dpi.DpiScaleY;
        int left = (int)Math.Floor((patch.Left - target.Bounds.X) * scaleX);
        int top = (int)Math.Floor((patch.Top - target.Bounds.Y) * scaleY);
        int width = Math.Min(target.Width, (int)Math.Ceiling((patch.Right - target.Bounds.X) * scaleX)) - left;
        int height = Math.Min(target.Height, (int)Math.Ceiling((patch.Bottom - target.Bounds.Y) * scaleY)) - top;
        Rect bounds = new(target.Bounds.X + left / scaleX, target.Bounds.Y + top / scaleY, width / scaleX, height / scaleY);
        var spot = new RasterTarget(new int[width * height], bounds, target.Dpi, width, height);
        Array.Fill(spot.Pixels, palette[0]);
        _staticCurves.Clear();
        foreach (RelationGraphEdgeLane lane in retained)
        {
            if (!IsMovingEdge(lane) && TryGetCurve(lane, bounds, out RelationGraphCurve curve))
            {
                _staticCurves.Add((lane, curve));
            }
        }
        PaintRasterCurves(_staticCurves, spot, strokes);

        Rect world = ToWorldBounds(bounds);
        world.Inflate(_drawingIndex!.MaxGlyphRadius, _drawingIndex.MaxGlyphRadius);
        _patchNodes.Clear();
        _drawingIndex.SelectNodes(world, int.MaxValue, _patchNodes);
        foreach (int index in _patchNodes)
        {
            long id = _drawingIndex.GetNode(index).ObjectId;
            if (!UsesMovingLayer(id))
            {
                PaintRasterNode(id, spot, palette);
            }
        }
        // 点线未覆盖的背景直接沿用起拖前的原生像素。
        if (!ReferenceEquals(idle.Pixels, target.Pixels))
        {
            Array.Copy(idle.Pixels, target.Pixels, target.Width * target.Height);
        }
        for (int row = 0; row < height; row++)
        {
            Array.Copy(spot.Pixels, row * width, target.Pixels, (top + row) * target.Width + left, width);
        }
        return true;

        RelationGraphScreenNode OriginalNode(long id)
        {
            RelationGraphScreenNode node = GetScreenNode(id);
            return drag.Includes(id) ? node with { Position = _paintedViewport.ToView(drag.OriginOf(id)) } : node;
        }
    }

    private WriteableBitmap GetDragBitmap(int width, int height, DpiScale dpi)
    {
        if (_reusableDragBitmap is not { } bitmap || bitmap.PixelWidth != width || bitmap.PixelHeight != height ||
            bitmap.DpiX != dpi.PixelsPerInchX || bitmap.DpiY != dpi.PixelsPerInchY)
        {
            bitmap = new WriteableBitmap(width, height, dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Bgr32, null);
            _reusableDragBitmap = bitmap;
        }
        return bitmap;
    }

    private void WarmDragBitmap()
    {
        if (!IsLoaded || _drawingIndex is null || _drag is not null || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        var bitmap = GetDragBitmap((int)Math.Ceiling(ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(ActualHeight * dpi.DpiScaleY), dpi);
        if (bitmap.TryLock(new Duration(TimeSpan.Zero)))
        {
            bitmap.Unlock();
        }
    }


    private void PaintRasterNode(long id, RasterTarget target, int[] palette)
    {
        RelationGraphLayoutNode node = _positions[id];
        var projected = new RelationGraphScreenNode(id, _paintedViewport.ToView(node.Position),
            _paintedViewport.DisplayRadius(node.GlyphRadius));
        PaintRasterNode(projected, 2 + (int)_nodes[id].Kind * CoverageLevels, target, palette);
    }

    private static void PaintRasterNode(RelationGraphScreenNode node, int paletteOffset, RasterTarget target, int[] palette)
    {
        double radius = node.Radius * target.Dpi.DpiScaleX;
        Point screen = node.Position;
        if (!target.Bounds.Contains(screen) && (radius < 0.5 || !target.Bounds.IntersectsWith(node.Bounds)))
        {
            return;
        }
        double x = (screen.X - target.Bounds.X) * target.Dpi.DpiScaleX;
        double y = (screen.Y - target.Bounds.Y) * target.Dpi.DpiScaleY;
        PlotOverviewNode(x, y, radius, paletteOffset, target, palette);
    }

    private bool PaintDenseDrag(RelationGraphDynamics drag, WriteableBitmap bitmap, bool allowBackground)
    {
        RasterTarget target = _dragRaster;
        long started = Stopwatch.GetTimestamp();
        _dragCandidates.Clear();
        foreach (RelationGraphEdgeLane lane in _dragLanes)
        {
            var from = GetScreenNode(lane.Edge.FromObjectId);
            var to = GetScreenNode(lane.Edge.ToObjectId);
            var bounds = new Rect(from.Position, to.Position);
            if (lane.Offset != 0)
            {
                bounds.Inflate(Math.Abs(lane.Offset), Math.Abs(lane.Offset));
            }
            if (target.Bounds.IntersectsWith(bounds))
            {
                _dragCandidates.Add((lane, from, to));
            }
        }
        long culled = Stopwatch.GetTimestamp();
        _dragCurves.Clear();
        foreach (var (lane, from, to) in _dragCandidates)
        {
            if (RelationGraphCanvasGeometry.Curve(from, to, lane.Offset) is { } curve)
            {
                _dragCurves.Add((lane, curve));
            }
        }
        long generated = Stopwatch.GetTimestamp();
        double cullingMs = Stopwatch.GetElapsedTime(started, culled).TotalMilliseconds;
        double geometryMs = Stopwatch.GetElapsedTime(culled, generated).TotalMilliseconds;
        int[] palette = GetOverviewPalette(NodeBrushes);
        if (allowBackground && _dragCurves.Count >= 280)
        {
            // 至多一帧在后台工作。交换缓冲区，避免每帧分配上千条曲线的大数组。
            (_rasterCurves, _dragCurves) = (_dragCurves, _rasterCurves);
            _rasterPoints.Clear();
            if (IsOverviewRendering)
            {
                foreach (long id in MovingLayerIds(drag))
                {
                    _rasterPoints.Add((GetScreenNode(id), 2 + (int)_nodes[id].Kind * CoverageLevels));
                }
            }
            _ = RasterizeDragFrameAsync(drag, bitmap, target, _dragStrokes, _dragBackgroundPixels,
                _rasterCurves, _rasterPoints, palette, cullingMs, geometryMs, _dragFrameGeneration);
            return false;
        }

        Array.Copy(_dragBackgroundPixels, target.Pixels, target.Width * target.Height);
        PaintRasterCurves(_dragCurves, target, _dragStrokes);
        if (IsOverviewRendering)
        {
            foreach (long id in MovingLayerIds(drag))
            {
                PaintRasterNode(id, target, palette);
            }
        }
        long uploadStarted = Stopwatch.GetTimestamp();
        bool submitted = SubmitDragBitmap(bitmap, target);
        LastDragUploadMs = Stopwatch.GetElapsedTime(uploadStarted).TotalMilliseconds;
        LastDragRasterWork = (cullingMs, geometryMs, Stopwatch.GetElapsedTime(generated).TotalMilliseconds);
        return submitted;
    }

    private async Task RasterizeDragFrameAsync(RelationGraphDynamics drag, WriteableBitmap bitmap, RasterTarget target,
        RasterStrokes strokes, int[] background, List<(RelationGraphEdgeLane Lane, RelationGraphCurve Curve)> curves,
        List<(RelationGraphScreenNode Node, int Color)> nodes, int[] palette, double cullingMs, double geometryMs, int generation)
    {
        // 渲染中复用上一张画面，指针仍接收最新位置。只允许一帧后台工作，省去积压的中间帧。
        _rasterizingDrag = true;
        try
        {
            double rasterMs = await Task.Run(() =>
            {
                long started = Stopwatch.GetTimestamp();
                Array.Copy(background, target.Pixels, target.Width * target.Height);
                PaintRasterCurves(curves, target, strokes);
                foreach (var (node, color) in nodes)
                {
                    PaintRasterNode(node, color, target, palette);
                }
                return Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            });

            if (generation != _dragFrameGeneration)
            {
                return;
            }
            long uploadStarted = Stopwatch.GetTimestamp();
            if (SubmitDragBitmap(bitmap, target))
            {
                LastDragUploadMs = Stopwatch.GetElapsedTime(uploadStarted).TotalMilliseconds;
                LastDragRasterWork = (cullingMs, geometryMs, rasterMs + LastDragUploadMs);
                PublishRasterDragFrame(drag);
            }
        }
        finally
        {
            _rasterizingDrag = false;
        }
    }

    private static bool SubmitDragBitmap(WriteableBitmap bitmap, RasterTarget target)
    {
        if (!bitmap.TryLock(new Duration(TimeSpan.Zero)))
        {
            return false;
        }

        try
        {
            if (bitmap.BackBufferStride == target.Width * sizeof(int))
            {
                Marshal.Copy(target.Pixels, 0, bitmap.BackBuffer, target.Width * target.Height);
            }
            else
            {
                for (int row = 0; row < target.Height; row++)
                {
                    Marshal.Copy(target.Pixels, row * target.Width, bitmap.BackBuffer + row * bitmap.BackBufferStride, target.Width);
                }
            }
            bitmap.AddDirtyRect(new Int32Rect(0, 0, target.Width, target.Height));
            return true;
        }
        finally
        {
            bitmap.Unlock();
        }
    }

    private void PaintStaticScene(RasterTarget target, Rect world, int[] palette, RasterStrokes strokes)
    {
        var view = _paintedViewport;
        var tree = _drawingIndex!;
        var ink = _ink;
        int bands = _visibleIndices.Count >= 12000 || _staticCurves.Count >= 1800
            ? _nodeBands.Length : _staticCurves.Count >= 320 ? Math.Min(4, _nodeBands.Length) : 1;
        double scaleX = target.Dpi.DpiScaleX, scaleY = target.Dpi.DpiScaleY;
        if (bands == 1) PaintRows(0);
        else Parallel.For(0, bands, PaintRows);

        void PaintRows(int band)
        {
            // 分区边界也固定在原始像素网格上，避免裁剪后端点跨区改变覆盖度。
            int fullHeight = target.Height + 2 * target.InsetY;
            int first = Math.Max(0, fullHeight * band / bands - target.InsetY);
            int end = Math.Min(target.Height, fullHeight * (band + 1) / bands - target.InsetY);
            if (first >= end) return;
            // 清底、连线和节点同属一个分区，避免每帧重复调度和等待全部连线结束。
            Array.Fill(target.Pixels, palette[0], first * target.Width, (end - first) * target.Width);
            PaintCurveBand(_staticCurves, target, strokes, first, end - 1);
            List<int> indices = _visibleIndices;
            if (bands > 1)
            {
                // 相邻分区都查询跨界圆点，保持空间树遍历顺序，各自只写本区像素行。
                double margin = tree.MaxGlyphRadius * view.Scale * scaleX + 1;
                double top = (target.Bounds.Top + (first - margin) / scaleY - view.Offset.Y) / view.Scale;
                double bottom = (target.Bounds.Top + (end + margin) / scaleY - view.Offset.Y) / view.Scale;
                var slice = Rect.Intersect(world, new Rect(world.Left, top, world.Width, bottom - top));
                if (slice.IsEmpty) return;
                indices = _nodeBands[band];
                indices.Clear();
                tree.SelectNodes(slice, int.MaxValue, indices);
            }
            foreach (int index in indices)
            {
                ref readonly var point = ref ink[index];
                double x = (point.X * view.Scale + view.Offset.X - target.LineBounds.X) * scaleX - target.InsetX;
                double y = (point.Y * view.Scale + view.Offset.Y - target.LineBounds.Y) * scaleY - target.InsetY;
                double radius = point.Radius * view.Scale * scaleX;
                if (x < -radius - 1 || x > target.Width + radius + 1 || y < first - radius - 1 || y > end + radius + 1) continue;
                PlotOverviewNode(x, y, radius,
                    point.Color, target, palette, first, end);
            }
        }
    }

    private static void PlotOverviewNode(double x, double y, double radius, int paletteOffset, RasterTarget target,
        int[] palette, int firstRow = 0, int endRow = int.MaxValue)
    {
        int width = target.Width;
        int height = target.Height;
        if (radius < 0.5)
        {
            int column = Math.Clamp((int)x, 0, width - 1);
            int row = Math.Clamp((int)y, 0, height - 1);
            if (row < firstRow || row >= endRow) return;
            int coverage = Math.Clamp((int)Math.Round(Math.PI * radius * radius * CoverageLevels), 3, CoverageLevels);
            PaintOverviewPixel(target.Pixels, row * width + column, paletteOffset, coverage, palette);
            return;
        }

        int left = Math.Max(0, (int)Math.Floor(x - radius - 0.5));
        int right = Math.Min(width - 1, (int)Math.Floor(x + radius + 0.5));
        int top = Math.Max(firstRow, (int)Math.Floor(y - radius - 0.5));
        int bottom = Math.Min(Math.Min(height, endRow) - 1, (int)Math.Floor(y + radius + 0.5));
        for (int row = top; row <= bottom; row++)
        {
            double dy = y - row - 0.5;
            for (int column = left; column <= right; column++)
            {
                double dx = x - column - 0.5;
                double distance = Math.Sqrt(dx * dx + dy * dy);
                int coverage = Math.Clamp((int)((radius + 0.5 - distance) * CoverageLevels), 0, CoverageLevels);
                if (coverage > 0)
                {
                    PaintOverviewPixel(target.Pixels, row * width + column, paletteOffset, coverage, palette);
                }
            }
        }
    }

    private static void PaintOverviewPixel(int[] pixels, int pixel, int paletteOffset, int coverage, int[] palette)
    {
        if (NodeCoverageOffset + coverage > (pixels[pixel] >>> 24))
        {
            pixels[pixel] = palette[paletteOffset + coverage - 1];
        }
    }

    private int[] GetOverviewPalette(IReadOnlyList<SolidColorBrush> colors)
    {
        Color? systemColor = SystemParameters.HighContrast ? SystemColors.WindowTextColor : null;
        Color background = (Surface as SolidColorBrush)?.Color ?? SystemColors.WindowColor;
        if (_overviewPalette is not null && ReferenceEquals(_paletteColors, colors) && _paletteSystemColor == systemColor &&
            _paletteBackground == background)
        {
            return _overviewPalette;
        }

        var palette = new int[2 + colors.Count * CoverageLevels];
        palette[0] = Blend(background, background, CoverageLevels);
        for (int i = 0; i < colors.Count; i++)
        {
            Color color = systemColor ?? colors[i].Color;
            for (int coverage = 1; coverage <= CoverageLevels; coverage++)
            {
                // Bgr32 忽略高字节，绘制中用它保留该像素的覆盖度。
                palette[1 + i * CoverageLevels + coverage] = Blend(background, color, coverage) |
                    ((NodeCoverageOffset + coverage) << 24);
            }
        }
        _paletteColors = colors;
        _paletteSystemColor = systemColor;
        _paletteBackground = background;
        return _overviewPalette = palette;
    }

    private static int Blend(Color start, Color end, int coverage, int levels = CoverageLevels)
    {
        int red = (start.R * (levels - coverage) + end.R * coverage) / levels;
        int green = (start.G * (levels - coverage) + end.G * coverage) / levels;
        int blue = (start.B * (levels - coverage) + end.B * coverage) / levels;
        return (red << 16) | (green << 8) | blue;
    }

    private RasterStrokes GetRasterStrokes()
    {
        double fade = RelationGraphCanvasGeometry.SmoothVisibility(_viewport.Scale, 0.08, 2);
        double marker = RelationGraphCanvasGeometry.SmoothVisibility(_viewport.Scale, 0.38, 1.5);
        Color background = (Surface as SolidColorBrush)?.Color ?? SystemColors.WindowColor;
        Color ordinary = (LineBrush as SolidColorBrush)?.Color ?? SystemColors.WindowTextColor;
        Color source = (Accent as SolidColorBrush)?.Color ?? SystemColors.HighlightColor;
        double ordinaryOpacity = IsOverviewRendering ? 0.14 + 0.22 * fade : 0.25 + 0.36 * fade;
        double sourceOpacity = IsOverviewRendering ? 0.20 + 0.23 * fade : 0.31 + 0.37 * fade;
        return new RasterStrokes(CoverageRamp(background, ordinary, ordinaryOpacity),
            CoverageRamp(background, source, sourceOpacity), marker);
    }

    private static int[] CoverageRamp(Color background, Color stroke, double opacity)
    {
        var colors = new int[CoverageLevels + 1];
        for (int coverage = 1; coverage <= CoverageLevels; coverage++)
        {
            int level = (int)Math.Round(coverage * (SystemParameters.HighContrast ? 1 : opacity) *
                (LineCoverageLevels / CoverageLevels));
            colors[coverage] = Blend(background, stroke, level, LineCoverageLevels) | (level << 24);
        }
        return colors;
    }

    private void PrepareIndexedEdges(Rect world, RasterTarget target, bool reference)
    {
        _staticCurves.Clear();
        if (_retainedRasterEdges is { } retained && _retainedRasterViewport == _paintedViewport &&
            _retainedRasterSize == RenderSize)
        {
            foreach (RelationGraphEdgeLane lane in retained)
            {
                if (!IsMovingEdge(lane))
                {
                    AddStaticCurve(lane);
                }
                _paintedEdges.Add(lane);
            }
            DrawnEdges = _paintedEdges.Count;
            return;
        }

        _overviewEdges.Clear();
        _drawingIndex!.SelectEdges(world, EdgeBudget, _overviewEdges);
        foreach (int index in _overviewEdges)
        {
            RelationGraphEdgeLane lane = _lanes[index];
            if (!reference && _drag is null)
            {
                if (!_drawingIndex.TryProjectEdge(index, lane.Offset, _paintedViewport, target.LineBounds, out var curve)) continue;
                _staticCurves.Add((lane, curve));
            }
            else if (!IsMovingEdge(lane) && !AddStaticCurve(lane))
            {
                continue;
            }
            _paintedEdges.Add(lane);
            DrawnEdges++;
        }
        if (_drag is { IsPrepared: true })
        {
            _dragLanes = _paintedEdges.Where(IsMovingEdge).ToArray();
        }

        bool AddStaticCurve(RelationGraphEdgeLane lane)
        {
            if (!TryGetCurve(lane, target.Bounds, out RelationGraphCurve curve))
            {
                return false;
            }
            _staticCurves.Add((lane, curve));
            return true;
        }
    }

    private static void PaintRasterCurves(List<(RelationGraphEdgeLane Lane, RelationGraphCurve Curve)> curves,
        RasterTarget target, RasterStrokes strokes)
    {
        int bands = curves.Count >= 320 ? Math.Min(curves.Count >= 1800 ? 8 : 4, Environment.ProcessorCount) : 1;
        if (bands == 1)
        {
            PaintBand(0);
        }
        else
        {
            // 各分区只往自己的像素行写入，静止与移动连线走相同的着色与覆盖度计算。
            Parallel.For(0, bands, PaintBand);
        }

        void PaintBand(int band)
        {
            int firstRow = target.Height * band / bands;
            int lastRow = target.Height * (band + 1) / bands - 1;
            if (firstRow <= lastRow) PaintCurveBand(curves, target, strokes, firstRow, lastRow);
        }
    }

    private static void PaintCurveBand(List<(RelationGraphEdgeLane Lane, RelationGraphCurve Curve)> curves,
        RasterTarget target, RasterStrokes strokes, int firstRow, int lastRow)
    {
        double top = target.Bounds.Y + firstRow / target.Dpi.DpiScaleY;
        double bottom = target.Bounds.Y + (lastRow + 1) / target.Dpi.DpiScaleY;
        var clip = new Rect(target.Bounds.X, top, target.Bounds.Width, bottom - top);
        double pad = strokes.Marker * 6;
        foreach (ref readonly var entry in CollectionsMarshal.AsSpan(curves))
        {
            ref readonly var curve = ref entry.Curve;
            if (Math.Max(curve.Start.Y, Math.Max(curve.Control.Y, curve.End.Y)) >= top - pad &&
                Math.Min(curve.Start.Y, Math.Min(curve.Control.Y, curve.End.Y)) <= bottom + pad)
            {
                PaintRasterCurve(entry.Lane, curve, target, strokes, clip, firstRow, lastRow);
            }
        }
    }

    private static void PaintRasterCurve(RelationGraphEdgeLane lane, RelationGraphCurve curve,
        RasterTarget target, RasterStrokes strokes, Rect clip, int firstRow, int lastRow)
    {
        bool directed = lane.Edge.Kind == RelationGraphEdgeKind.Derivation;
        int[] color = directed ? strokes.Source : strokes.Ordinary;
        bool endVisible = target.LineBounds.Contains(curve.End);
        if (lane.Offset == 0)
        {
            PlotRasterLine(target, curve.Start, curve.End, color, clip, firstRow, lastRow);
        }
        else
        {
            Point from = curve.Start;
            for (int part = 1; part <= 4; part++)
            {
                double t = part / 4.0, s = 1 - t;
                Point to = new(curve.Start.X * s * s + 2 * curve.Control.X * s * t + curve.End.X * t * t,
                    curve.Start.Y * s * s + 2 * curve.Control.Y * s * t + curve.End.Y * t * t);
                PlotRasterLine(target, from, to, color, clip, firstRow, lastRow);
                from = to;
            }
        }
        if (directed && strokes.Marker > 0 && endVisible)
        {
            var (left, right) = ArrowWings(curve, strokes.Marker);
            PlotRasterLine(target, curve.End, left, color, clip, firstRow, lastRow);
            PlotRasterLine(target, curve.End, right, color, clip, firstRow, lastRow);
        }
    }

    private static void PlotRasterLine(RasterTarget target, Point from, Point to, int[] colors,
        Rect clip, int firstRow, int lastRow)
    {
        var bounds = target.LineBounds;
        if (!RelationGraphCanvasGeometry.ClipSegment(bounds, ref from, ref to))
        {
            return;
        }
        if (Math.Max(from.Y, to.Y) < clip.Top || Math.Min(from.Y, to.Y) > clip.Bottom)
        {
            return;
        }
        int right = target.Width + 2 * target.InsetX - 1;
        int bottom = target.Height + 2 * target.InsetY - 1;
        double x = Math.Clamp((from.X - bounds.X) * target.Dpi.DpiScaleX - 0.5, 0, right);
        double y = Math.Clamp((from.Y - bounds.Y) * target.Dpi.DpiScaleY - 0.5, 0, bottom);
        double endX = Math.Clamp((to.X - bounds.X) * target.Dpi.DpiScaleX - 0.5, 0, right);
        double endY = Math.Clamp((to.Y - bounds.Y) * target.Dpi.DpiScaleY - 0.5, 0, bottom);
        bool steep = Math.Abs(endY - y) > Math.Abs(endX - x);
        int majorStride = steep ? target.Width : 1;
        int minorStride = steep ? 1 : target.Width;
        if (steep)
        {
            (x, y) = (y, x);
            (endX, endY) = (endY, endX);
        }
        if (x > endX)
        {
            (x, endX) = (endX, x);
            (y, endY) = (endY, y);
        }
        if (endX - x < 0.35)
        {
            return;
        }

        const int subpixelBits = 12;
        const int subpixelUnit = 1 << subpixelBits;
        double slope = (endY - y) / (endX - x);
        int originalFirst = (int)Math.Round(x);
        int first = originalFirst;
        int last = (int)Math.Round(endX);
        int increment = (int)Math.Round(slope * subpixelUnit);
        int minor = (int)Math.Round((y + slope * (first - x)) * subpixelUnit);
        // 在量化后再移原点，保留半像素舍入与斜线的亚像素相位。
        int shift = steep ? target.InsetY : target.InsetX;
        originalFirst -= shift;
        first -= shift;
        last -= shift;
        minor -= (steep ? target.InsetX : target.InsetY) * subpixelUnit;
        if (steep)
        {
            first = Math.Max(first, firstRow);
            last = Math.Min(last, lastRow);
        }
        else if (increment != 0)
        {
            // 保留原线的插值相位，只缩短像素循环，分区边界仍用同一套覆盖度。
            double a = ((firstRow - 0.5) * subpixelUnit - minor) / increment;
            double b = ((lastRow + 0.5) * subpixelUnit - minor) / increment;
            first = Math.Max(first, originalFirst + (int)Math.Floor(Math.Min(a, b)));
            last = Math.Min(last, originalFirst + (int)Math.Ceiling(Math.Max(a, b)));
        }
        if (!steep)
        {
            first = Math.Max(0, first);
            last = Math.Min(target.Width - 1, last);
        }
        minor += (first - originalFirst) * increment;
        int minorStart = steep ? 0 : firstRow;
        int minorLength = steep ? target.Width : lastRow - firstRow + 1;
        int majorPixel = first * majorStride;
        int[] pixels = target.Pixels;
        for (int major = first; major <= last; major++, majorPixel += majorStride, minor += increment)
        {
            int minorPixel = (minor + subpixelUnit / 2) >> subpixelBits;
            if ((uint)(minorPixel - minorStart) < (uint)minorLength)
            {
                int distance = Math.Abs(minor - (minorPixel << subpixelBits));
                int coverage = CoverageLevels - ((distance * CoverageLevels) >> subpixelBits);
                int color = colors[coverage];
                int pixel = majorPixel + minorPixel * minorStride;
                // 交汇处保留覆盖度更高的线，圆点的优先级始终高于线条。
                if ((uint)color > (uint)pixels[pixel])
                {
                    pixels[pixel] = color;
                }
            }
        }
    }

    private readonly record struct RasterTarget(int[] Pixels, Rect Bounds, DpiScale Dpi, int Width, int Height,
        int InsetX = 0, int InsetY = 0, Rect FullBounds = default)
    {
        public Rect LineBounds => InsetX == 0 && InsetY == 0 ? Bounds : FullBounds;
    }
    private readonly record struct RasterStrokes(int[] Ordinary, int[] Source, double Marker);

    private Rect ToWorldBounds(Rect view) => new(_viewport.ToWorld(view.TopLeft), _viewport.ToWorld(view.BottomRight));
}
