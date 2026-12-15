using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using SciFile.App.Controls;
using SciFile.Core.Domain;

namespace SciFile.App.Dialogs;

internal sealed class RelationGraphCanvasWindow : Window
{
    private readonly RelationGraphProjection _projection;
    private readonly TextBlock _status = new() { Margin = new Thickness(8, 4, 8, 6) };
    public TextBox SearchBox { get; } = new() { Width = 160, Margin = new Thickness(4) };
    public ListBox Matches { get; } = new() { Width = 190, Visibility = Visibility.Collapsed, Margin = new Thickness(8, 0, 4, 0) };

    public RelationGraphCanvasWindow(RelationGraphProjection projection, RelationGraphCanvas canvas)
    {
        _projection = projection;
        Canvas = canvas;
        Title = "关系图画布";
        Width = 820;
        Height = 540;
        MinWidth = 480;
        MinHeight = 280;
        ShowActivated = false;
        ShowInTaskbar = false;

        var root = new DockPanel();
        Content = root;
        var header = new WrapPanel { Margin = new Thickness(4, 2, 4, 4) };
        DockPanel.SetDock(header, Dock.Top);
        root.Children.Add(header);
        AddButton("适合画布", Canvas.Fit);
        AddButton("重排布局", async () => await Canvas.ResetLayoutAsync());
        header.Children.Add(new TextBlock { Text = "查找记录", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        header.Children.Add(SearchBox);
        AutomationProperties.SetName(SearchBox, "查找记录");
        AutomationProperties.SetName(Matches, "图谱查找结果");
        AutomationProperties.SetName(Canvas, "关系图画布");

        DockPanel.SetDock(_status, Dock.Bottom);
        _status.Text = "实线表示普通关联，箭头表示来源与产出";
        root.Children.Add(_status);
        DockPanel.SetDock(Matches, Dock.Right);
        root.Children.Add(Matches);
        root.Children.Add(Canvas);
        Ready = Canvas.SetProjectionAsync(projection);

        SearchBox.TextChanged += OnSearchChanged;
        SearchBox.KeyDown += OnSearchKeyDown;
        Matches.SelectionChanged += OnMatchSelected;
        Canvas.NodeInvoked += OnNodeInvoked;

        void AddButton(string name, Action action)
        {
            var button = new Button { Content = name, Margin = new Thickness(4) };
            button.Click += (_, _) => action();
            header.Children.Add(button);
        }
    }

    public Task Ready { get; }
    public RelationGraphCanvas Canvas { get; }

    protected override void OnClosed(EventArgs e)
    {
        SearchBox.TextChanged -= OnSearchChanged;
        SearchBox.KeyDown -= OnSearchKeyDown;
        Matches.SelectionChanged -= OnMatchSelected;
        Canvas.NodeInvoked -= OnNodeInvoked;
        Content = null;
        DataContext = null;
        base.OnClosed(e);
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        string text = SearchBox.Text.Trim();
        Matches.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        var results = text.Length == 0 ? [] : _projection.FindNodes(text).Select(result => new NodeMatch(result.Node)).ToArray();
        Matches.ItemsSource = results;
        _status.Text = text.Length == 0 ? "实线表示普通关联，箭头表示来源与产出"
            : results.Length == 0 ? "没找到匹配的记录" : $"找到 {results.Length} 条记录";
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Down && Matches.Items.Count > 0)
        {
            Matches.SelectedIndex = 0;
            e.Handled = true;
        }
    }

    private void OnMatchSelected(object sender, SelectionChangedEventArgs e)
    {
        if (Matches.SelectedItem is NodeMatch match)
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (IsLoaded && ReferenceEquals(Matches.SelectedItem, match))
                {
                    Canvas.RevealNode(match.Node.ObjectId);
                }
            }, DispatcherPriority.Loaded);
        }
    }

    private void OnNodeInvoked(RelationGraphNode node) => _status.Text = $"已选择 {new NodeMatch(node)}";

    private sealed record NodeMatch(RelationGraphNode Node)
    {
        public override string ToString()
        {
            string? qualifier = Node.FilePath ?? Node.EntityCode;
            return string.IsNullOrWhiteSpace(qualifier) ? Node.Name : $"{Node.Name} · {qualifier}";
        }
    }
}
