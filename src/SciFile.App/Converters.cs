using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using SciFile.App.Presentation;
using SciFile.Core.Domain;

namespace SciFile.App;

public sealed class RelationRowTextConverter : IMultiValueConverter
{
    // Detail loads replace each relation collection as a whole; the previous collection may be collected.
    private readonly ConditionalWeakTable<IEnumerable<object>, HashSet<string>> _repeatedNames = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        string? root = values[1] as string;
        if (values.Length == 2)
        {
            string hint = RelationRowText.Hint(values[0], root);
            return hint.Length > 0 ? hint : DependencyProperty.UnsetValue;
        }

        return values[2] is IEnumerable<object> group
            ? RelationRowText.Detail(values[0], _repeatedNames.GetValue(group, RelationRowText.RepeatedNames), root)
            : string.Empty;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class EqualValuesConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
        => values.Length == 2 && Equals(values[0], values[1]);
    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>布尔取反，用于同一状态驱动的两个互斥入口（如网格 / 表格切换）。</summary>
public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool flag ? !flag : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool flag ? !flag : false;
}

/// <summary>布尔取反后转可见性：值为 true 时折叠，值为 false 时显示。</summary>
public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool flag && flag ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>
/// 覆盖层滚动条滑块：长度按最小可读长度看守，Margin 给出真实比例位置。
/// values = [ScrollBar, ActualHeight, ActualWidth, ViewportSize, Maximum, Value]；parameter = Height / Width / Margin。
/// </summary>
public sealed class ScrollThumbGeometryConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 6 || values[0] is not ScrollBar bar)
        {
            return DependencyProperty.UnsetValue;
        }

        bool vertical = bar.Orientation == Orientation.Vertical;
        double track = vertical ? bar.ActualHeight : bar.ActualWidth;
        Presentation.ScrollThumbGeometry geometry = Presentation.ScrollThumbMetrics.Compute(
            track, ToNumber(values[3]), ToNumber(values[4]), ToNumber(values[5]));
        return (parameter as string) switch
        {
            "Width" => vertical ? double.NaN : geometry.Length,
            "Margin" => vertical
                ? new Thickness(2, geometry.Offset, 2, 0)
                : new Thickness(geometry.Offset, 2, 0, 2),
            _ => vertical ? geometry.Length : double.NaN
        };
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static double ToNumber(object value) => value is double number ? number : double.NaN;
}

/// <summary>空字符串转可见性；ConverterParameter=Invert 时改为「空串显示、非空折叠」。</summary>
public sealed class StringEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool isEmpty = string.IsNullOrWhiteSpace(value as string);
        bool invert = string.Equals(parameter as string, "Invert", StringComparison.OrdinalIgnoreCase);
        bool visible = invert ? isEmpty : !isEmpty;
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>将字段类型枚举转换为中文用户可见名称。</summary>
public sealed class FieldDataTypeLabelConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is FieldDataType dt ? FieldDataTypeHelper.ToDisplayLabel(dt) : value?.ToString() ?? string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
