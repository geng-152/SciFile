using System.Windows;
using System.Windows.Controls;

namespace SciFile.App.Dialogs;

internal enum EditChoice { Later, Saved, Draft, Merge }

internal sealed class EditConflictDialog : Window
{
    private readonly TextBox _merge;
    internal EditChoice Choice { get; private set; }
    internal string Merged => _merge.Text;

    internal EditConflictDialog(string title, string saved, string draft, bool allowMerge)
    {
        Title = "核对修改";
        Width = 660;
        Height = allowMerge ? 460 : 300;
        MinWidth = 460;
        MinHeight = 280;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        if (Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsVisible) is { } owner)
            Owner = owner;

        var panel = new DockPanel { Margin = new Thickness(18) };
        Content = panel;
        var heading = new TextBlock
        {
            Text = $"{title} 已有其他修改。请核对后选择要保留的内容。",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12)
        };
        DockPanel.SetDock(heading, Dock.Top);
        panel.Children.Add(heading);
        var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);
        void ButtonFor(string text, EditChoice choice)
        {
            var button = new Button { Content = text, Margin = new Thickness(6, 12, 0, 0),
                Padding = new Thickness(10, 6, 10, 6), IsCancel = choice == EditChoice.Later };
            button.Click += (_, _) => { Choice = choice; DialogResult = choice != EditChoice.Later; };
            actions.Children.Add(button);
        }
        ButtonFor("使用已保存的", EditChoice.Saved);
        ButtonFor("使用我的草稿", EditChoice.Draft);
        if (allowMerge) ButtonFor("保存合并结果", EditChoice.Merge);
        ButtonFor("暂不处理", EditChoice.Later);

        var grid = new Grid();
        panel.Children.Add(grid);
        grid.ColumnDefinitions.Add(new());
        grid.ColumnDefinitions.Add(new());
        grid.RowDefinitions.Add(new());
        if (allowMerge) grid.RowDefinitions.Add(new());
        TextBox AddBox(string label, string text, int col, bool merge = false)
        {
            var block = new DockPanel { Margin = new Thickness(4) };
            Grid.SetColumn(block, col);
            if (merge) { Grid.SetRow(block, 1); Grid.SetColumnSpan(block, 2); }
            grid.Children.Add(block);
            var caption = new TextBlock { Text = label, Margin = new Thickness(0, 3, 0, 6) };
            DockPanel.SetDock(caption, Dock.Top);
            block.Children.Add(caption);
            var box = new TextBox { Text = text, IsReadOnly = !merge, TextWrapping = TextWrapping.Wrap,
                AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            block.Children.Add(box);
            return box;
        }
        AddBox("已保存的内容", saved, 0);
        AddBox("我的草稿", draft, 1);
        _merge = allowMerge ? AddBox("合并结果（可编辑）", draft, 0, true) : new TextBox();
    }
}
