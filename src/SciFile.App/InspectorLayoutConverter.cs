using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace SciFile.App;

/// <summary>Stack field names above their inputs when the inspector is too narrow for a readable row.</summary>
public sealed class InspectorLayoutConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        bool narrow = value is double width && width < 420;
        return (parameter as string) switch
        {
            // 固定标签列宽，避免共享尺寸把窄栏下的值挤压到不可读。
            "LabelWidth" => narrow ? new GridLength(0) : new GridLength(92),
            "LabelSpan" => narrow ? 4 : 1,
            // 宽栏保留单行省略（完整名称在 ToolTip 中），窄栏整行换行显示完整名称。
            "LabelWrap" => narrow ? TextWrapping.Wrap : TextWrapping.NoWrap,
            "LabelTrimming" => narrow ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            _ => narrow ? 1 : 0
        };
    }
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;
}
