namespace SciFile.App.Presentation;

/// <summary>条目区里被按下的导航键；只覆盖主页键盘翻页用到的四个键。</summary>
public enum RecordNavKey
{
    Home,
    End,
    PageUp,
    PageDown,
}

/// <summary>键盘导航要先对滚动容器执行的动作；调用方据此调用对应的 ScrollViewer 方法。</summary>
public enum RecordNavScrollAction
{
    ToTop,
    ToBottom,
    PageUp,
    PageDown,
}

/// <summary>
/// 一次键盘导航的完整计划：滚动动作、单选要落到的条目、端点补页方向，
/// 以及翻屏后是否需要把选中项补滚进可视区。
/// </summary>
/// <param name="TargetIndex">单选时要选中的条目下标；已在端点时可能等于当前下标。</param>
/// <param name="BoundaryDirection">端点补页方向：-1 向上、1 向下、0 不区分；交给延迟补页判定。</param>
/// <param name="Scroll">先执行的滚动动作。</param>
/// <param name="MoveSelection">是否移动单选；多选时保持已有选择。</param>
/// <param name="NudgeIntoView">翻屏后选中项没变（已到端点）时不要再把视图拽回端点。</param>
public readonly record struct RecordNavPlan(
    int TargetIndex,
    int BoundaryDirection,
    RecordNavScrollAction Scroll,
    bool MoveSelection,
    bool NudgeIntoView);

/// <summary>
/// 主页条目区的 Home/End/PageUp/PageDown 判定。纯函数：不读控件、不碰视觉树，
/// 条目数、当前选择、视口高度与实测行高由调用方传入。
/// </summary>
public static class RecordKeyboardNavigation
{
    /// <summary>还没生成行容器时按这个高度估算一屏行数。</summary>
    public const double FallbackRowHeight = 30;

    /// <summary>行高下限：卡片行被折叠成极小高度时，不能把一屏算成几百行。</summary>
    public const double MinimumRowHeight = 24;

    /// <summary>端点与可见性判定的像素容差；虚拟化面板的偏移常带小数误差。</summary>
    public const double VisibilityTolerance = 0.5;

    /// <summary>一屏能放下几行；至少算一行，避免视口为 0 时翻屏不动。</summary>
    public static int EstimateVisibleRows(double viewportHeight, double measuredRowHeight)
    {
        double rowHeight = measuredRowHeight <= 0 ? FallbackRowHeight : measuredRowHeight;
        return Math.Max(1, (int)Math.Round(viewportHeight / Math.Max(MinimumRowHeight, rowHeight)));
    }

    /// <summary>解析一次导航按键；条目区为空时返回 false，调用方据此不接管按键。</summary>
    public static bool TryResolve(
        RecordNavKey key,
        int itemCount,
        int selectedIndex,
        int selectedCount,
        double viewportHeight,
        double measuredRowHeight,
        out RecordNavPlan plan)
    {
        plan = default;
        if (itemCount <= 0)
        {
            return false;
        }

        bool moveSelection = selectedCount <= 1;
        switch (key)
        {
            case RecordNavKey.Home:
                plan = new RecordNavPlan(0, -1, RecordNavScrollAction.ToTop, moveSelection, NudgeIntoView: false);
                return true;
            case RecordNavKey.End:
                plan = new RecordNavPlan(itemCount - 1, 1, RecordNavScrollAction.ToBottom, moveSelection, NudgeIntoView: false);
                return true;
            case RecordNavKey.PageUp:
            {
                int visible = EstimateVisibleRows(viewportHeight, measuredRowHeight);
                int target = selectedIndex <= 0 ? 0 : Math.Max(0, selectedIndex - visible);
                return Succeed(key, target, moveSelection, selectedIndex, out plan);
            }
            default:
            {
                int visible = EstimateVisibleRows(viewportHeight, measuredRowHeight);
                // 尚未选中任何条目时从 -1 起算，第一次翻屏落到首屏最后一行。
                int target = Math.Min(itemCount - 1, (selectedIndex < 0 ? -1 : selectedIndex) + visible);
                return Succeed(key, target, moveSelection, selectedIndex, out plan);
            }
        }
    }

    private static bool Succeed(RecordNavKey key, int target, bool moveSelection, int selectedIndex, out RecordNavPlan plan)
    {
        bool pageUp = key == RecordNavKey.PageUp;
        plan = new RecordNavPlan(
            target,
            pageUp ? -1 : 1,
            pageUp ? RecordNavScrollAction.PageUp : RecordNavScrollAction.PageDown,
            moveSelection,
            NudgeIntoView: moveSelection && target != selectedIndex);
        return true;
    }

    /// <summary>行容器是否完整落在可视区内（顶/底各允许 <see cref="VisibilityTolerance"/> 像素误差）。</summary>
    public static bool IsRowFullyVisible(double rowTop, double rowHeight, double viewportHeight) =>
        rowHeight > 0 &&
        rowTop >= -VisibilityTolerance &&
        rowTop + rowHeight <= viewportHeight + VisibilityTolerance;
}
