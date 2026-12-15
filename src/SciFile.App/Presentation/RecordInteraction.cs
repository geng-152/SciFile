using System.Windows;
using System.Windows.Input;
using SciFile.App.ViewModels;

namespace SciFile.App.Presentation;

internal enum SelectionActions { All, PrimaryAndMore, More }

internal static class RecordInteraction
{
    public static RecordSplitMode ToggleSplit(RecordSplitMode current, RecordSplitMode requested) =>
        current == requested ? RecordSplitMode.Single : requested;

    public static FileItemViewModel[] DragRows(FileItemViewModel pressed, FileItemViewModel[] selected) =>
        SelectionResolver.TargetSelection(pressed, selected.Contains(pressed) ? selected : []).ToArray();

    public static FileItemViewModel[] ClickRows(IList<FileItemViewModel> rows, FileItemViewModel pressed,
        FileItemViewModel[] selected, FileItemViewModel? anchor, ModifierKeys modifiers)
    {
        bool control = modifiers.HasFlag(ModifierKeys.Control);
        if (modifiers.HasFlag(ModifierKeys.Shift) && anchor is not null)
        {
            int start = rows.IndexOf(anchor), end = rows.IndexOf(pressed);
            if (start >= 0 && end >= 0)
            {
                var range = Enumerable.Range(Math.Min(start, end), Math.Abs(end - start) + 1)
                    .Select(index => rows[index]).Where(item => item.IsDetailsRecord);
                return (control ? selected.Union(range) : range).ToArray();
            }
        }
        if (!control) return [pressed];
        return selected.Contains(pressed) ? selected.Where(row => row != pressed).ToArray() : [.. selected, pressed];
    }

    public static SelectionActions ActionsFor(double width, bool trash) =>
        width >= (trash ? 300 : 380) ? SelectionActions.All :
        width >= 245 ? SelectionActions.PrimaryAndMore : SelectionActions.More;

    public static Point HintPosition(Point pointer, Size hint, Size bounds)
    {
        static double Fit(double coordinate, double length, double limit, double gap)
        {
            double after = coordinate + gap;
            double start = after + length <= limit ? after : coordinate - gap - length;
            return Math.Clamp(start, 0, Math.Max(0, limit - length));
        }
        return new(Fit(pointer.X, hint.Width, bounds.Width, 14), Fit(pointer.Y, hint.Height, bounds.Height, 18));
    }
}
