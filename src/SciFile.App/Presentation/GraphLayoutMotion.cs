using System.Windows;
using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

internal sealed record GraphLayoutMotion(
    RelationGraphLayout? Layout, Dictionary<long, RelationGraphNode> Nodes,
    RelationGraphEdgeLane[] Lanes, ILookup<long, RelationGraphEdgeLane> Neighbors,
    Dictionary<long, RelationGraphLayoutNode> Start, RelationGraphDrawingIndex? Index,
    RelationGraphLayoutNode[]? Target, int Steps)
{
    public static async Task<GraphLayoutMotion> PrepareAsync(RelationGraphProjection projection,
        IReadOnlyDictionary<long, RelationGraphLayoutNode> saved, bool resume, CancellationToken token)
    {
        // The caller already runs on a worker. Prepare adjacency concurrently with
        // seeding for large projections, joining both before publishing any data.
        var layout = new RelationGraphLayout();
        var edges = projection.Edges.Count >= 4000 ? Task.Run(BuildEdges, token) : null;
        RelationGraphLayoutNode[] positions;
        try
        {
            layout.Update(projection.Nodes, projection.Edges, projection.CenterObjectId, cancellationToken: token,
                uniquePairs: projection.UniquePairCount == projection.Edges.Count);
            if (saved.Count > 0)
                layout.RestorePositions(projection.Nodes.Select(n => n.Node.ObjectId)
                    .Where(saved.ContainsKey).Select(id => saved[id]).ToArray());
            token.ThrowIfCancellationRequested();
            positions = layout.CapturePositions();
            GraphSpacing.Separate(positions, token);
            layout.RestorePositions(positions);
        }
        catch
        {
            if (edges != null) await ((Task)edges).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw;
        }
        var (lanes, neighbors) = edges == null ? BuildEdges() : await edges.ConfigureAwait(false);
        var nodes = projection.Nodes.ToDictionary(n => n.Node.ObjectId, n => n.Node);
        var index = IndexFor(positions, lanes, token);
        // 小图在后台算好终点，用终点确定一次视角。大图先发布可操作的初始索引。
        RelationGraphLayoutNode[]? target = null;
        int steps = 0;
        if (resume && !layout.IsSettled && positions.Length <= 256)
        {
            steps = Solve(layout, positions.Length, token);
            target = layout.CapturePositions();
            GraphSpacing.Separate(target, token);
        }
        return new(layout, nodes, lanes, neighbors, positions.ToDictionary(n => n.ObjectId), index, target, steps);

        (RelationGraphEdgeLane[], ILookup<long, RelationGraphEdgeLane>) BuildEdges()
        {
            var lines = PlaceEdges(projection);
            token.ThrowIfCancellationRequested();
            return (lines, Endpoints().ToLookup(pair => pair.Id, pair => pair.Lane));

            IEnumerable<(long Id, RelationGraphEdgeLane Lane)> Endpoints()
            {
                foreach (var line in lines)
                {
                    token.ThrowIfCancellationRequested();
                    yield return (line.Edge.FromObjectId, line);
                    yield return (line.Edge.ToObjectId, line);
                }
            }
        }
    }

    internal static RelationGraphEdgeLane[] PlaceEdges(RelationGraphProjection projection)
    {
        if (projection.UniquePairCount != projection.Edges.Count)
            return RelationGraphCanvasGeometry.PlaceEdges(projection.Edges);
        var lanes = new RelationGraphEdgeLane[projection.Edges.Count];
        for (int i = 0; i < lanes.Length; i++) lanes[i] = new(projection.Edges[i], 0);
        return lanes;
    }

    public static int Solve(RelationGraphLayout layout, int count, CancellationToken token, IReadOnlySet<long>? moving = null)
    {
        int budget = count > 3000 ? 4 : count > 256 ? 32 : RelationGraphLayout.StepLimit;
        int advanced = 0;
        while (advanced < budget && !layout.IsSettled)
            advanced += layout.Advance(budget - advanced, token, moving);
        return advanced;
    }

    public static RelationGraphDrawingIndex? IndexFor(RelationGraphLayoutNode[] nodes,
        RelationGraphEdgeLane[] lanes, CancellationToken token) =>
        nodes.Length > 256 || lanes.Length > 512 ? new RelationGraphDrawingIndex(nodes, lanes, token) : null;

    public static RelationGraphLayoutNode[] Interpolate(IReadOnlyDictionary<long, RelationGraphLayoutNode> from,
        RelationGraphLayoutNode[] to, double fraction)
    {
        if (fraction >= 1) return to;
        var frame = new RelationGraphLayoutNode[to.Length];
        double weight = 1 - Math.Pow(1 - Math.Clamp(fraction, 0, 1), 3);
        for (int i = 0; i < frame.Length; i++)
        {
            var node = to[i];
            if (!node.IsFixed && from.TryGetValue(node.ObjectId, out var old))
                node = node with { Position = old.Position + (node.Position - old.Position) * weight };
            frame[i] = node;
        }
        return frame;
    }
}
