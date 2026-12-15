namespace SciFile.App.Presentation;

/// <summary>滚动条滑块的视觉长度与顶端偏移（像素）。</summary>
public readonly record struct ScrollThumbGeometry(double Length, double Offset);

/// <summary>
/// WPF 的 Track 严格按 viewport/extent 比例分配滑块长度，并完全忽略 Thumb.MinHeight，
/// 因此分页加载后滑块会缩成几像素的小点。这里给覆盖层滑块一个最小可读长度，
/// 位置仍按真实滚动比例计算。
/// </summary>
public static class ScrollThumbMetrics
{
    public const double MinimumThumbLength = 40;

    public static ScrollThumbGeometry Compute(
        double trackLength,
        double viewportSize,
        double maximum,
        double value,
        double minimumThumbLength = MinimumThumbLength)
    {
        if (!(trackLength > 0))
        {
            return new ScrollThumbGeometry(0, 0);
        }

        double safeMaximum = double.IsFinite(maximum) && maximum > 0 ? maximum : 0;
        double safeViewport = double.IsFinite(viewportSize) && viewportSize > 0 ? viewportSize : 0;
        if (safeMaximum <= 0 || safeViewport <= 0)
        {
            return new ScrollThumbGeometry(trackLength, 0);
        }

        double length = Math.Clamp(
            trackLength * safeViewport / (safeMaximum + safeViewport),
            Math.Min(minimumThumbLength, trackLength),
            trackLength);
        double ratio = double.IsFinite(value) ? Math.Clamp(value / safeMaximum, 0d, 1d) : 0d;
        double offset = (trackLength - length) * ratio;
        return new ScrollThumbGeometry(length, offset);
    }
}
