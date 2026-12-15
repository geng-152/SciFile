using System.Buffers;
using System.Windows;

namespace SciFile.App.Presentation;

/// <summary>按坐标分区，叶子保留稳定的输入索引。求解和绘制分别建立自己的坐标树。</summary>
internal sealed class RelationGraphSpatialTree
{
    private const int LeafSize = 8;
    private readonly Point[] _points;
    private readonly int[] _order;
    private readonly int[] _scratch;
    private readonly List<Cell> _cells = new();
    private readonly Cell[] _packed;

    public RelationGraphSpatialTree(Point[] points, CancellationToken cancellationToken = default)
    {
        _points = points;
        _order = Enumerable.Range(0, points.Length).ToArray();
        _scratch = new int[points.Length];
        if (points.Length > 0)
        {
            Build(0, points.Length, 0, cancellationToken);
        }
        _packed = _cells.ToArray();
        _cells.Clear();
    }

    public Vector RepulsionAt(int pointIndex, ReadOnlySpan<long> ids, double theta = 0.8)
    {
        Point point = _points[pointIndex];
        double forceX = 0, forceY = 0;
        double thetaSquared = theta * theta;
        // 24 层四叉树的深度优先待访问分区至多 1 + 3*24。
        Span<int> pending = stackalloc int[73];
        pending[0] = 0;
        int length = 1;
        while (length > 0)
        {
            ref readonly Cell cell = ref _packed[pending[--length]];
            double dx = point.X - cell.Center.X;
            double dy = point.Y - cell.Center.Y;
            double squared = dx * dx + dy * dy;
            double extent = Math.Max(cell.Bounds.Width, cell.Bounds.Height);
            if (squared > 0 && extent * extent < thetaSquared * squared && !cell.Bounds.Contains(point))
            {
                double weight = 1600 * cell.Count / (Math.Max(144, squared) * Math.Sqrt(squared));
                forceX += dx * weight;
                forceY += dy * weight;
                continue;
            }

            if (!cell.IsLeaf)
            {
                if (cell.First >= 0) pending[length++] = cell.First;
                if (cell.Second >= 0) pending[length++] = cell.Second;
                if (cell.Third >= 0) pending[length++] = cell.Third;
                if (cell.Fourth >= 0) pending[length++] = cell.Fourth;
                continue;
            }

            for (int i = cell.Start; i < cell.Start + cell.Count; i++)
            {
                int other = _order[i];
                if (other == pointIndex) continue;
                dx = point.X - _points[other].X;
                dy = point.Y - _points[other].Y;
                squared = dx * dx + dy * dy;
                if (squared > 0)
                {
                    double weight = 1600 / (Math.Max(144, squared) * Math.Sqrt(squared));
                    forceX += dx * weight;
                    forceY += dy * weight;
                }
                else
                {
                    Vector direction = RelationGraphForces.Direction(point, _points[other], ids[pointIndex], ids[other], out _);
                    double repel = RelationGraphForces.RepulsionMagnitude(0);
                    forceX -= direction.X * repel;
                    forceY -= direction.Y * repel;
                }
            }
        }
        return new Vector(forceX, forceY);
    }

    public void Collect(Rect world, int limit, List<int> output)
    {
        if (_packed.Length > 0 && limit > 0)
        {
            Collect(0, world, limit, output);
        }
    }

    // 所有可见分区轮流出一个候选，让绘制和碰撞检测提前用完名额时也能覆盖整幅图。
    // 游标仅属于本次查询，两个视口可同时使用同一份索引。
    public void CollectLabels(Rect world, int limit, List<int> output)
    {
        if (_packed.Length == 0 || limit <= output.Count) return;
        int[] cursors = ArrayPool<int>.Shared.Rent(_packed.Length);
        try
        {
            Array.Clear(cursors, 0, _packed.Length);
            while (output.Count < limit && NextLabel(0, world, cursors) is int index)
                output.Add(index);
        }
        finally
        {
            ArrayPool<int>.Shared.Return(cursors);
        }
    }

    private int? NextLabel(int index, Rect world, int[] cursors)
    {
        if (index < 0 || cursors[index] < 0) return null;
        ref int cursor = ref cursors[index];
        ref readonly Cell cell = ref _packed[index];
        if (world.IntersectsWith(cell.Bounds))
        {
            if (cell.IsLeaf)
            {
                while (cursor < cell.Count)
                {
                    int point = _order[cell.Start + cursor++];
                    if (world.Contains(_points[point])) return point;
                }
            }
            else
            {
                // 各分区的起始方向错开，相同视角重绘顺序保持不变。
                for (int i = 0; i < 4; i++)
                {
                    int child = ((index + cursor++) & 3) switch
                    {
                        0 => cell.First,
                        1 => cell.Fourth,
                        2 => cell.Second,
                        _ => cell.Third
                    };
                    if (NextLabel(child, world, cursors) is int point) return point;
                }
            }
        }
        cursor = -1;
        return null;
    }

    private readonly record struct Cell(Rect Bounds, Point Center, int Start, int Count, int First, int Second, int Third, int Fourth)
    {
        public bool IsLeaf => First < 0 && Second < 0 && Third < 0 && Fourth < 0;
    }

    private int Build(int start, int count, int depth, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        double x = 0, y = 0;
        for (int i = start; i < start + count; i++)
        {
            Point point = _points[_order[i]];
            minX = Math.Min(minX, point.X);
            minY = Math.Min(minY, point.Y);
            maxX = Math.Max(maxX, point.X);
            maxY = Math.Max(maxY, point.Y);
            x += point.X;
            y += point.Y;
        }

        var bounds = new Rect(new Point(minX, minY), new Point(maxX, maxY));
        int index = _cells.Count;
        var cell = new Cell(bounds, new Point(x / count, y / count), start, count, -1, -1, -1, -1);
        _cells.Add(cell);
        if (count <= LeafSize || depth == 24 || Math.Max(bounds.Width, bounds.Height) < 1e-7)
        {
            return index;
        }

        double midpointX = minX + bounds.Width / 2;
        double midpointY = minY + bounds.Height / 2;
        int Quadrant(Point point) => (point.X >= midpointX ? 1 : 0) + (point.Y >= midpointY ? 2 : 0);
        Span<int> counts = stackalloc int[4];
        counts.Clear();
        for (int i = start; i < start + count; i++)
        {
            counts[Quadrant(_points[_order[i]])]++;
        }

        Span<int> next = stackalloc int[4];
        next[0] = start;
        for (int i = 1; i < next.Length; i++)
        {
            next[i] = next[i - 1] + counts[i - 1];
        }

        for (int i = start; i < start + count; i++)
        {
            int pointIndex = _order[i];
            _scratch[next[Quadrant(_points[pointIndex])]++] = pointIndex;
        }

        Array.Copy(_scratch, start, _order, start, count);
        Span<int> children = stackalloc int[4];
        for (int i = 0; i < counts.Length; i++)
        {
            children[i] = counts[i] == 0 ? -1 : Build(next[i] - counts[i], counts[i], depth + 1, token);
        }

        _cells[index] = cell with { First = children[0], Second = children[1], Third = children[2], Fourth = children[3] };
        return index;
    }

    private void Collect(int cellIndex, Rect world, int limit, List<int> output)
    {
        if (cellIndex < 0 || output.Count >= limit)
        {
            return;
        }

        ref readonly Cell cell = ref _packed[cellIndex];
        if (!world.IntersectsWith(cell.Bounds))
        {
            return;
        }
        if (world.Contains(cell.Bounds))
        {
            output.AddRange(_order.AsSpan(cell.Start, Math.Min(cell.Count, limit - output.Count)));
            return;
        }

        if (!cell.IsLeaf)
        {
            Collect(cell.First, world, limit, output);
            Collect(cell.Second, world, limit, output);
            Collect(cell.Third, world, limit, output);
            Collect(cell.Fourth, world, limit, output);
            return;
        }

        for (int i = cell.Start; i < cell.Start + cell.Count && output.Count < limit; i++)
        {
            int pointIndex = _order[i];
            Point point = _points[pointIndex];
            if (world.Contains(point))
            {
                output.Add(pointIndex);
            }
        }
    }
}
