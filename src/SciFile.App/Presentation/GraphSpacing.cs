using System.Windows;

namespace SciFile.App.Presentation;

internal static class GraphSpacing
{
    public const double SoftRange = 8;

    public static double Minimum(double a, double b) => a + b + Math.Max(6, .35 * (a + b));

    public static double Push(double distance, double a, double b)
    {
        double t = Math.Clamp((Minimum(a, b) + SoftRange - distance) / SoftRange, 0, 1);
        return 3 * t * t;
    }

    // 初始布局、超预算概览和插值快照都可能未经求解，按固定点优先的顺序逐个放入网格。
    public static void Separate(RelationGraphLayoutNode[] nodes, CancellationToken token = default)
    {
        if (nodes.Length < 2) return;
        double largest = nodes.Max(n => n.GlyphRadius);
        double size = Minimum(largest, largest);
        var cells = new Dictionary<(int, int), int>(nodes.Length);
        int[] next = new int[nodes.Length];
        for (int group = 0; group < 2; group++)
        {
            for (int i = 0; i < nodes.Length; i++)
            {
                if ((i & 255) == 0) token.ThrowIfCancellationRequested();
                var node = nodes[i];
                if (node.IsFixed != (group == 0)) continue;
                Point at = node.Position;
                for (int pass = 0; !node.IsFixed; pass++)
                {
                    var (x, y) = Cell(at);
                    Point before = at;
                    bool conflict = false;
                    for (int row = y - 1; row <= y + 1; row++)
                    for (int col = x - 1; col <= x + 1; col++)
                    for (int j = cells.GetValueOrDefault((col, row), -1); j >= 0; j = next[j])
                    {
                        var other = nodes[j];
                        double min = Minimum(node.GlyphRadius, other.GlyphRadius);
                        if ((other.Position - at).LengthSquared >= min * min) continue;
                        conflict = true;
                        if (pass < 8)
                            at = other.Position + RelationGraphForces.Direction(other.Position, at, other.ObjectId, node.ObjectId, out _) * (min + .001);
                    }
                    if (!conflict) break;
                    if (pass >= 8 || at == before)
                    {
                        token.ThrowIfCancellationRequested();
                        double angle = pass * 2.399963229728653;
                        at = node.Position + new Vector(Math.Cos(angle), Math.Sin(angle)) * (Math.Sqrt(pass + 1) * size * .5);
                    }
                }
                nodes[i] = node with { Position = at };
                var cell = Cell(at);
                next[i] = cells.GetValueOrDefault(cell, -1);
                cells[cell] = i;
            }
        }
        (int, int) Cell(Point p) => ((int)Math.Floor(p.X / size), (int)Math.Floor(p.Y / size));
    }
}
