using System.Windows;

namespace SciFile.App.Presentation;

internal sealed partial class RelationGraphLayout
{
    private readonly record struct NodeSpec(long Id, int? Depth, int Degree, int LinkCount = 0)
    {
        // 半径与可见邻居数单调关联，并给高连接度的节点设上限。
        public double Radius => Math.Max(4 + Math.Min(8, Math.Sqrt(Degree)),
            RelationGraphLayoutNode.RadiusForLinks(LinkCount));

        public bool SameGeometry(NodeSpec other) =>
            Id == other.Id && Depth == other.Depth && Degree == other.Degree && Radius == other.Radius;
    }

    private sealed class Body(NodeSpec spec, Point position, bool pinned = false)
    {
        public NodeSpec Spec { get; } = spec;
        public long Id => Spec.Id;
        public double Radius { get; } = spec.Radius;
        public double Glyph { get; } = RelationGraphLayoutNode.RadiusForLinks(spec.LinkCount);
        public bool IsFixed => IsPinned || Spec.Depth == 0;
        public bool CanMove(IReadOnlySet<long>? movingNodes) => !IsFixed && (movingNodes is null || movingNodes.Contains(Id));
        public bool IsPinned { get; set; } = pinned;
        public Point Position { get; set; } = position;
        public Vector Velocity { get; set; }
    }

    private readonly record struct Spring(int First, int Second, double Length, double Stiffness);

    private sealed class Component(Body[] bodies, Spring[] springs, double[] layerRadii, bool warm)
    {
        private const double CollisionGap = 4;
        private const int ExactForceLimit = 256;
        private readonly Vector[] _forces = new Vector[bodies.Length];
        private readonly Vector[] _velocities = new Vector[bodies.Length];
        private readonly Point[] _positions = new Point[bodies.Length];
        private readonly long[] _ids = bodies.Length > ExactForceLimit ? bodies.Select(body => body.Id).ToArray() : [];
        private int _steps;
        private int _quietSteps;
        private double _temperature = warm ? 0.35 : 1;

        public Body[] Bodies { get; } = bodies;
        public Spring[] Springs { get; } = springs;
        public Point Anchor { get; set; } = Centroid(bodies);
        public bool IsSettled => Bodies.Length <= 1 || _steps == StepLimit || _quietSteps == 8;

        public void Reheat()
        {
            _temperature = 0.35;
            _steps = 0;
            _quietSteps = 0;
        }

        public void Advance(CancellationToken cancellationToken, IReadOnlySet<long>? movingNodes)
        {
            Array.Clear(_forces);
            foreach (Spring spring in Springs)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Body first = Bodies[spring.First];
                Body second = Bodies[spring.Second];
                Vector direction = RelationGraphForces.Direction(first.Position, second.Position, first.Id, second.Id, out double distance);
                Vector pull = direction * RelationGraphForces.SpringMagnitude(distance, spring.Length, spring.Stiffness);
                _forces[spring.First] += pull;
                _forces[spring.Second] -= pull;
            }

            AddRepulsion(cancellationToken, movingNodes);
            for (int i = 0; i < Bodies.Length; i++)
            {
                Body body = Bodies[i];
                _velocities[i] = !body.CanMove(movingNodes)
                    ? default
                    : RelationGraphForces.Limit(body.Velocity * 0.8 + (_forces[i] + AnchorForce(body)) * _temperature, 12);
                _positions[i] = body.Position + _velocities[i];
            }

            SeparateOverlaps(cancellationToken, movingNodes);
            cancellationToken.ThrowIfCancellationRequested();
            double largestDisplacement = 0;
            for (int i = 0; i < Bodies.Length; i++)
            {
                Body body = Bodies[i];
                Vector displacement = _positions[i] - body.Position;
                largestDisplacement = Math.Max(largestDisplacement, double.Hypot(displacement.X, displacement.Y));
                body.Position = _positions[i];
                body.Velocity = _velocities[i];
            }

            _quietSteps = largestDisplacement < 0.15 ? _quietSteps + 1 : 0;
            _temperature *= 0.97;
            _steps++;
        }

        private void AddRepulsion(CancellationToken cancellationToken, IReadOnlySet<long>? movingNodes)
        {
            if (Bodies.Length > ExactForceLimit)
            {
                var tree = new RelationGraphSpatialTree(Bodies.Select(body => body.Position).ToArray(), cancellationToken);
                int workers = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
                if (workers > 1 && Bodies.Length >= 4096)
                {
                    // 每个分区只写自己的节点力，保留 CPU 给窗口和输入线程。
                    Parallel.For(0, Bodies.Length, new ParallelOptions
                    {
                        CancellationToken = cancellationToken,
                        MaxDegreeOfParallelism = workers
                    }, RepelNode);
                }
                else
                {
                    for (int i = 0; i < Bodies.Length; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        RepelNode(i);
                    }
                }
                return;

                void RepelNode(int i)
                {
                    if (Bodies[i].CanMove(movingNodes))
                    {
                        _forces[i] += tree.RepulsionAt(i, _ids);
                    }
                }
            }

            for (int i = 0; i < Bodies.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Body first = Bodies[i];
                for (int j = i + 1; j < Bodies.Length; j++)
                {
                    Body second = Bodies[j];
                    Vector direction = RelationGraphForces.Direction(first.Position, second.Position, first.Id, second.Id, out double distance);
                    Vector repel = direction * RelationGraphForces.RepulsionMagnitude(distance);
                    _forces[i] -= repel;
                    _forces[j] += repel;
                }
            }
        }

        private Vector AnchorForce(Body body)
        {
            if (body.Spec.Depth is not int depth)
            {
                return RelationGraphForces.Limit((Anchor - body.Position) * 0.002, 0.8);
            }

            Vector direction = RelationGraphForces.Direction(default, body.Position, 0, body.Id, out double radius);
            return direction * Math.Clamp((layerRadii[depth] - radius) * 0.12, -4, 4);
        }

        private void SeparateOverlaps(CancellationToken cancellationToken, IReadOnlySet<long>? movingNodes)
        {
            for (int pass = 0; pass < 3; pass++)
            {
                if (Bodies.Length > ExactForceLimit)
                {
                    SeparateOccupiedCells(cancellationToken, movingNodes, pass == 0);
                    continue;
                }

                for (int i = 0; i < Bodies.Length; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    for (int j = i + 1; j < Bodies.Length; j++)
                    {
                        SeparatePair(i, j, movingNodes, pass == 0);
                    }
                }
            }
        }

        private readonly Dictionary<(long X, long Y), int>? _occupiedCells = bodies.Length > ExactForceLimit ? new(bodies.Length) : null;
        private readonly int[] _nextInCell = bodies.Length > ExactForceLimit ? new int[bodies.Length] : [];
        private readonly (long X, long Y)[] _cellOf = bodies.Length > ExactForceLimit ? new (long, long)[bodies.Length] : [];

        private void SeparateOccupiedCells(CancellationToken token, IReadOnlySet<long>? movingNodes, bool repel)
        {
            var cells = _occupiedCells!;
            cells.Clear();
            for (int i = 0; i < Bodies.Length; i++)
            {
                var cell = ((long)Math.Floor(_positions[i].X / _cellSize), (long)Math.Floor(_positions[i].Y / _cellSize));
                _cellOf[i] = cell;
                _nextInCell[i] = cells.GetValueOrDefault(cell, -1);
                cells[cell] = i;
            }

            for (int i = 0; i < Bodies.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                var (x, y) = _cellOf[i];
                long reach = (long)Math.Ceiling((GraphSpacing.Minimum(Bodies[i].Radius, _maxRadius) + GraphSpacing.SoftRange) / _cellSize);
                for (long row = y - reach; row <= y + reach; row++)
                {
                    for (long column = x - reach; column <= x + reach; column++)
                    {
                        for (int j = cells.GetValueOrDefault((column, row), -1); j > i; j = _nextInCell[j])
                        {
                            SeparatePair(i, j, movingNodes, repel);
                        }
                    }
                }
            }
        }

        private readonly double _maxRadius = bodies.Max(static body => body.Radius);
        private readonly double _cellSize = Math.Max(32, bodies.Max(static body => body.Radius) + 12 + CollisionGap);

        private void SeparatePair(int i, int j, IReadOnlySet<long>? movingNodes, bool repel)
        {
            Body first = Bodies[i];
            Body second = Bodies[j];
            bool firstMoves = first.CanMove(movingNodes);
            bool secondMoves = second.CanMove(movingNodes);
            if (!firstMoves && !secondMoves)
            {
                return;
            }

            double minimum = Math.Max(first.Radius + second.Radius + CollisionGap, GraphSpacing.Minimum(first.Glyph, second.Glyph));
            double range = minimum + (repel ? GraphSpacing.SoftRange : 0);
            if ((_positions[j] - _positions[i]).LengthSquared >= range * range)
            {
                return;
            }

            Vector direction = RelationGraphForces.Direction(_positions[i], _positions[j], first.Id, second.Id, out double distance);
            int movingEnds = firstMoves && secondMoves ? 2 : 1;
            double push = repel ? GraphSpacing.Push(distance, first.Glyph, second.Glyph) : 0;
            Vector correction = direction * (Math.Max(push, minimum - distance) / movingEnds);
            if (firstMoves) _positions[i] -= correction;
            if (secondMoves) _positions[j] += correction;
        }

        private static Point Centroid(Body[] values)
        {
            double x = 0;
            double y = 0;
            foreach (Body value in values)
            {
                x += value.Position.X;
                y += value.Position.Y;
            }

            return new Point(x / values.Length, y / values.Length);
        }
    }
}
