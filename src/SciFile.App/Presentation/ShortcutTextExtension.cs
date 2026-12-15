using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;

namespace SciFile.App.Presentation;

public sealed class ShortcutTextExtension(ShortcutAction action) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding($"[{action}]") { Source = (Application.Current as App)?.Shortcuts, Mode = BindingMode.OneWay }
            .ProvideValue(serviceProvider);
}
