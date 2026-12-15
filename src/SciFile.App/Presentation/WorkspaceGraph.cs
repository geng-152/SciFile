using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

internal readonly record struct GraphScope(long? Center = null, string? Guid = null)
{
    public string Title => Center.HasValue ? "局部关系图" : "全局关系图";

    public static GraphScope FromSelection(int count, long id, string? guid, bool persisted, RecordStatus status) =>
        count == 1 && persisted && id > 0 && !string.IsNullOrEmpty(guid) && status != RecordStatus.Trashed
            ? new(id, guid) : default;

    public static double OverviewHeight(double width, double height) =>
        width < 152 || height < 277 ? 32 : Math.Min(height - 133, Math.Clamp(height * .4, 144, 240));

    public RelationGraphProjection Project(RelationGraphSnapshot snapshot, int depth, CancellationToken token)
    {
        if (Center is not long id) return RelationGraphProjection.CreateGlobal(snapshot, cancellationToken: token);
        if (!snapshot.Nodes.TryGetValue(id, out var node) || node.Guid != Guid)
            throw new InvalidOperationException("中心记录已失效，请返回记录或刷新关系图。");
        return RelationGraphProjection.CreateLocal(snapshot, id, depth, new(), token);
    }
}

// 项目级会话只保存值与快照，不持有窗口、控件或事件订阅。
internal sealed record PreparedGraph(Dictionary<long, RelationGraphNode> Nodes, RelationGraphEdgeLane[] Lanes,
    ILookup<long, RelationGraphEdgeLane> Neighbors, RelationGraphDrawingIndex Index)
{
    // Conservative accounting for dictionaries, both endpoints, tree nodes and edge bounds.
    public long EstimatedBytes => 512L * Nodes.Count + 256L * Lanes.Length;
}

internal sealed class WorkspaceGraphState(GraphScope scope, WorkspaceGraphSession? owner = null)
{
    public GraphScope Scope { get; } = scope;
    public bool Rearranging { get; set; }
    public RelationGraphViewport? SidebarCamera { get; set; }
    public RelationGraphViewport? Camera { get; set; }
    public Dictionary<long, RelationGraphLayoutNode> Positions { get; } = [];
    public RelationGraphProjection? Projection
    {
        get;
        set
        {
            if (field != value) Prepared = null;
            field = value;
        }
    }

    public PreparedGraph? Prepared { get; private set; }

    public void SavePrepared(RelationGraphProjection projection, PreparedGraph prepared)
    {
        if (Projection != projection || owner is null || prepared.Index.Count != prepared.Nodes.Count) return;
        Prepared = null;
        if (owner.Reserve(this, prepared.EstimatedBytes)) Prepared = prepared;
    }

    public void DiscardPrepared() => Prepared = null;

    public GraphLayoutMotion? Restore(RelationGraphProjection projection)
    {
        if (Projection != projection || Prepared is not { } scene || Rearranging) return null;
        // Never reuse live mutable dictionaries or the solver of another viewport.
        var copy = new Dictionary<long, RelationGraphLayoutNode>(scene.Nodes.Count);
        for (int i = 0; i < scene.Nodes.Count; i++)
        {
            var node = scene.Index.GetNode(i);
            if (!Positions.TryGetValue(node.ObjectId, out var saved) || saved != node) return null;
            copy.Add(node.ObjectId, node);
        }
        return new(null, scene.Nodes, scene.Lanes, scene.Neighbors, copy, scene.Index, null, 0);
    }
    public void Remember(IReadOnlyDictionary<long, RelationGraphLayoutNode> positions)
    {
        foreach (var (id, position) in positions) Positions[id] = position;
    }
}

internal sealed class WorkspaceGraphSession
{
    private readonly List<WorkspaceGraphState> _graphs = [];
    internal long CacheBudget { get; set; } = 64L << 20;
    internal long CacheBytes => _graphs.Sum(g => g.Prepared?.EstimatedBytes ?? 0);
    internal bool Reserve(WorkspaceGraphState current, long bytes)
    {
        if (bytes > CacheBudget || !_graphs.Contains(current)) return false;
        foreach (var graph in _graphs)
        {
            if (CacheBytes + bytes <= CacheBudget) break;
            if (graph != current && graph.Scope != OpenScope) graph.DiscardPrepared();
        }
        return CacheBytes + bytes <= CacheBudget;
    }
    public RelationGraphSnapshot? Snapshot { get; private set; }
    public GraphScope? OpenScope { get; set; }

    public int LocalDepth { get; private set; } = 1;

    public void SetLocalDepth(int depth)
    {
        depth = Math.Clamp(depth, 1, 3);
        if (LocalDepth == depth) return;
        LocalDepth = depth;
        foreach (var state in _graphs.Where(g => g.Scope.Center.HasValue))
        {
            state.Projection = null;
            state.Camera = state.SidebarCamera = null;
        }
    }

    public WorkspaceGraphState Get(GraphScope scope)
    {
        var existing = _graphs.Find(graph => graph.Scope == scope);
        if (existing is not null) _graphs.Remove(existing);
        else if (scope.Center.HasValue && _graphs.Count(graph => graph.Scope.Center.HasValue) >= 2)
            _graphs.RemoveAt(_graphs.FindIndex(graph => graph.Scope.Center.HasValue && graph.Scope != OpenScope));

        var state = existing ?? new WorkspaceGraphState(scope, this);
        _graphs.Add(state);
        return state;
    }

    public void Invalidate(RelationGraphSnapshot snapshot)
    {
        Snapshot = snapshot;
        foreach (var graph in _graphs)
        {
            graph.Projection = null;
            foreach (long id in graph.Positions.Keys.Where(id => !snapshot.Nodes.ContainsKey(id)).ToArray())
                graph.Positions.Remove(id);
        }
    }
}
