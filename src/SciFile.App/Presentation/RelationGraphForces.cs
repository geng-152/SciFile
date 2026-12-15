using System.Windows;

namespace SciFile.App.Presentation;

internal static class RelationGraphForces
{
    public const double SpringLength = 64;

    public static double SpringStiffness(int firstDegree, int secondDegree) =>
        0.08 / Math.Sqrt(Math.Max(1, Math.Min(firstDegree, secondDegree)));

    public static double SpringMagnitude(double distance, double length, double stiffness) =>
        (distance - length) * stiffness;

    public static double RepulsionMagnitude(double distance)
    {
        double boundedDistance = Math.Max(12, distance);
        return 1600 / (boundedDistance * boundedDistance);
    }

    public static Vector Direction(Point from, Point to, long fromId, long toId, out double distance)
    {
        Vector offset = to - from;
        distance = double.Hypot(offset.X, offset.Y);
        if (distance > 0)
        {
            return offset / distance;
        }

        // 重合时使用有序 ID 对取方向，交换端点后方向相反。
        ulong low = unchecked((ulong)Math.Min(fromId, toId));
        ulong high = unchecked((ulong)Math.Max(fromId, toId));
        ulong mixed = unchecked((low * 0x9E3779B97F4A7C15UL) ^ (high * 0xBF58476D1CE4E5B9UL));
        double angle = (mixed >> 11) * (Math.Tau / (1UL << 53));
        var direction = new Vector(Math.Cos(angle), Math.Sin(angle));
        return fromId < toId ? direction : -direction;
    }

    public static Vector Limit(Vector vector, double maximum)
    {
        double length = double.Hypot(vector.X, vector.Y);
        return length > maximum ? vector / length * maximum : vector;
    }
}
