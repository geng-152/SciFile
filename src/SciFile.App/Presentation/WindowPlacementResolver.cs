namespace SciFile.App.Presentation;

/// <summary>屏幕坐标系中的矩形（像素或 DIP 均可，调用方保证单位一致）。</summary>
public readonly record struct WindowRectArea(double Left, double Top, double Width, double Height)
{
    public double Right => Left + Width;
    public double Bottom => Top + Height;
}

/// <summary>上次保存的窗口布局原始值；位置缺失表示旧版本只保存过尺寸。</summary>
public readonly record struct SavedWindowPlacement(
    double? Left,
    double? Top,
    double Width,
    double Height,
    bool Maximized);

/// <summary>解析后的窗口布局：位置为 null 表示交给系统居中。</summary>
public readonly record struct WindowPlacement(
    double? Left,
    double? Top,
    double Width,
    double Height,
    bool Maximized,
    bool ClampedToVisibleArea);

/// <summary>
/// 把保存的窗口布局夹回当前可见桌面。纯函数：不读系统参数、不碰窗口对象，
/// 工作区与虚拟屏幕由调用方传入。
/// </summary>
public static class WindowPlacementResolver
{
    /// <summary>窗口至少要有这么大一块落在虚拟屏幕内，否则视为已离屏。</summary>
    public const double MinimumVisibleExtent = 80;

    public static WindowPlacement Resolve(
        SavedWindowPlacement? saved,
        double defaultWidth,
        double defaultHeight,
        double minWidth,
        double minHeight,
        WindowRectArea primaryWorkArea,
        WindowRectArea virtualScreen)
    {
        double requestedWidth = saved is { } sizeCandidate && double.IsFinite(sizeCandidate.Width) ? sizeCandidate.Width : defaultWidth;
        double requestedHeight = saved is { } heightCandidate && double.IsFinite(heightCandidate.Height) ? heightCandidate.Height : defaultHeight;
        double width = Clamp(requestedWidth, minWidth, Math.Max(minWidth, primaryWorkArea.Width));
        double height = Clamp(requestedHeight, minHeight, Math.Max(minHeight, primaryWorkArea.Height));
        bool maximized = saved?.Maximized == true;

        if (saved is not { Left: { } left, Top: { } top } || !double.IsFinite(left) || !double.IsFinite(top))
        {
            return new WindowPlacement(null, null, width, height, maximized, false);
        }

        double visibleWidth = Math.Min(left + width, virtualScreen.Right) - Math.Max(left, virtualScreen.Left);
        double visibleHeight = Math.Min(top + height, virtualScreen.Bottom) - Math.Max(top, virtualScreen.Top);
        if (visibleWidth >= MinimumVisibleExtent && visibleHeight >= MinimumVisibleExtent)
        {
            return new WindowPlacement(left, top, width, height, maximized, false);
        }

        // 显示器断开或坐标越界：退回主工作区居中，不让窗口消失。
        return new WindowPlacement(
            primaryWorkArea.Left + Math.Max(0, (primaryWorkArea.Width - width) / 2),
            primaryWorkArea.Top + Math.Max(0, (primaryWorkArea.Height - height) / 2),
            width,
            height,
            maximized,
            true);
    }

    private static double Clamp(double value, double min, double max)
    {
        if (!double.IsFinite(value)) return min;
        return Math.Clamp(value, min, Math.Max(min, max));
    }
}
