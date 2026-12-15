using System.Windows;

namespace SciFile.App.Presentation;

/// <summary>从同一坐标快照裁剪和命中原始节点及连边。</summary>
internal sealed class RelationGraphDrawingIndex
{
    private const int EdgesPerLeaf = 24;
    private readonly RelationGraphLayoutNode[] _nodes;
    private readonly RelationGraphSpatialTree _tree;
    private readonly double _maxRadius;
    private readonly Rect[] _edgeBounds;
    private readonly (int From, int To, bool Curved)[] _segments;
    private readonly Rect[] _edgeTree;
    private readonly int _firstLeaf;

    public RelationGraphDrawingIndex(
        RelationGraphLayoutNode[] nodes, RelationGraphEdgeLane[] lanes, CancellationToken cancellationToken = default)
    {
        _nodes = nodes;
        _maxRadius = nodes.Length == 0 ? 0 : nodes.Max(node => node.GlyphRadius);
        _tree = new RelationGraphSpatialTree(nodes.Select(node => node.Position).ToArray(), cancellationToken);
        var slots = new Dictionary<long, int>(nodes.Length);
        for (int i = 0; i < nodes.Length; i++) slots.Add(nodes[i].ObjectId, i);
        _edgeBounds = new Rect[lanes.Length];
        _segments = new (int From, int To, bool Curved)[lanes.Length];
        _firstLeaf = 1;
        while (_firstLeaf * EdgesPerLeaf < lanes.Length)
        {
            _firstLeaf *= 2;
        }

        _edgeTree = new Rect[2 * _firstLeaf];
        Array.Fill(_edgeTree, Rect.Empty);
        for (int i = 0; i < lanes.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var edge = lanes[i].Edge;
            int from = slots[edge.FromObjectId], to = slots[edge.ToObjectId];
            Rect bounds = new(_nodes[from].Position, _nodes[to].Position);
            _segments[i] = (from, to, lanes[i].Offset != 0);
            _edgeBounds[i] = bounds;
            _edgeTree[_firstLeaf + i / EdgesPerLeaf].Union(bounds);
        }

        for (int i = _firstLeaf - 1; i > 0; i--)
        {
            _edgeTree[i] = Rect.Union(_edgeTree[i * 2], _edgeTree[i * 2 + 1]);
        }
    }

    public void SelectNodes(Rect world, int limit, List<int> indices) => _tree.Collect(world, limit, indices);

    public void SelectLabelNodes(Rect world, int limit, List<int> indices) => _tree.CollectLabels(world, limit, indices);

    public double MaxGlyphRadius => _maxRadius;
    internal int Count => _nodes.Length;

    public RelationGraphLayoutNode GetNode(int index) => _nodes[index];

    // 静态边的两端和索引共用同一坐标快照，缩放时不必重建按对象编号查找的屏幕节点表。
    public bool TryProjectEdge(int index, double offset, RelationGraphViewport view, Rect bounds, out RelationGraphCurve curve)
    {
        var edge = _segments[index];
        var from = _nodes[edge.From];
        var to = _nodes[edge.To];
        var shape = RelationGraphCanvasGeometry.Curve(
            new(from.ObjectId, view.ToView(from.Position), view.DisplayRadius(from.GlyphRadius)),
            new(to.ObjectId, view.ToView(to.Position), view.DisplayRadius(to.GlyphRadius)), offset);
        curve = shape.GetValueOrDefault();
        return shape.HasValue && bounds.IntersectsWith(curve.Bounds);
    }

    public RelationGraphLayoutNode? HitNode(Point world, double tolerance, long? activeId, List<int> candidates)
    {
        double reach = _maxRadius + tolerance;
        candidates.Clear();
        _tree.Collect(new Rect(world.X - reach, world.Y - reach, 2 * reach, 2 * reach), int.MaxValue, candidates);
        RelationGraphLayoutNode? hit = null;
        double nearest = double.PositiveInfinity;
        foreach (int index in candidates)
        {
            RelationGraphLayoutNode node = _nodes[index];
            double distance = (node.Position - world).LengthSquared;
            double glyph = node.GlyphRadius;
            if (node.ObjectId == activeId && distance <= glyph * glyph)
            {
                return node;
            }
            double radius = glyph + tolerance;
            if (distance <= radius * radius && (distance < nearest ||
                (distance == nearest && node.ObjectId < hit!.Value.ObjectId)))
            {
                nearest = distance;
                hit = node;
            }
        }
        return hit;
    }

    public void SelectEdges(Rect world, int limit, List<int> output)
    {
        bool clippedByQuota = false;
        CollectEdges(1, world, limit, output, ref clippedByQuota, excluded: null);
        if (clippedByQuota && output.Count < limit)
        {
            // 子树按配额分配能在远景保留不同区域。稀疏视口用余量补齐仍可见的边。
            CollectEdges(1, world, limit, output, ref clippedByQuota, output.ToHashSet());
        }
    }

    private void CollectEdges(int branch, Rect world, int limit, List<int> output, ref bool clippedByQuota, HashSet<int>? excluded)
    {
        if (!world.IntersectsWith(_edgeTree[branch]))
        {
            return;
        }
        if (output.Count >= limit)
        {
            clippedByQuota = true;
            return;
        }

        if (branch < _firstLeaf)
        {
            int left = branch * 2;
            int leftLimit = excluded is null && world.IntersectsWith(_edgeTree[left + 1])
                ? output.Count + (limit - output.Count + 1) / 2 : limit;
            CollectEdges(left, world, leftLimit, output, ref clippedByQuota, excluded);
            CollectEdges(left + 1, world, limit, output, ref clippedByQuota, excluded);
            return;
        }

        int start = (branch - _firstLeaf) * EdgesPerLeaf;
        int end = Math.Min(start + EdgesPerLeaf, _edgeBounds.Length);
        bool contained = world.Contains(_edgeTree[branch]);
        for (int i = start; i < end; i++)
        {
            if (excluded?.Contains(i) == true) continue;
            if (!contained)
            {
                if (!world.IntersectsWith(_edgeBounds[i])) continue;
                var edge = _segments[i];
                if (!edge.Curved)
                {
                    Point from = _nodes[edge.From].Position, to = _nodes[edge.To].Position;
                    if (!RelationGraphCanvasGeometry.ClipSegment(world, ref from, ref to)) continue;
                }
            }
            if (output.Count >= limit)
            {
                clippedByQuota = true;
                return;
            }
            output.Add(i);
        }
    }
}
