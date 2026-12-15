using System.Collections.ObjectModel;

namespace SciFile.Core.Domain;

public enum RelationGraphEdgeKind
{
    Ordinary,
    Derivation
}

public sealed record RelationGraphNode(
    long ObjectId,
    string Guid,
    ObjectKind Kind,
    string Name,
    string? FilePath,
    string? EntityCode,
    RecordStatus RecordStatus,
    FileAccessStatus? FileStatus)
{
    internal bool MatchesText(string text) =>
        Name.Contains(text, StringComparison.OrdinalIgnoreCase) ||
        FilePath?.Contains(text, StringComparison.OrdinalIgnoreCase) == true ||
        EntityCode?.Contains(text, StringComparison.OrdinalIgnoreCase) == true;
}

/// <summary>边编号在各自的关系类型内唯一。来源边从 FromObjectId 指向 ToObjectId。</summary>
public readonly record struct RelationGraphEdge(
    RelationGraphEdgeKind Kind,
    long EdgeId,
    long FromObjectId,
    long ToObjectId)
{
    internal long OtherEnd(long objectId) => objectId == FromObjectId ? ToObjectId : FromObjectId;

    internal (long, long) UnorderedPair =>
        (Math.Min(FromObjectId, ToObjectId), Math.Max(FromObjectId, ToObjectId));
}

/// <summary>单个项目的完整只读图谱快照。两类关系均可从任一端遍历。</summary>
public sealed class RelationGraphSnapshot
{
    private readonly Dictionary<long, List<RelationGraphEdge>> _adjacency = new();

    internal RelationGraphSnapshot(
        Dictionary<long, RelationGraphNode> nodes,
        List<RelationGraphEdge> edges,
        CancellationToken cancellationToken = default)
    {
        Nodes = new ReadOnlyDictionary<long, RelationGraphNode>(nodes);
        Edges = edges.AsReadOnly();
        foreach (RelationGraphEdge edge in edges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            AddIncidentEdge(edge.FromObjectId, edge);
            AddIncidentEdge(edge.ToObjectId, edge);
        }
    }

    public IReadOnlyDictionary<long, RelationGraphNode> Nodes { get; }
    public IReadOnlyList<RelationGraphEdge> Edges { get; }

    internal IReadOnlyList<RelationGraphEdge> IncidentEdges(long objectId) =>
        _adjacency.TryGetValue(objectId, out var edges) ? edges : [];

    private void AddIncidentEdge(long objectId, RelationGraphEdge edge)
    {
        if (!_adjacency.TryGetValue(objectId, out var edges))
        {
            edges = new();
            _adjacency.Add(objectId, edges);
        }

        edges.Add(edge);
    }
}
