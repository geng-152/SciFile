using System.Windows;
using System.Windows.Controls;

namespace SciFile.App.Controls;

/// <summary>Gives peer actions the same rendered width and wraps whole buttons on narrow windows.</summary>
internal sealed class ActionButtonPanel : Panel
{
    private const double Gap = 8;
    private double _itemWidth;
    private double _itemHeight;

    protected override Size MeasureOverride(Size availableSize)
    {
        _itemWidth = _itemHeight = 0;
        int count = 0;
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _itemWidth = Math.Max(_itemWidth, child.DesiredSize.Width);
            count++;
        }

        if (count == 0) return new Size(0, 0);
        _itemWidth = Math.Min(_itemWidth, availableSize.Width);
        foreach (UIElement child in InternalChildren)
        {
            if (child.Visibility == Visibility.Collapsed) continue;
            child.Measure(new Size(_itemWidth, double.PositiveInfinity));
            _itemHeight = Math.Max(_itemHeight, child.DesiredSize.Height);
        }

        int columns = ColumnsThatFit(availableSize.Width, count);
        int rows = (count + columns - 1) / columns;
        return new Size(columns * (_itemWidth + Gap) - Gap, rows * (_itemHeight + Gap) - Gap);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var items = InternalChildren.Cast<UIElement>().Where(child => child.Visibility != Visibility.Collapsed).ToArray();
        if (items.Length == 0) return finalSize;
        int columns = ColumnsThatFit(finalSize.Width, items.Length);
        for (int index = 0; index < items.Length; index++)
        {
            int column = index % columns;
            int row = index / columns;
            int rowCount = Math.Min(columns, items.Length - row * columns);
            double rowWidth = rowCount * (_itemWidth + Gap) - Gap;
            double left = HorizontalAlignment == HorizontalAlignment.Right ? Math.Max(0, finalSize.Width - rowWidth) : 0;
            items[index].Arrange(new Rect(left + column * (_itemWidth + Gap), row * (_itemHeight + Gap), _itemWidth, _itemHeight));
        }
        return finalSize;
    }

    private int ColumnsThatFit(double width, int count)
        => double.IsFinite(width) ? Math.Max(1, (int)Math.Min(count, Math.Floor((width + Gap) / (_itemWidth + Gap)))) : count;
}
