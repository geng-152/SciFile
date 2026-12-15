using System.Windows;
using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

internal readonly record struct RelationGraphViewport(double Scale, Vector Offset)
{
    public static RelationGraphViewport Identity => new(1, default);

    public Point ToView(Point point) => new(point.X * Scale + Offset.X, point.Y * Scale + Offset.Y);
    public Point ToWorld(Point point) => new((point.X - Offset.X) / Scale, (point.Y - Offset.Y) / Scale);
    public double DisplayRadius(double radius) => radius * Scale;
    public RelationGraphViewport Pan(Vector delta) => new(Scale, Offset + delta);

    public bool CanTranslateTo(RelationGraphViewport next, Rect coverage, Size size, bool complete)
    {
        if (next.Scale != Scale) return false;
        if (complete) return true;
        if (coverage.IsEmpty) return false;
        coverage.Offset(next.Offset - Offset);
        return coverage.Contains(new Rect(size));
    }

    public RelationGraphViewport Zoom(Point anchor, double factor)
    {
        double scale = Math.Clamp(Scale * factor, 0.001, 6);
        return new RelationGraphViewport(scale, (Vector)anchor - (Vector)ToWorld(anchor) * scale);
    }

    public RelationGraphViewport Center(Point world, Size viewport) =>
        Pan(new Point(viewport.Width / 2, viewport.Height / 2) - ToView(world));

    public static RelationGraphViewport Fit(IEnumerable<RelationGraphLayoutNode> nodes, Size viewport)
    {
        Rect bounds = Rect.Empty;
        foreach (RelationGraphLayoutNode node in nodes)
        {
            double radius = Math.Max(node.Radius, node.GlyphRadius);
            var extent = new Vector(radius, radius);
            bounds.Union(new Rect(node.Position - extent, node.Position + extent));
        }

        if (bounds.IsEmpty || viewport.Width <= 0 || viewport.Height <= 0)
        {
            return Identity;
        }

        double padding = Math.Min(32, Math.Min(viewport.Width, viewport.Height) / 4);
        double scale = Math.Clamp(Math.Min((viewport.Width - 2 * padding) / Math.Max(1, bounds.Width),
            (viewport.Height - 2 * padding) / Math.Max(1, bounds.Height)), 0.001, 2);
        var center = new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
        return new RelationGraphViewport(scale, default).Center(center, viewport);
    }
}

internal readonly record struct RelationGraphPointerGesture(
    Point Start, long? NodeId, bool CanMoveNode, Vector GrabOffset, RelationGraphViewport StartViewport, bool HasDragged = false)
{
    public RelationGraphPointerGesture Track(Point pointer, double horizontalThreshold, double verticalThreshold) =>
        this with { HasDragged = HasDragged || Math.Abs(pointer.X - Start.X) >= horizontalThreshold ||
            Math.Abs(pointer.Y - Start.Y) >= verticalThreshold };

    public Point NodePosition(Point pointer) => StartViewport.ToWorld(pointer) - GrabOffset;
    public RelationGraphViewport PannedViewport(Point pointer) => StartViewport.Pan(pointer - Start);
}

internal readonly record struct RelationGraphScreenNode(long ObjectId, Point Position, double Radius)
{
    public Rect Bounds => new(Position.X - Radius, Position.Y - Radius, Radius * 2, Radius * 2);
}

// 中心标记使用屏幕尺寸，不改变节点大小、布局和命中范围。
internal readonly record struct RelationGraphCenterMark(Point Center, double Radius, int Direction)
{
    public static RelationGraphCenterMark? Create(RelationGraphScreenNode node, Size viewport, bool overview)
    {
        if (!new Rect(viewport).Contains(node.Position)) return null;
        double radius = Math.Max(overview ? 7 : 9, node.Radius + 4);
        int direction = node.Position.Y < radius + 40 && node.Position.Y < viewport.Height / 2 ? 1 : -1;
        return new(node.Position, radius, direction);
    }

    public Point Tip => Center + new Vector(0, Direction * (Radius + 3));
    public Point PointerBase => Tip + new Vector(0, Direction * 5);

    public Rect Bounds
    {
        get
        {
            double extent = Radius + 3;
            var bounds = new Rect(Center.X - extent, Center.Y - extent, extent * 2, extent * 2);
            bounds.Union(PointerBase);
            return bounds;
        }
    }

    public Rect NameBounds(Size text) => new(PointerBase.X - text.Width / 2 - 7,
        PointerBase.Y - (Direction < 0 ? text.Height + 5 : 1), text.Width + 14, text.Height + 6);
}

internal readonly record struct RelationGraphEdgeLane(RelationGraphEdge Edge, double Offset);

internal readonly record struct RelationGraphCurve(Point Start, Point Control, Point End)
{
    public Rect Bounds
    {
        get
        {
            var bounds = new Rect(Start, End);
            bounds.Union(Control);
            return bounds;
        }
    }
}

internal static class RelationGraphCanvasGeometry
{
    public static double SmoothVisibility(double scale, double start, double end)
    {
        double amount = Math.Clamp((scale - start) / (end - start), 0, 1);
        return amount * amount * (3 - 2 * amount);
    }

    public static (double FontSize, double Opacity) LabelAppearance(double scale) =>
        (Math.Clamp(8 + 2.4 * Math.Log2(scale / 0.5), 8, 15), SmoothVisibility(scale, 0.24, 1.15));

    public static bool ClipSegment(Rect bounds, ref Point start, ref Point end)
    {
        Vector delta = end - start;
        double enter = 0, leave = 1;
        if (!ClipAxis(start.X, delta.X, bounds.Left, bounds.Right, ref enter, ref leave) ||
            !ClipAxis(start.Y, delta.Y, bounds.Top, bounds.Bottom, ref enter, ref leave))
        {
            return false;
        }

        end = start + delta * leave;
        start += delta * enter;
        return true;

        static bool ClipAxis(double origin, double direction, double min, double max, ref double enter, ref double leave)
        {
            if (direction == 0)
            {
                return origin >= min && origin <= max;
            }

            double first = (min - origin) / direction;
            double last = (max - origin) / direction;
            enter = Math.Max(enter, Math.Min(first, last));
            leave = Math.Min(leave, Math.Max(first, last));
            return enter <= leave;
        }
    }

    public static long? HitTest(IReadOnlyList<RelationGraphScreenNode> nodes, Point pointer, long? activeId)
    {
        long? hit = null;
        double nearest = double.PositiveInfinity;
        foreach (RelationGraphScreenNode node in nodes)
        {
            double distance = (node.Position - pointer).LengthSquared;
            double tolerance = node.Radius + 2;
            if (distance > tolerance * tolerance)
            {
                continue;
            }

            if (node.ObjectId == activeId && distance <= node.Radius * node.Radius)
            {
                return node.ObjectId;
            }

            if (distance < nearest)
            {
                hit = node.ObjectId;
                nearest = distance;
            }
        }

        return hit;
    }

    public static RelationGraphEdgeLane[] PlaceEdges(IReadOnlyList<RelationGraphEdge> edges) =>
        edges.GroupBy(edge => (Math.Min(edge.FromObjectId, edge.ToObjectId), Math.Max(edge.FromObjectId, edge.ToObjectId)))
            .SelectMany(group =>
            {
                var ordered = group.OrderBy(edge => edge.Kind).ThenBy(edge => edge.EdgeId).ToArray();
                return ordered.Select((edge, index) => new RelationGraphEdgeLane(edge, (index - (ordered.Length - 1) / 2.0) * 15));
            })
            .ToArray();

    public static RelationGraphCurve? Curve(RelationGraphScreenNode from, RelationGraphScreenNode to, double offset)
    {
        Vector direction = to.Position - from.Position;
        double length = direction.Length;
        if (length <= from.Radius + to.Radius)
        {
            return null;
        }

        direction /= length;
        if (offset == 0)
        {
            return new RelationGraphCurve(from.Position + direction * from.Radius,
                from.Position + (to.Position - from.Position) / 2, to.Position - direction * to.Radius);
        }
        var normal = new Vector(-direction.Y, direction.X);
        if (from.ObjectId > to.ObjectId)
        {
            normal = -normal;
        }

        Point control = from.Position + (to.Position - from.Position) / 2 + normal * offset;
        Vector startDirection = control - from.Position;
        Vector endDirection = control - to.Position;
        startDirection.Normalize();
        endDirection.Normalize();
        return new RelationGraphCurve(from.Position + startDirection * from.Radius, control,
            to.Position + endDirection * to.Radius);
    }

    public static Rect LabelBounds(Rect viewport, Rect node, double width, double height)
    {
        double left = node.Right + 4;
        if (left + width > viewport.Right) left = node.Left - 4 - width;
        return new Rect(left, node.Top + (node.Height - height) / 2, width, height);
    }

    public static bool CanPlaceLabel(Rect viewport, Rect label, List<Rect> occupied)
    {
        if (!viewport.Contains(label)) return false;
        foreach (var rect in occupied)
            if (rect.IntersectsWith(label)) return false;
        return true;
    }
}
