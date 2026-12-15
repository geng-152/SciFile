using System.Windows;

namespace SciFile.App.Presentation;

internal sealed partial class RelationGraphDynamics
{
    // Static positions are queried only near the affected bodies. They never
    // stop a mouse gesture, even when a dense area has thousands of points.
    private readonly int[] _cells = new int[4096];
    private int[] _next = [];
    private readonly List<int> _query = [];
    private RelationGraphDrawingIndex? _index;
    private IReadOnlyDictionary<long, RelationGraphLayoutNode> _positions = null!;
    private IReadOnlySet<long>? _moved;
    private double _cellWidth, _contactScale;

    public void SetSurroundings(RelationGraphDrawingIndex? index, IReadOnlySet<long>? moved = null)
    {
        _index = index;
        _moved = moved;
    }

    private static int Bucket(int x, int y) => unchecked((x * 73856093 ^ y * 19349663) & 4095);

    private void Insert(int i)
    {
        var b = _bodies[i];
        b.X = (int)Math.Floor(b.Position.X / _cellWidth);
        b.Y = (int)Math.Floor(b.Position.Y / _cellWidth);
        int slot = Bucket(b.X, b.Y);
        _next[i] = _cells[slot];
        _cells[slot] = i;
    }

    // Accumulate all contacts before moving either endpoint. A dense group
    // must not apply the full per-node speed budget once for every neighbour.
    private double SeparateMoving(double energy)
    {
        Array.Fill(_cells, -1);
        foreach (Body b in _bodies)
        {
            b.Pressure = default;
            // A moving grip can cross other nodes. Fade in clearance as it
            // slows, while the springs are still active, not after they stop.
            if (!_released && b.RecoveryAge < 0) b.Contact = b.Depth == 0 ? 0 : 1;
            else
            {
                double speed = b.Velocity.Length * _contactScale;
                double age = b.RecoveryAge >= 0 ? b.RecoveryAge : _releaseSeconds;
                b.Contact = Math.Clamp(1 - speed / 55, 0, 1) * Math.Clamp((age - .04) / .12, 0, 1);
            }
        }
        for (int i = 0; i < NodeCount; i++)
        {
            var b = _bodies[i];
            if (b.Contact == 0) continue;
            int x = (int)Math.Floor(b.Position.X / _cellWidth);
            int y = (int)Math.Floor(b.Position.Y / _cellWidth);
            for (int row = y - 1; row <= y + 1; row++)
            for (int col = x - 1; col <= x + 1; col++)
            for (int j = _cells[Bucket(col, row)]; j >= 0; j = _next[j])
            {
                var peer = _bodies[j];
                if (peer.X != col || peer.Y != row) continue;
                double min = GraphSpacing.Minimum(b.Radius, peer.Radius);
                double gap = (_released ? 1 : 3) * GraphSpacing.SoftRange;
                double range = min + gap;
                if ((peer.Position - b.Position).LengthSquared >= range * range) continue;
                var axis = RelationGraphForces.Direction(peer.Position, b.Position, peer.Id, b.Id, out double distance);
                // Preserve the clearances of unrelated branches at rest.
                range = Math.Clamp((peer.Origin - b.Origin).Length, min, range);
                if (distance >= range) continue;
                double proximity = (range - distance) / gap;
                double push = Math.Max(min + .45 - distance, 1.6 * proximity * proximity * energy);
                double share = b.Mobility / (b.Mobility + peer.Mobility);
                var delta = axis * (push * Math.Min(b.Contact, peer.Contact));
                if (!_released) delta *= 3;
                b.Pressure += delta * share;
                peer.Pressure -= delta * (1 - share);
            }
            if (_released) CheckStatic(b, project: false);
            Insert(i);
        }
        double max = 0;
        foreach (Body b in _bodies)
        {
            if (!_released && b.Depth == 0) continue;
            bool returning = _released || b.RecoveryAge >= 0;
            var desired = RelationGraphForces.Limit(b.Pressure * 17, (returning ? 47 : 175) / _contactScale);
            b.Slide += RelationGraphForces.Limit((desired - b.Slide) * .24,
                (returning ? 260 : 3200) * Step / _contactScale);
            if (returning) b.Slide = RelationGraphForces.Limit(b.Slide, 47 / _contactScale);
            Vector change = b.Slide * Step;
            b.Position += change;
            max = Math.Max(max, change.Length);
        }
        return max;
    }

    // The index may predate the previous gesture. Ignore its stale slots
    // and also query the live positions until the rebuilt index arrives.
    private bool CheckStatic(Body b, bool project = true)
    {
        if (NodeCount == _positions.Count) return false;
        bool conflict = false;
        if (_index == null)
        {
            foreach (var pair in _positions) Consider(pair.Value);
        }
        else
        {
            double extent = GraphSpacing.Minimum(b.Radius, _index.MaxGlyphRadius);
            var bounds = new Rect(b.Position, b.Position);
            bounds.Inflate(extent, extent);
            _query.Clear();
            _index.SelectNodes(bounds, int.MaxValue, _query);
            foreach (int slot in _query)
            {
                var n = _index.GetNode(slot);
                if (_moved?.Contains(n.ObjectId) != true) Consider(n);
            }
            if (_moved != null)
                foreach (long id in _moved) Consider(_positions[id]);
        }
        return conflict;

        void Consider(RelationGraphLayoutNode n)
        {
            if (Includes(n.ObjectId)) return;
            double min = GraphSpacing.Minimum(b.Radius, n.GlyphRadius);
            if ((n.Position - b.Position).LengthSquared >= min * min) return;
            conflict = true;
            if (project) Project(b, n.Position, n.ObjectId, min);
            else
            {
                var axis = RelationGraphForces.Direction(n.Position, b.Position, n.ObjectId, b.Id, out double distance);
                b.Pressure += axis * ((min + .45 - distance) * b.Contact);
            }
        }
    }

    private static void Project(Body b, Point other, long id, double min)
    {
        var dir = RelationGraphForces.Direction(other, b.Position, id, b.Id, out _);
        b.Position = other + dir * (min + .0001);
    }

    // Compute a collision-free landing once. Ease the residual separation
    // instead of teleporting trapped nodes on the last physics tick.
    private Point[]? _landing;

    private void PrepareLanding()
    {
        var targets = _bodies.Select(b => b.Position).ToArray();
        FinishContacts();
        for (int i = 0; i < NodeCount; i++)
            (_bodies[i].Position, targets[i]) = (targets[i], _bodies[i].Position);
        _landing = targets;
    }

    private bool AdvanceLanding(double displayScale)
    {
        bool moving = false;
        for (int i = 0; i < NodeCount; i++)
        {
            var b = _bodies[i];
            var delta = _landing![i] - b.Position;
            double distance = delta.Length * displayScale;
            if (distance <= .035)
            {
                b.Position = _landing[i];
                b.Velocity = default;
                continue;
            }

            // Landing starts at rest. Bound acceleration as well as speed,
            // and leave room to brake before reaching the nearest free spot.
            const double acceleration = 900;
            double braking = Math.Sqrt(2 * acceleration * distance) * .85;
            double desired = Math.Min(96, Math.Min(braking, distance * 14));
            double speed = Math.Min(desired, b.Velocity.Length * displayScale + acceleration * Step);
            b.Velocity = delta * (speed / distance);
            b.Position += b.Velocity * Step;
            moving = true;
        }
        return moving;
    }

    // A correction may expose a different obstacle. Requery until clear,
    // resolving the dragged node first and then the nearest link layers.
    public void FinishContacts()
    {
        Array.Fill(_cells, -1);
        for (int i = 0; i < NodeCount; i++)
        {
            Body b = _bodies[i];
            b.Velocity = b.Slide = default;
            var start = b.Position;
            for (int pass = 0; ; pass++)
            {
                bool conflict = CheckStatic(b);
                int x = (int)Math.Floor(b.Position.X / _cellWidth);
                int y = (int)Math.Floor(b.Position.Y / _cellWidth);
                for (int row = y - 1; row <= y + 1; row++)
                for (int col = x - 1; col <= x + 1; col++)
                for (int j = _cells[Bucket(col, row)]; j >= 0; j = _next[j])
                {
                    Body peer = _bodies[j];
                    if (peer.X != col || peer.Y != row) continue;
                    var min = GraphSpacing.Minimum(b.Radius, peer.Radius);
                    if ((b.Position - peer.Position).LengthSquared >= min * min) continue;
                    Project(b, peer.Position, peer.Id, min);
                    conflict = true;
                }
                if (!conflict) break;
                if (pass >= 12)
                {
                    double angle = pass * 2.399963229728653;
                    b.Position = start + new Vector(Math.Cos(angle), Math.Sin(angle)) *
                        (Math.Sqrt(pass - 11) * GraphSpacing.Minimum(b.Radius, 4) * .5);
                }
            }
            Insert(i);
        }
    }
}
