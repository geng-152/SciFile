using System.Windows;

namespace SciFile.App.Presentation;

// Time is measured in seconds, positions in graph units. The pointer prescribes
// one trajectory only. Releasing it simply restores that body's mobility.
internal sealed partial class RelationGraphDynamics
{
    private const int MaxBodies = 1024;
    private const int MaxSpringsPerBody = 6;
    private const double Step = 1d / 120;
    private double _scale;
    private readonly List<Body> _bodies = [];
    private readonly Dictionary<long, int> _indices = [];
    private readonly List<Spring> _springs = [];
    private Point _previous;
    private double _remainder, _releaseSeconds, _clock;
    private double _alpha = .3;
    private static readonly double Cooling = Math.Pow(.001, 1d / 600);
    private static readonly double Retention = Math.Sqrt(.6);
    private int _quiet;
    private bool _released;

    public RelationGraphDynamics(RelationGraphLayoutNode root, double scale)
    {
        _contactScale = _scale = scale;
        _previous = root.Position;
        _indices.Add(root.ObjectId, 0);
        _bodies.Add(new Body(root, 0, -1));
    }

    public long RootId => _bodies[0].Id;
    public Point RootPosition => _bodies[0].Position;
    public Point ReleaseStart => _bodies[0].ReleaseFrom;
    public bool IsPrepared { get; private set; }
    public int NodeCount => _bodies.Count;
    public IEnumerable<long> NodeIds
    {
        get { foreach (var body in _bodies) yield return body.Id; }
    }
    public bool Includes(long id) => _indices.ContainsKey(id);
    public Point PositionOf(long id) => _bodies[_indices[id]].Position;
    public Point OriginOf(long id) => _bodies[_indices[id]].Origin;
    public void ContinueFrom(Point point) => _bodies[0].Position = point;

    public void PrepareNeighborhood(IReadOnlyDictionary<long, RelationGraphLayoutNode> positions,
        Func<long, IEnumerable<long>> relatives, CancellationToken cancellationToken = default, Rect? visibleWorld = null,
        RelationGraphDynamics? previous = null)
    {
        if (IsPrepared) return;
        bool Visible(long id)
        {
            if (visibleWorld is not Rect bounds) return true;
            var n = positions[id];
            bounds.Inflate(n.GlyphRadius, n.GlyphRadius);
            return bounds.Contains(n.Position);
        }
        long[] direct = relatives(RootId).Distinct().OrderByDescending(Visible)
            .ThenBy(id => (positions[id].Position - RootPosition).LengthSquared).ThenBy(id => id).ToArray();
        for (int i = 0; i < NodeCount && NodeCount < MaxBodies; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = _bodies[i];
            // Small components can propagate tension beyond three hops.
            if (positions.Count > 256 && body.Depth == 3) break;
            foreach (long id in i == 0 ? direct : relatives(body.Id))
            {
                if (NodeCount == MaxBodies) break;
                if (positions[id].IsFixed || !_indices.TryAdd(id, NodeCount)) continue;
                _bodies.Add(new Body(positions[id], body.Depth + 1, i));
            }
        }
        int freshCount = NodeCount;
        if (previous != null)
        {
            // Preserve all in-flight bodies until the combined scene settles.
            // This keeps the existing spatial index valid for the static layer.
            foreach (var old in previous._bodies)
            {
                if (_indices.TryAdd(old.Id, NodeCount))
                    _bodies.Add(new Body(positions[old.Id], old.Depth + 1, -1));
                var body = _bodies[_indices[old.Id]];
                body.Origin = old.Origin;
                if (old.Id == RootId) continue;
                body.Velocity = old.Velocity;
                body.Slide = old.Slide;
                body.RecoveryAge = old.Depth == 0 ? previous._releaseSeconds : old.RecoveryAge;
                body.Carry = old.Carry * previous._alpha / .3;
                body.Anchor = old.Anchor;
            }
        }
        for (int i = 1; i < freshCount; i++)
            Connect(_bodies[i].Parent, i, positions[_bodies[i].Id]);
        // Keep the tension of links leaving the moving subgraph. A leaf has
        // no other anchor, a bridge or hub is restrained by its other links.
        for (int i = 0; i < NodeCount; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = _bodies[i];
            // Count all neighbours before limiting springs, including the fixed
            // boundary and links beyond the third hop.
            long[] links = i == 0 ? direct : relatives(body.Id).Distinct().ToArray();
            body.Degree = Math.Max(1, links.Length);
            // Direct tree springs have already been added. Reserve remaining
            // capacity for fixed neighbours, even when total degree is high.
            int budget = i == 0 ? MaxBodies - _bodies.Count(b => b.Parent == 0)
                : body.RecoveryAge >= 0 ? MaxBodies : MaxSpringsPerBody;
            foreach (long id in links)
            {
                if (budget <= 0) break;
                int other = _indices.GetValueOrDefault(id, -1);
                if (other >= 0 && (other <= i || _bodies[other].Parent == i)) continue;
                Connect(i, other, positions[id]);
                budget--;
            }
        }
        foreach (var body in _bodies)
        {
            body.Mobility = 1d / Math.Max(1, body.Degree);
            if (body.Inherited) continue;
            body.Carry = 1;
            if (body.RecoveryAge >= 0) continue;
            body.Anchor = body.Depth switch { 0 => direct.Length == 0 ? 0 : 42, 1 when body.Degree == 1 => 0, 1 => 6, 2 => 14, _ => 24 };
        }
        _positions = positions;
        double largest = _bodies.Max(b => b.Radius);
        _cellWidth = GraphSpacing.Minimum(largest, largest) + 3 * GraphSpacing.SoftRange;
        _next = new int[NodeCount];
        IsPrepared = true;

        void Connect(int i, int j, RelationGraphLayoutNode peer)
        {
            Body body = _bodies[i];
            double length = (body.Origin - (j < 0 ? peer.Position : _bodies[j].Origin)).Length;
            double rest = Math.Max(length, GraphSpacing.Minimum(body.Radius, peer.GlyphRadius));
            double ratio = length / Math.Max(240, 140 / _scale);
            _springs.Add(new(i, j, peer.ObjectId, peer.Position, rest, .35 + .65 / (1 + ratio * ratio),
                Math.Max(1, peer.LinkCount)));
        }
    }

    public bool FollowPointer(Point target)
    {
        bool changed = RootPosition != target;
        ContinueFrom(target);
        return changed;
    }

    public bool AdvanceNeighborhood(TimeSpan elapsed)
    {
        var target = RootPosition;
        var start = _previous;
        int steps = Substeps(elapsed.TotalSeconds);
        if (steps == 0) return true;
        var root = _bodies[0];
        root.Velocity = default;
        double motion = 0;
        for (int i = 1; i <= steps; i++)
        {
            root.Position = start + (target - start) * ((double)i / steps);
            motion = Math.Max(motion, Integrate(1));
        }
        _previous = root.Position = target;
        return start != target || motion * _scale > .015;
    }

    private int Substeps(double seconds)
    {
        _remainder += Math.Clamp(seconds, 0, 6 * Step);
        int count = (int)(_remainder / Step);
        _remainder -= count * Step;
        return count;
    }

    private double Integrate(double energy)
    {
        foreach (Body body in _bodies) body.Force = (body.Origin - body.Position) * body.Anchor;
        foreach (var spring in _springs)
        {
            var a = _bodies[spring.First];
            var b = spring.Second < 0 ? null : _bodies[spring.Second];
            int da = a.Degree, db = b?.Degree ?? spring.BoundaryDegree;
            var dir = RelationGraphForces.Direction(a.Position + a.Velocity * Step,
                b == null ? spring.Anchor : b.Position + b.Velocity * Step, a.Id, spring.OtherId, out double length);
            double stretch = length - spring.Rest;
            // Split each link's impulse once. A one-link leaf follows a hub
            // strongly, while two well-connected endpoints can stretch apart.
            double k = (stretch > 0 ? 620 : 75) * spring.Weight / Math.Min(da, db);
            var force = dir * Math.Clamp(stretch * k, -85000 / _scale, 85000 / _scale);
            a.Force += force * ((double)db / (da + db));
            if (b != null) b.Force -= force * ((double)da / (da + db));
        }
        double max = 0;
        for (int i = _released ? 0 : 1; i < NodeCount; i++)
        {
            var b = _bodies[i];
            if (b.RecoveryAge >= 0) b.RecoveryAge += Step;
            if (i == 0 || b.RecoveryAge >= 0)
            {
                // Bound the combined load, not just each individual spring.
                // A large hub can have a thousand taut links pulling together.
                double displacement = (b.Position - b.Origin).Length;
                double limit = Math.Min(28500 / _scale, 132 * displacement + 650 / _scale);
                b.Force *= (1 - Math.Exp(-(i == 0 ? _releaseSeconds : b.RecoveryAge) / .045)) /
                    Math.Sqrt(1 + b.Force.LengthSquared / (limit * limit));
            }
            if (!_released && b.Inherited) b.Carry *= Cooling;
            b.Velocity = RelationGraphForces.Limit((b.Velocity + b.Force * (Step * energy * b.Carry)) *
                Retention, 2400 / _scale);
            Vector change = b.Velocity * Step;
            b.Position += change;
            max = Math.Max(max, change.Length);
        }
        return Math.Max(max, SeparateMoving(energy));
    }

    public void RememberFrame(IReadOnlyDictionary<long, RelationGraphLayoutNode> displayed, TimeSpan interval = default)
    {
        foreach (var body in _bodies)
        {
            var shown = displayed[body.Id].Position;
            body.PaintedVelocity = body.Depth == 0 && interval.TotalSeconds is > 0 and < .1
                ? (shown - body.PaintedPosition) / interval.TotalSeconds : body.Velocity;
            body.PaintedPosition = shown;
            body.PaintedSlide = body.Slide;
        }
    }

    public void RestorePaintedPositions()
    {
        foreach (var body in _bodies)
        {
            body.Position = body.PaintedPosition;
            body.Velocity = body.PaintedVelocity;
            body.Slide = body.PaintedSlide;
        }
    }

    // Resume the visible pose without re-seeding the springs or projecting
    // a temporary overlap away from the pointer. Only the root loses velocity.
    public void Regrab(double scale)
    {
        _contactScale = _scale = scale;
        _released = false;
        _landing = null;
        _quiet = 0;
        _remainder = 0;
        _alpha = .3;
        _previous = RootPosition;
        _bodies[0].Velocity = _bodies[0].Slide = default;
    }

    public void Release(TimeSpan sincePaint = default, double inertia = 0)
    {
        _released = true;
        _clock = _releaseSeconds = _remainder = 0;
        foreach (Body body in _bodies)
        {
            body.ReleaseFrom = body.Position;
            // Contact correction is not momentum. Keep the spring velocity
            // but do not launch a leaf with the previous contact's push.
            body.Slide = default;
            if (body.Depth == 0)
                body.Velocity = RelationGraphForces.Limit(body.PaintedVelocity, 680 / _scale) *
                    (inertia * Math.Clamp(1 - sincePaint.TotalSeconds / .09, 0, 1));
        }
    }

    public bool AdvanceRelease(TimeSpan elapsed, double? displayScale = null)
    {
        int steps = Substeps(elapsed.TotalSeconds - _clock);
        _clock = elapsed.TotalSeconds;
        _contactScale = displayScale ?? _scale;
        // Do not combine a full slow frame of separation into a single jump.
        int landingSteps = 0;
        for (int i = 0; i < steps; i++)
        {
            if (_landing != null)
            {
                if (++landingSteps > 3) break;
                if (!AdvanceLanding(displayScale ?? _scale)) return false;
                continue;
            }
            _releaseSeconds += Step;
            // Dissipate residual stress instead of imposing a destination.
            _alpha *= Cooling;
            double energy = _alpha / .3;
            double change = Integrate(energy);
            _quiet = change * _scale < .025 ? _quiet + 1 : 0;
            if ((_quiet >= 10 && _releaseSeconds >= .2) || _alpha < .001)
            {
                PrepareLanding();
                landingSteps++;
                if (!AdvanceLanding(displayScale ?? _scale)) return false;
            }
        }
        return true;
    }

    public void CopyPositionsTo(Dictionary<long, RelationGraphLayoutNode> positions)
    {
        foreach (var body in _bodies)
            positions[body.Id] = positions[body.Id] with { Position = body.Position, IsFixed = false };
    }


    private sealed class Body(RelationGraphLayoutNode node, int depth, int parent)
    {
        public long Id { get; } = node.ObjectId;
        public int Depth { get; } = depth;
        public int Parent { get; } = parent;
        public bool Inherited => Parent < 0 && Depth > 0;
        public Point Origin = node.Position;
        public double RecoveryAge = -1, Carry = 1;
        public double Radius { get; } = node.GlyphRadius;
        public Point Position = node.Position, PaintedPosition = node.Position, ReleaseFrom;
        public Vector Velocity, PaintedVelocity, Force, Slide, PaintedSlide, Pressure;
        public double Contact;
        public double Mobility, Anchor;
        public int Degree;
        public int X, Y;
    }

    private readonly record struct Spring(int First, int Second, long OtherId, Point Anchor, double Rest, double Weight, int BoundaryDegree);
}
