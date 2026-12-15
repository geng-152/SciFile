using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;

namespace SciFile.App.Services;

internal static class SvgPreviewRenderer
{
    private const int MaxShapes = 20_000;
    private const int MaxDepth = 128;
    private const int MaxPathCharacters = 256 * 1024;
    private const int MaxTotalPathCharacters = 2 * 1024 * 1024;
    private const string TooComplex = "SVG 图形超过预览复杂度上限";

    private readonly record struct Style(Brush? Fill, Pen? Stroke);

    internal static PreviewOutcome Load(string path, int? thumbnailEdge, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true,
                MaxCharactersInDocument = PreviewService.MaxSvgPreviewBytes,
            };
            var group = new DrawingGroup();

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.Length > PreviewService.MaxSvgPreviewBytes)
                {
                    return new(null, null, "SVG 超过 15 MiB 图形预览上限");
                }

                using var reader = XmlReader.Create(stream, settings);
                if (reader.MoveToContent() != XmlNodeType.Element ||
                    !string.Equals(reader.LocalName, "svg", StringComparison.OrdinalIgnoreCase))
                {
                    return new(null, null, "SVG 图片的格式不正确");
                }

                if (!ReadDrawing(reader, group, cancellationToken))
                {
                    return new(null, null, TooComplex);
                }

                if (stream.Length > PreviewService.MaxSvgPreviewBytes)
                {
                    return new(null, null, "SVG 超过 15 MiB 图形预览上限");
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            Rect bounds = group.Bounds;
            if (bounds.IsEmpty || !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) ||
                bounds.Width <= 0 || bounds.Height <= 0)
            {
                return new(null, null, "SVG 中没有可绘制的基础图形");
            }

            return new(Render(group, bounds, thumbnailEdge), null, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return new(null, null, "SVG 图形预览失败");
        }
    }

    private static bool ReadDrawing(XmlReader reader, DrawingGroup group, CancellationToken cancellationToken)
    {
        var styles = new Stack<Style>();
        int shapes = 0;
        int pathCharacters = 0;
        do
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.Depth >= MaxDepth) return false;
            if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == styles.Count - 1)
            {
                styles.Pop();
            }

            // Only children of supported SVG/group elements participate, as in the original renderer.
            if (reader.NodeType != XmlNodeType.Element || reader.Depth != styles.Count) continue;

            string name = reader.LocalName.ToLowerInvariant();
            Style inherited = styles.TryPeek(out Style parent) ? parent : default;
            if (name is "svg" or "g")
            {
                if (!reader.IsEmptyElement)
                {
                    Style style = ReadStyle(reader, inherited, name);
                    styles.Push(style with { Fill = style.Fill ?? Brushes.Black });
                }
                continue;
            }

            if (name is not ("path" or "rect" or "circle" or "ellipse" or "line" or "polyline" or "polygon")) continue;
            if (++shapes > MaxShapes) return false;

            string? pathData = name switch
            {
                "path" => reader.GetAttribute("d"),
                "polyline" or "polygon" => reader.GetAttribute("points"),
                _ => null,
            };
            if (pathData is not null)
            {
                pathCharacters += pathData.Length;
                if (pathData.Length > MaxPathCharacters || pathCharacters > MaxTotalPathCharacters) return false;
            }

            Style shape = ReadStyle(reader, inherited, name);
            AddShape(reader, group, name, pathData, shape.Fill, shape.Stroke);
        } while (reader.Read());

        return true;
    }

    private static Style ReadStyle(XmlReader reader, Style inherited, string name) => new(
        ParseSvgBrush(reader.GetAttribute("fill"), inherited.Fill, name == "svg" ? Brushes.Black : null),
        ParseSvgPen(reader.GetAttribute("stroke"), reader.GetAttribute("stroke-width"), inherited.Stroke));

    private static BitmapSource Render(DrawingGroup group, Rect bounds, int? thumbnailEdge)
    {
        int maxWidth = thumbnailEdge ?? 1200;
        int maxHeight = thumbnailEdge ?? 900;
        double scale = Math.Min(1, Math.Min(maxWidth / bounds.Width, maxHeight / bounds.Height));
        double width = Math.Min(maxWidth, Math.Max(1, bounds.Width * scale));
        double height = Math.Min(maxHeight, Math.Max(1, bounds.Height * scale));
        group.Freeze();
        var drawingImage = new DrawingImage(group);
        var visual = new DrawingVisual();
        using (DrawingContext dc = visual.RenderOpen())
        {
            dc.DrawImage(drawingImage, new Rect(0, 0, width, height));
        }
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(height), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private static void AddShape(XmlReader reader, DrawingGroup group, string name, string? pathData, Brush? fill, Pen? stroke)
    {
        Geometry? geo = null;
        try
        {
            switch (name)
            {
                case "path":
                    string? d = pathData;
                    if (!string.IsNullOrWhiteSpace(d)) geo = Geometry.Parse(d);
                    break;
                case "rect":
                    double rx = ParseDoubleAttr(reader, "x", 0);
                    double ry = ParseDoubleAttr(reader, "y", 0);
                    double rw = ParseDoubleAttr(reader, "width", 0);
                    double rh = ParseDoubleAttr(reader, "height", 0);
                    double corner = ParseDoubleAttr(reader, "rx", 0);
                    if (rw > 0 && rh > 0) geo = new RectangleGeometry(new Rect(rx, ry, rw, rh), corner, corner);
                    break;
                case "circle":
                    double cx = ParseDoubleAttr(reader, "cx", 0);
                    double cy = ParseDoubleAttr(reader, "cy", 0);
                    double cr = ParseDoubleAttr(reader, "r", 0);
                    if (cr > 0) geo = new EllipseGeometry(new Point(cx, cy), cr, cr);
                    break;
                case "ellipse":
                    double ex = ParseDoubleAttr(reader, "cx", 0);
                    double ey = ParseDoubleAttr(reader, "cy", 0);
                    double erx = ParseDoubleAttr(reader, "rx", 0);
                    double ery = ParseDoubleAttr(reader, "ry", 0);
                    if (erx > 0 && ery > 0) geo = new EllipseGeometry(new Point(ex, ey), erx, ery);
                    break;
                case "line":
                    geo = new LineGeometry(
                        new Point(ParseDoubleAttr(reader, "x1", 0), ParseDoubleAttr(reader, "y1", 0)),
                        new Point(ParseDoubleAttr(reader, "x2", 0), ParseDoubleAttr(reader, "y2", 0)));
                    fill = null;
                    stroke ??= new Pen(Brushes.Black, 1);
                    break;
                case "polyline":
                case "polygon":
                    PointCollection pts = ParsePoints(pathData);
                    if (pts.Count >= 2)
                    {
                        var fig = new PathFigure { StartPoint = pts[0], IsClosed = name == "polygon" };
                        foreach (Point p in pts.Skip(1)) fig.Segments.Add(new LineSegment(p, true));
                        geo = new PathGeometry([fig]);
                    }
                    break;
            }
        }
        catch
        {
            return;
        }

        if (geo is not null)
        {
            group.Children.Add(new GeometryDrawing(fill, stroke, geo));
        }
    }

    private static Brush? ParseSvgBrush(string? raw, Brush? inherited, Brush? defaultIfNull = null)
    {
        if (string.IsNullOrWhiteSpace(raw)) return inherited ?? defaultIfNull;
        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "none", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            if (BrushConverterInstance.ConvertFromString(trimmed) is Brush b)
            {
                b.Freeze();
                return b;
            }
        }
        catch
        {
        }
        return inherited ?? defaultIfNull;
    }

    private static Pen? ParseSvgPen(string? strokeAttr, string? widthAttr, Pen? inherited)
    {
        Brush? strokeBrush = string.IsNullOrWhiteSpace(strokeAttr)
            ? inherited?.Brush
            : ParseSvgBrush(strokeAttr, null);
        if (strokeBrush is null) return null;

        double thickness = double.TryParse(widthAttr?.Trim().Replace("px", "", StringComparison.OrdinalIgnoreCase),
            NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedW) && parsedW > 0
            ? parsedW
            : (inherited?.Thickness ?? 1.0);
        var pen = new Pen(strokeBrush, thickness);
        pen.Freeze();
        return pen;
    }

    private static readonly BrushConverter BrushConverterInstance = new();

    private static double ParseDoubleAttr(XmlReader element, string name, double fallback)
    {
        string? raw = element.GetAttribute(name)?.Replace("px", "", StringComparison.OrdinalIgnoreCase);
        return double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : fallback;
    }

    private static PointCollection ParsePoints(string? raw)
    {
        var pts = new PointCollection();
        if (string.IsNullOrWhiteSpace(raw)) return pts;
        string[] nums = raw.Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i + 1 < nums.Length; i += 2)
        {
            if (double.TryParse(nums[i], NumberStyles.Float, CultureInfo.InvariantCulture, out double x) &&
                double.TryParse(nums[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double y))
            {
                pts.Add(new Point(x, y));
            }
        }
        return pts;
    }
}
