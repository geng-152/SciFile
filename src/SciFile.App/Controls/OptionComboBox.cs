using System.Windows;
using System.Windows.Controls;

namespace SciFile.App.Controls;

public sealed class OptionComboBox : ComboBox
{
    public static readonly DependencyProperty EmptyTextProperty = DependencyProperty.Register(
        nameof(EmptyText), typeof(string), typeof(OptionComboBox), new PropertyMetadata("暂无选项"));
    public static readonly DependencyProperty ManualEntryTextProperty = DependencyProperty.Register(
        nameof(ManualEntryText), typeof(string), typeof(OptionComboBox), new PropertyMetadata("可手动输入"));

    public string EmptyText
    {
        get => (string)GetValue(EmptyTextProperty);
        set => SetValue(EmptyTextProperty, value);
    }

    public string ManualEntryText
    {
        get => (string)GetValue(ManualEntryTextProperty);
        set => SetValue(ManualEntryTextProperty, value);
    }

    protected override void OnDropDownOpened(EventArgs e)
    {
        if (!HasItems)
        {
            SetCurrentValue(IsDropDownOpenProperty, false);
            return;
        }

        base.OnDropDownOpened(e);
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == HasItemsProperty && !HasItems && IsDropDownOpen)
            SetCurrentValue(IsDropDownOpenProperty, false);
    }
}
