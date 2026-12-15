namespace SciFile.Core.Domain;

public sealed record RelationGraphFilter(
    string? Text = null,
    IReadOnlySet<ObjectKind>? Kinds = null,
    bool IncludeOrdinary = true,
    bool IncludeDerivations = true,
    bool ShowIsolatedNodes = false)
{
    internal bool Allows(RelationGraphEdge edge) =>
        edge.Kind == RelationGraphEdgeKind.Ordinary ? IncludeOrdinary : IncludeDerivations;

    internal bool Matches(RelationGraphNode node, string text) =>
        (Kinds is null || Kinds.Contains(node.Kind)) && (text.Length == 0 || node.MatchesText(text));
}

public sealed record RelationGraphProjectedNode(RelationGraphNode Node, int? Depth, int NeighborCount);

/// <summary>套用筛选后的节点及可见边。局部深度是从中心起算的最短距离。</summary>
public sealed class RelationGraphProjection
{
    private RelationGraphProjection(
        long? centerObjectId,
        List<RelationGraphProjectedNode> nodes,
        List<RelationGraphEdge> edges,
        int uniquePairCount)
    {
        CenterObjectId = centerObjectId;
        Nodes = nodes.AsReadOnly();
        Edges = edges.AsReadOnly();
        UniquePairCount = uniquePairCount;
    }

    public long? CenterObjectId { get; }
    public IReadOnlyList<RelationGraphProjectedNode> Nodes { get; }
    public IReadOnlyList<RelationGraphEdge> Edges { get; }
    public int UniquePairCount { get; }

    public static RelationGraphProjection CreateGlobal(
        RelationGraphSnapshot snapshot,
        RelationGraphFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        filter ??= new RelationGraphFilter();
        string text = filter.Text?.Trim() ?? string.Empty;
        var candidates = new HashSet<long>(snapshot.Nodes.Count);
        foreach (RelationGraphNode node in snapshot.Nodes.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (filter.Matches(node, text))
            {
                candidates.Add(node.ObjectId);
            }
        }

        return Build(
            snapshot,
            candidates,
            snapshot.Edges,
            candidates.Contains,
            filter,
            cancellationToken);
    }

    public static RelationGraphProjection CreateLocal(
        RelationGraphSnapshot snapshot,
        long centerObjectId,
        int depth = 1,
        RelationGraphFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(depth, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(depth, 3);
        cancellationToken.ThrowIfCancellationRequested();
        if (!snapshot.Nodes.ContainsKey(centerObjectId))
        {
            return new RelationGraphProjection(centerObjectId, [], [], 0);
        }

        filter ??= new RelationGraphFilter();
        string text = filter.Text?.Trim() ?? string.Empty;
        var depths = new Dictionary<long, int> { [centerObjectId] = 0 };
        var pending = new Queue<long>();
        pending.Enqueue(centerObjectId);
        while (pending.TryDequeue(out long objectId))
        {
            int nextDepth = depths[objectId] + 1;
            foreach (RelationGraphEdge edge in snapshot.IncidentEdges(objectId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                long peerId = edge.OtherEnd(objectId);
                if (!filter.Allows(edge) || depths.ContainsKey(peerId) || !filter.Matches(snapshot.Nodes[peerId], text))
                {
                    continue;
                }

                depths.Add(peerId, nextDepth);
                if (nextDepth < depth)
                {
                    pending.Enqueue(peerId);
                }
            }
        }

        // 取诱导子图，保留未用于 BFS 的同层边及同一节点对上的其他关系。
        var includedEdges = new List<RelationGraphEdge>();
        foreach (long objectId in depths.Keys)
        {
            foreach (RelationGraphEdge edge in snapshot.IncidentEdges(objectId))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (edge.FromObjectId == objectId && depths.ContainsKey(edge.ToObjectId))
                {
                    includedEdges.Add(edge);
                }
            }
        }

        includedEdges.Sort(static (left, right) =>
        {
            int kind = left.Kind.CompareTo(right.Kind);
            return kind == 0 ? left.EdgeId.CompareTo(right.EdgeId) : kind;
        });
        return Build(
            snapshot,
            depths.Keys,
            includedEdges,
            depths.ContainsKey,
            filter,
            cancellationToken,
            centerObjectId,
            depths);
    }

    public IReadOnlyList<RelationGraphProjectedNode> FindNodes(
        string? text,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        text = text?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            return Nodes;
        }

        var matches = new List<RelationGraphProjectedNode>();
        foreach (RelationGraphProjectedNode node in Nodes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (node.Node.MatchesText(text))
            {
                matches.Add(node);
            }
        }

        return matches.AsReadOnly();
    }

    private static RelationGraphProjection Build(
        RelationGraphSnapshot snapshot,
        IEnumerable<long> candidateIds,
        IEnumerable<RelationGraphEdge> candidateEdges,
        Func<long, bool> includes,
        RelationGraphFilter filter,
        CancellationToken cancellationToken,
        long? centerObjectId = null,
        Dictionary<long, int>? depths = null)
    {
        int capacity = candidateEdges.TryGetNonEnumeratedCount(out int count) ? count : 0;
        var edges = new List<RelationGraphEdge>(capacity);
        var pairs = new HashSet<(long, long)>(capacity);
        var neighborCounts = new Dictionary<long, int>(Math.Min(capacity, snapshot.Nodes.Count));
        foreach (RelationGraphEdge edge in candidateEdges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!filter.Allows(edge) || !includes(edge.FromObjectId) || !includes(edge.ToObjectId))
            {
                continue;
            }

            edges.Add(edge);
            if (pairs.Add(edge.UnorderedPair))
            {
                neighborCounts[edge.FromObjectId] = neighborCounts.GetValueOrDefault(edge.FromObjectId) + 1;
                neighborCounts[edge.ToObjectId] = neighborCounts.GetValueOrDefault(edge.ToObjectId) + 1;
            }
        }

        var nodes = new List<RelationGraphProjectedNode>();
        foreach (long objectId in candidateIds.Order())
        {
            cancellationToken.ThrowIfCancellationRequested();
            int neighbors = neighborCounts.GetValueOrDefault(objectId);
            if (centerObjectId.HasValue || filter.ShowIsolatedNodes || neighbors > 0)
            {
                nodes.Add(new RelationGraphProjectedNode(snapshot.Nodes[objectId], depths?[objectId], neighbors));
            }
        }

        return new RelationGraphProjection(centerObjectId, nodes, edges, pairs.Count);
    }
}
