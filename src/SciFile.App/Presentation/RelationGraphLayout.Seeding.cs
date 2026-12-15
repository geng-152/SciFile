using System.Windows;
using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

internal sealed partial class RelationGraphLayout
{
    private const double ComponentGap = 64;
    private const double LayerGap = 76;
    private const double GoldenAngle = 2.399963229728653;

    private static List<Component> BuildComponents(
        IReadOnlyList<RelationGraphProjectedNode> nodes,
        IReadOnlyList<RelationGraphEdge> edges,
        long? centerObjectId,
        Dictionary<long, Body> remembered,
        Dictionary<long, Component> previous,
        Dictionary<long, int> linkCounts,
        CancellationToken cancellationToken, bool uniquePairs)
    {
        var specs = nodes.ToDictionary(node => node.Node.ObjectId,
            node => new NodeSpec(node.Node.ObjectId, node.Depth, node.NeighborCount));
        var neighbors = specs.Keys.ToDictionary(id => id, _ => new List<long>());
        var pairs = uniquePairs ? null : new HashSet<(long, long)>(edges.Count);
        foreach (RelationGraphEdge edge in edges)
        {
            cancellationToken.ThrowIfCancellationRequested();
            linkCounts[edge.FromObjectId] = linkCounts.GetValueOrDefault(edge.FromObjectId) + 1;
            linkCounts[edge.ToObjectId] = linkCounts.GetValueOrDefault(edge.ToObjectId) + 1;
            long first = Math.Min(edge.FromObjectId, edge.ToObjectId);
            long second = Math.Max(edge.FromObjectId, edge.ToObjectId);
            if (pairs is null || pairs.Add((first, second)))
            {
                neighbors[first].Add(second);
                neighbors[second].Add(first);
            }
        }

        foreach (List<long> list in neighbors.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            list.Sort();
        }
        foreach (long id in linkCounts.Keys)
        {
            specs[id] = specs[id] with { LinkCount = linkCounts[id] };
        }

        var components = new List<Component>();
        var visited = new HashSet<long>(nodes.Count);
        var pending = new Queue<long>();
        foreach (long start in specs.Keys.Order())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(start))
            {
                continue;
            }

            var members = new List<NodeSpec>();
            pending.Enqueue(start);
            while (pending.TryDequeue(out long id))
            {
                cancellationToken.ThrowIfCancellationRequested();
                members.Add(specs[id]);
                foreach (long peer in neighbors[id])
                {
                    if (visited.Add(peer))
                    {
                        pending.Enqueue(peer);
                    }
                }
            }

            long[]? traversal = centerObjectId is null && members.Count > 256
                ? members.Select(member => member.Id).ToArray() : null;
            members.Sort(static (left, right) => left.Id.CompareTo(right.Id));
            double[] layerRadii = centerObjectId.HasValue ? GetLayerRadii(members) : [];
            Spring[] springs = CreateSprings(members, neighbors, layerRadii, cancellationToken);
            if (previous.TryGetValue(start, out Component? prior) &&
                prior.Bodies.Length == members.Count &&
                prior.Bodies.Zip(members).All(pair => pair.First.Spec.SameGeometry(pair.Second)) &&
                prior.Springs.AsSpan().SequenceEqual(springs))
            {
                // 名称和边类型的变化若未改变投影拓扑，继续使用同一轮布局。
                components.Add(prior);
                continue;
            }

            Point[] seeds = centerObjectId.HasValue && (members.Count > LocalNodeLimit || springs.Length > LocalPairLimit)
                ? SeedLocalBands(members, neighbors, layerRadii)
                : CreateSeeds(members, centerObjectId, layerRadii, traversal);
            var bodies = new Body[members.Count];
            bool warm = members.Any(member => remembered.ContainsKey(member.Id));
            for (int i = 0; i < members.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                NodeSpec member = members[i];
                if (remembered.TryGetValue(member.Id, out Body? old))
                {
                    bodies[i] = new Body(member, old.Position, old.IsPinned);
                    continue;
                }

                Point seed = seeds[i];
                foreach (long peer in neighbors[member.Id])
                {
                    if (member.Id != centerObjectId && remembered.TryGetValue(peer, out Body? neighbor))
                    {
                        Vector offset = RelationGraphForces.Direction(default, default, peer, member.Id, out _);
                        seed = neighbor.Position + offset * (RelationGraphForces.SpringLength / 2);
                        break;
                    }
                }

                bodies[i] = new Body(member, seed);
            }

            components.Add(new Component(bodies, springs, layerRadii, warm));
        }

        return components;
    }

    private static Spring[] CreateSprings(
        List<NodeSpec> members,
        Dictionary<long, List<long>> neighbors,
        double[] layerRadii,
        CancellationToken cancellationToken)
    {
        if (members.Count == 1)
        {
            return [];
        }

        var indices = new Dictionary<long, int>(members.Count);
        for (int i = 0; i < members.Count; i++)
        {
            indices.Add(members[i].Id, i);
        }

        var springs = new List<Spring>();
        for (int i = 0; i < members.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            NodeSpec member = members[i];
            foreach (long peer in neighbors[member.Id])
            {
                if (peer <= member.Id)
                {
                    continue;
                }

                int j = indices[peer];
                NodeSpec other = members[j];
                double length = RelationGraphForces.SpringLength;
                if (member.Depth is int firstDepth && other.Depth is int secondDepth)
                {
                    length = Math.Max(length, Math.Abs(layerRadii[firstDepth] - layerRadii[secondDepth]));
                }

                springs.Add(new Spring(i, j, length, RelationGraphForces.SpringStiffness(member.Degree, other.Degree)));
            }
        }

        return springs.ToArray();
    }

    private static double[] GetLayerRadii(List<NodeSpec> members)
    {
        var widths = new double[4];
        foreach (NodeSpec member in members)
        {
            widths[member.Depth!.Value] += member.Radius * 2 + 4;
        }

        var radii = new double[widths.Length];
        for (int depth = 1; depth < radii.Length; depth++)
        {
            radii[depth] = Math.Max(radii[depth - 1] + LayerGap, widths[depth] * 1.15 / Math.Tau);
        }

        return radii;
    }

    private static Point[] CreateSeeds(List<NodeSpec> members, long? centerObjectId, double[] layerRadii, long[]? traversal)
    {
        var positions = new Point[members.Count];
        if (traversal is not null)
        {
            // 遍历顺序从中心沿连续路径向外。把格路投到圆面保留邻接局部性，
            // 同时避免把直角轮廓带进有限步数的求解。
            double half = Math.Ceiling((Math.Sqrt(traversal.Length) - 1) / 2);
            double radius = Math.Sqrt(traversal.Length / Math.PI) * 56;
            var byId = new Dictionary<long, Point>(traversal.Length);
            int x = 0, y = 0, dx = 1, dy = 0, segment = 1, remaining = 1, turns = 0;
            for (int i = 0; i < traversal.Length; i++)
            {
                Point unit = MapToDisk(x / half, y / half);
                Point circle = new(unit.X * radius, unit.Y * radius);
                Vector jitter = (Vector)Polar(i == 0 ? 0 : 11, i * GoldenAngle);
                byId.Add(traversal[i], circle + jitter);
                x += dx;
                y += dy;
                if (--remaining == 0)
                {
                    (dx, dy) = (-dy, dx);
                    if (++turns % 2 == 0) segment++;
                    remaining = segment;
                }
            }
            for (int i = 0; i < members.Count; i++) positions[i] = byId[members[i].Id];
            return positions;
        }
        if (centerObjectId is null)
        {
            for (int i = 0; i < members.Count; i++)
            {
                positions[i] = Polar(Math.Sqrt(i) * RelationGraphForces.SpringLength, i * GoldenAngle);
            }

            return positions;
        }

        var layerCounts = new int[layerRadii.Length];
        var layerIndices = new int[layerRadii.Length];
        foreach (NodeSpec member in members)
        {
            layerCounts[member.Depth!.Value]++;
        }

        for (int i = 0; i < members.Count; i++)
        {
            int depth = members[i].Depth!.Value;
            double angle = Math.Tau * layerIndices[depth]++ / layerCounts[depth] + depth * GoldenAngle;
            positions[i] = Polar(layerRadii[depth], angle);
        }

        return positions;
    }

    private static Point MapToDisk(double x, double y)
    {
        if (x == 0 && y == 0)
        {
            return default;
        }
        return Math.Abs(x) > Math.Abs(y) ? Polar(x, Math.PI / 4 * (y / x))
            : Polar(y, Math.PI / 2 - Math.PI / 4 * (x / y));
    }

    private static Point[] SeedLocalBands(
        List<NodeSpec> members, Dictionary<long, List<long>> neighbors, double[] radii)
    {
        var indices = members.Select((member, index) => (member.Id, index)).ToDictionary(item => item.Id, item => item.index);
        var positions = new Point[members.Count];
        var previousOrder = new Dictionary<long, int>();
        for (int depth = 1; depth < radii.Length; depth++)
        {
            NodeSpec[] layer = members.Where(member => member.Depth == depth)
                .OrderBy(member => ParentOrder(member.Id, previousOrder)).ThenBy(member => member.Id).ToArray();
            var nextOrder = new Dictionary<long, int>(layer.Length);
            double innerGap = radii[depth] - radii[depth - 1];
            double outerGap = depth + 1 < radii.Length ? radii[depth + 1] - radii[depth] : innerGap;
            double halfBand = Math.Min(innerGap, outerGap) * 0.24;
            for (int i = 0; i < layer.Length; i++)
            {
                long id = layer[i].Id;
                double angle = Math.Tau * (i + 0.5) / layer.Length;
                double radius = radii[depth] + Math.Sin(i * GoldenAngle) * halfBand;
                positions[indices[id]] = Polar(radius, angle);
                nextOrder.Add(id, i);
            }
            previousOrder = nextOrder;
        }
        return positions;

        int ParentOrder(long id, Dictionary<long, int> order)
        {
            int earliest = int.MaxValue;
            foreach (long peer in neighbors[id])
            {
                if (order.TryGetValue(peer, out int index)) earliest = Math.Min(earliest, index);
            }
            return earliest;
        }
    }

    private static Point Polar(double radius, double angle) =>
        new(radius * Math.Cos(angle), radius * Math.Sin(angle));

    private static void PlaceGlobalComponents(
        List<Component> components,
        Dictionary<long, Component> previous,
        Dictionary<long, Body> remembered,
        CancellationToken cancellationToken)
    {
        var retained = new List<Component>();
        var added = new List<Component>();
        var splitGroups = new Dictionary<Component, List<Component>>();
        foreach (Component component in components)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!component.Bodies.Any(body => remembered.ContainsKey(body.Id)))
            {
                added.Add(component);
                continue;
            }

            retained.Add(component);
            // 保留合并时的原始坐标，只排布来自同一旧分量且仍有重叠的拆分块。
            Component[] origins = component.Bodies
                .Select(body => previous.GetValueOrDefault(body.Id))
                .OfType<Component>()
                .Distinct()
                .ToArray();
            if (origins is [var origin] && !ReferenceEquals(origin, component))
            {
                if (!splitGroups.TryGetValue(origin, out var siblings))
                {
                    siblings = new();
                    splitGroups.Add(origin, siblings);
                }

                siblings.Add(component);
            }
        }

        foreach (List<Component> siblings in splitGroups.Values)
        {
            var arranged = new List<Rect>();
            foreach (Component part in siblings.OrderByDescending(HasPin).ThenByDescending(part => part.Bodies.Length))
            {
                cancellationToken.ThrowIfCancellationRequested();
                Rect bounds = Bounds(part);
                if (!HasPin(part) && arranged.Any(existing => Overlaps(existing, bounds)))
                {
                    double nextLeft = retained.Max(existing => Bounds(existing).Right) + ComponentGap;
                    Translate(part, new Vector(nextLeft - bounds.Left, 0));
                    bounds = Bounds(part);
                }

                arranged.Add(bounds);
            }
        }

        double top = retained.Count == 0 ? 0 : retained.Max(component => Bounds(component).Bottom) + ComponentGap;
        top = PlaceRows(added.Where(component => component.Bodies.Length > 1), top, cancellationToken);
        Component[] isolated = added.Where(component => component.Bodies.Length == 1).ToArray();
        if (isolated.Length == 0)
        {
            return;
        }

        // 孤点没有相互作用，单独散布，避免整齐的方阵影响全局轮廓。
        double nodeRadius = isolated[0].Bodies[0].Radius;
        double spacing = (ComponentGap + nodeRadius * 2) * 0.58;
        double spread = Math.Sqrt(isolated.Length - 1) * spacing + nodeRadius;
        for (int i = 0; i < isolated.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Point point = Polar(Math.Sqrt(i) * spacing, i * GoldenAngle);
            Translate(isolated[i], new Vector(spread + point.X, top + spread + point.Y));
        }
    }

    private static double PlaceRows(IEnumerable<Component> components, double top, CancellationToken cancellationToken)
    {
        var boxes = components.OrderByDescending(component => component.Bodies.Length)
            .Select(component => (Component: component, Bounds: Bounds(component)))
            .ToArray();
        if (boxes.Length == 0)
        {
            return top;
        }

        double area = boxes.Sum(box => (box.Bounds.Width + ComponentGap) * (box.Bounds.Height + ComponentGap));
        double rowWidth = Math.Max(boxes.Max(box => box.Bounds.Width), Math.Sqrt(area) * 1.35);
        double x = 0;
        double rowHeight = 0;
        foreach (var (component, bounds) in boxes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (x > 0 && x + bounds.Width > rowWidth)
            {
                top += rowHeight + ComponentGap;
                x = 0;
                rowHeight = 0;
            }

            Translate(component, new Vector(x - bounds.Left, top - bounds.Top));
            x += bounds.Width + ComponentGap;
            rowHeight = Math.Max(rowHeight, bounds.Height);
        }

        return top + rowHeight + ComponentGap;
    }

    private static bool HasPin(Component component) => component.Bodies.Any(body => body.IsPinned);

    private static bool Overlaps(Rect first, Rect second) =>
        first.Left < second.Right && first.Right > second.Left &&
        first.Top < second.Bottom && first.Bottom > second.Top;

    private static Rect Bounds(Component component)
    {
        Rect bounds = Rect.Empty;
        foreach (Body body in component.Bodies)
        {
            double radius = body.Radius;
            bounds.Union(new Rect(body.Position.X - radius, body.Position.Y - radius, radius * 2, radius * 2));
        }

        return bounds;
    }

    private static void Translate(Component component, Vector offset)
    {
        foreach (Body body in component.Bodies)
        {
            body.Position += offset;
        }

        component.Anchor += offset;
    }
}
