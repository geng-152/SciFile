namespace SciFile.App.Presentation;

internal static class SelectionTiming
{
    public const int QuietMilliseconds = 120;
    public static bool ShouldDefer(TimeSpan? sinceLast) =>
        sinceLast.HasValue && sinceLast.Value < TimeSpan.FromMilliseconds(QuietMilliseconds);
}
