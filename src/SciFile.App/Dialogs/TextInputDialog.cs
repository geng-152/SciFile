using SciFile.App.Controls;
using System.Windows;
using System.Windows.Controls;

namespace SciFile.App.Dialogs;

/// <summary>
/// 单行文本确认对话框（新建/重命名/彻底删除输入名等共用）。
/// WPF 的 IsDefault 只负责回车触发点击，不会自动关闭对话框，确定按钮必须显式写回 DialogResult，
/// 否则点了没有反应（2026-12-10 用户实测「彻底删除」无响应缺陷的根因）。
/// </summary>
internal static class TextInputDialog
{
    /// <returns>Trim 后的输入；取消时 null。</returns>
    public static string? Create(
        Window owner, string title, string initial, string hint,
        Func<string, bool>? validate = null, string okLabel = "保存", string? label = null)
    {
        var dialog = new Window
        {
            Owner = owner,
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        if (label is not null)
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6) });
        var input = new TextBox { Text = initial, MaxLength = 100 };
        var ok = DialogActionButtons.Create(okLabel, isDefault: true);
        ok.IsEnabled = validate is null || validate(initial);
        ok.Click += (_, _) => { if (validate is null || validate(input.Text)) dialog.DialogResult = true; };
        input.TextChanged += (_, _) => ok.IsEnabled = validate is null || validate(input.Text);
        panel.Children.Add(input);
        panel.Children.Add(new TextBlock { Text = hint, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 12) });
        var buttons = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(ok);
        buttons.Children.Add(DialogActionButtons.Create("取消", isCancel: true));
        panel.Children.Add(buttons);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        return dialog.ShowDialog() == true ? input.Text.Trim() : null;
    }
}
