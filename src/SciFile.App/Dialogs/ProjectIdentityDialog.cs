using SciFile.App.Controls;
using System.Windows;
using System.Windows.Controls;
using SciFile.Core.Projects;

namespace SciFile.App.Dialogs;

/// <summary>无法自动确定打开方式时，请用户确认是否沿用原项目或作为独立副本打开。</summary>
internal static class ProjectIdentityDialog
{
    public static ProjectIdentityChoice? Ask(Window owner, ProjectLocationConflictException conflict)
    {
        var window = new Window
        {
            Owner = owner,
            Title = "打开项目",
            Width = 560,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock { Text = "请确认项目打开方式", TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
        root.Children.Add(new TextBlock { Text = conflict.Message, TextWrapping = TextWrapping.Wrap, Opacity = 0.8, Margin = new Thickness(0, 8, 0, 12) });
        root.Children.Add(new TextBlock
        {
            Text = conflict.CopyOnly
                ? "原项目仍在。这里的副本会保留已有的整理信息，之后的修改互不影响。"
                : "如果这是你一直在用的项目，请选「继续使用原项目」。\n如果想把这份项目和原项目分开管理，请选「作为独立副本打开」。副本会保留已有的整理信息，之后的修改互不影响。",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14),
        });
        var buttons = new ActionButtonPanel { HorizontalAlignment = HorizontalAlignment.Right };
        Button moved = DialogActionButtons.Create("继续使用原项目", isDefault: true);
        moved.Click += (_, _) => { window.DialogResult = true; window.Tag = ProjectIdentityChoice.TreatAsMoved; };
        Button copy = DialogActionButtons.Create("作为独立副本打开");
        copy.Click += (_, _) => { window.DialogResult = true; window.Tag = ProjectIdentityChoice.TreatAsCopy; };
        Button cancel = DialogActionButtons.Create("取消", isCancel: true);
        if (!conflict.CopyOnly) buttons.Children.Add(moved);
        buttons.Children.Add(copy);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        window.Content = root;
        return window.ShowDialog() == true && window.Tag is ProjectIdentityChoice choice ? choice : null;
    }
}
