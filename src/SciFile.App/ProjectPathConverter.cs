using System.Globalization;
using System.Windows.Data;
using SciFile.App.Presentation;

namespace SciFile.App;

public sealed class ProjectPathConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        ProjectPathDisplay.Format(values[0] as string, values[1] as string);

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
