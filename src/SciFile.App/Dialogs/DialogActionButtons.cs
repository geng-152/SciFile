using System.Windows;
using System.Windows.Controls;

namespace SciFile.App.Dialogs;

/// <summary>
/// 对话框操作按钮统一入口：所有「确定 / 保存 / 创建 / 取消 / 关闭」按钮走同一样式，
/// 高度、最小宽度与内边距一致，不再逐个手调 Width/Padding。
/// </summary>
internal static class DialogActionButtons
{
    public static Button Create(string content, bool isDefault = false, bool isCancel = false)
    {
        var button = new Button { Content = content };
        button.SetResourceReference(FrameworkElement.StyleProperty, "App.DialogActionButton");
        if (isDefault)
        {
            button.IsDefault = true;
        }

        if (isCancel)
        {
            button.IsCancel = true;
        }

        return button;
    }
}
