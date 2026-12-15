namespace SciFile.App.Presentation;

internal enum WorkspaceMode { Compact, Split, Wide }

internal readonly record struct WorkspaceLayout(WorkspaceMode Mode, double Left, double Right)
{
    public const double SplitterWidth = 8;
    public const double PaneRailWidth = 30;
    public const double MinimumFileWidth = 400;
    public const double MinimumLeft = 176;
    public const double MaximumLeft = 300;
    public const double MinimumRight = 264;
    public const double MaximumRight = 640;

    public static WorkspaceLayout Resolve(double width, double height, bool leftOpen, bool rightOpen, double leftPreference, double rightPreference)
    {
        var mode = width >= 900 && height >= 560 ? WorkspaceMode.Wide
            : width >= 720 && height >= 520 ? WorkspaceMode.Split : WorkspaceMode.Compact;
        var progress = Math.Clamp((width - 900) / 580, 0, 1);
        double left = mode == WorkspaceMode.Wide && leftOpen
            ? Math.Clamp(double.IsFinite(leftPreference) ? leftPreference : Math.Round(184 + 32 * progress), MinimumLeft, MaximumLeft) : 0;
        double right = mode != WorkspaceMode.Compact && rightOpen
            ? Math.Clamp(double.IsFinite(rightPreference) ? rightPreference : Math.Round(280 + 40 * progress), MinimumRight, MaximumRight) : 0;
        double available = width - MinimumFileWidth
            - (left > 0 ? SplitterWidth : PaneRailWidth)
            - (right > 0 ? SplitterWidth : PaneRailWidth);
        if (left > 0) left = Math.Clamp(available - right, MinimumLeft, left);
        if (right > 0) right = Math.Clamp(available - left, MinimumRight, right);
        return new WorkspaceLayout(mode, left, right);
    }
}
