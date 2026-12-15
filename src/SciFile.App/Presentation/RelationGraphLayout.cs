using System.Windows;
using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

internal readonly record struct RelationGraphLayoutNode(long ObjectId, Point Position, double Radius, bool IsFixed, int LinkCount = 0)
{
    // 圆点以面积编码连线数，并给孤立节点保留基础面积。
    public double GlyphRadius => RadiusForLinks(LinkCount);

    public static double RadiusForLinks(int linkCount) => Math.Sqrt(4.1 + .6 * linkCount);
}

/// <summary>一张图的确定性布局。调用方串行推进求解并取得独立的坐标快照。</summary>
internal sealed partial class RelationGraphLayout
{
    internal const int BatchLimit = 48;
    internal const int StepLimit = 160;
    private const int LocalNodeLimit = 1500;
    private const int LocalPairLimit = 4000;

    private Component[] _components = [];
    private Dictionary<long, Body> _remembered = new();
    private Dictionary<long, Component> _visible = new();
    private Dictionary<long, int> _linkCounts = new();
    private long? _centerObjectId;
    private bool _initialLayoutOnly;

    public bool IsSettled => _initialLayoutOnly || _components.All(component => component.IsSettled);
    public int SpringCount => _components.Sum(component => component.Springs.Length);

    public void Update(
        IReadOnlyList<RelationGraphProjectedNode> nodes,
        IReadOnlyList<RelationGraphEdge> edges,
        long? centerObjectId = null,
        bool reset = false,
        CancellationToken cancellationToken = default, bool uniquePairs = false)
    {
        cancellationToken.ThrowIfCancellationRequested();
        bool fresh = reset || centerObjectId != _centerObjectId;
        var remembered = fresh ? new Dictionary<long, Body>() : new Dictionary<long, Body>(_remembered);
        Dictionary<long, Component> previous = fresh ? new() : _visible;
        var visible = new Dictionary<long, Component>(nodes.Count);
        var linkCounts = new Dictionary<long, int>(nodes.Count);
        List<Component> components = BuildComponents(nodes, edges, centerObjectId, remembered, previous, linkCounts, cancellationToken, uniquePairs);
        bool initialLayoutOnly = centerObjectId.HasValue &&
            (nodes.Count > LocalNodeLimit || components.Sum(component => component.Springs.Length) > LocalPairLimit);

        if (centerObjectId is null)
        {
            PlaceGlobalComponents(components, previous, remembered, cancellationToken);
        }

        foreach (Component component in components)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (Body body in component.Bodies)
            {
                remembered[body.Id] = body;
                visible.Add(body.Id, component);
            }
        }

        _components = components.ToArray();
        _remembered = remembered;
        _visible = visible;
        _linkCounts = linkCounts;
        _centerObjectId = centerObjectId;
        _initialLayoutOnly = initialLayoutOnly;
    }

    public RelationGraphLayoutNode[] CapturePositions() =>
        _components.SelectMany(component => component.Bodies)
            .Select(body => new RelationGraphLayoutNode(body.Id, body.Position, body.Radius, body.IsFixed,
                _linkCounts.GetValueOrDefault(body.Id)))
            .ToArray();

    public void RestorePositions(IReadOnlyList<RelationGraphLayoutNode> positions)
    {
        foreach (RelationGraphLayoutNode position in positions)
        {
            Body body = _remembered[position.ObjectId];
            body.Position = position.Position;
            body.Velocity = default;
            body.IsPinned = position.IsFixed && body.Spec.Depth != 0;
        }
    }

    public int Advance(int steps, CancellationToken cancellationToken = default, IReadOnlySet<long>? movingNodes = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(steps);
        cancellationToken.ThrowIfCancellationRequested();
        int limit = Math.Min(steps, BatchLimit);
        int advanced = 0;
        while (advanced < limit && !IsSettled)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (Component component in _components)
            {
                if (!component.IsSettled)
                {
                    component.Advance(cancellationToken, movingNodes);
                }
            }

            advanced++;
        }

        return advanced;
    }

    public bool Pin(long objectId, Point position)
    {
        if (!double.IsFinite(position.X) || !double.IsFinite(position.Y))
        {
            throw new ArgumentOutOfRangeException(nameof(position));
        }

        if (!_visible.TryGetValue(objectId, out Component? component) || objectId == _centerObjectId)
        {
            return false;
        }

        Body body = _remembered[objectId];
        body.Position = position;
        body.IsPinned = true;
        body.Velocity = default;
        component.Reheat();
        return true;
    }

    public bool Unpin(long objectId)
    {
        if (!_visible.TryGetValue(objectId, out Component? component) || !_remembered[objectId].IsPinned)
        {
            return false;
        }

        _remembered[objectId].IsPinned = false;
        component.Reheat();
        return true;
    }
}
