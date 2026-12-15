using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using SciFile.App.Controls;
using SciFile.App.Presentation;
using SciFile.App.Services;
using SciFile.App.ViewModels;
using SciFile.Core.Domain;
using SciFile.Core.Services;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace SciFile.App;

public partial class MainWindow
{
    private static void CollapseEmptyMenuGroups(ItemsControl menu)
    {
        Separator? pending = null;
        bool hasItem = false;
        foreach (object child in menu.Items)
        {
            if (child is Separator separator) { separator.Visibility = Visibility.Collapsed; pending = separator; }
            else if (child is MenuItem { Visibility: Visibility.Visible })
            {
                if (hasItem && pending is not null) pending.Visibility = Visibility.Visible;
                pending = null; hasItem = true;
            }
        }
    }

    private async void OnFilePreviewRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ItemsControl view || e.OriginalSource is not DependencyObject hit) return;
        object? row = ItemsControl.ContainerFromElement(view, hit) switch
        {
            ListBoxItem item => item.Content,
            DataGridRow item => item.Item,
            _ => null
        };
        var selected = GetSelectedRows(view);
        if (row is FileItemViewModel record)
        {
            if (selected?.Contains(record) != true) { selected?.Clear(); selected?.Add(record); }
        }
        else
        {
            selected?.Clear(); _viewModel.SelectedItems.Clear(); _viewModel.SelectedItem = null;
        }
        ReadActiveSelection(ActiveFileView);

        // 右键菜单在抬起时打开：先补查该记录的封面状态，避免「删除手工封面」对无封面记录出现。
        if (row is FileItemViewModel target)
        {
            await _viewModel.RefreshManualCoverStateAsync(target);
        }
    }

    private void OnCopySelectedPathsClick(object sender, RoutedEventArgs e)
    {
        string[] paths = _viewModel.GetTargetSelection().Where(i => i.IsPhysicalFile).Select(i => i.DisplayPath).ToArray();
        if (paths.Length == 0) return;
        _viewModel.StatusText = ClipboardText.Desktop.Copy(string.Join(Environment.NewLine, paths),
            $"已复制 {paths.Length} 个文件的完整路径");
    }

    private void OnWorkspaceHeaderSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (SortButton is not null) ArrangeWorkspaceToolbar(e.NewSize.Width);
    }

    private void ArrangeWorkspaceToolbar(double width)
    {
        bool compact = _workspaceMode == WorkspaceMode.Compact;
        bool inline = !compact && width >= 700;
        Grid.SetColumnSpan(WorkspaceHeading, inline ? 1 : 2);
        WorkspaceHeading.Margin = inline ? new Thickness(0, 0, 16, 0) : new Thickness(0);
        Grid.SetRow(WorkspaceToolbar, inline ? 0 : 1);
        Grid.SetColumn(WorkspaceToolbar, inline ? 1 : 0);
        Grid.SetColumnSpan(WorkspaceToolbar, inline ? 1 : 2);
        WorkspaceToolbar.Margin = new Thickness(0, inline || compact ? 0 : 4, 0, 0);
        RefreshWorkspaceButton.Visibility = VisibleIf(!compact);
    }

    private void OnSortMenuClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = SortButton, Placement = PlacementMode.Bottom };
        menu.Items.Add(new MenuItem { Header = "排序依据", IsEnabled = false });
        foreach (var choice in _viewModel.SortChoices)
        {
            AddChoice(choice.Label, _viewModel.SortOrder == choice.Value, choice.Value, null, _viewModel.SortDescending);
        }
        if (_viewModel.SortOrder == BrowseSort.Field)
        {
            string field = _viewModel.GlobalFields.FirstOrDefault(f => f.Id == _viewModel.SortFieldId)?.Name ?? "自定义属性";
            menu.Items.Add(new MenuItem { Header = field, IsCheckable = true, IsChecked = true, IsEnabled = false });
        }
        menu.Items.Add(new Separator());
        AddChoice("升序", !_viewModel.SortDescending, _viewModel.SortOrder, _viewModel.SortFieldId, false);
        AddChoice("降序", _viewModel.SortDescending, _viewModel.SortOrder, _viewModel.SortFieldId, true);
        SortButton.ContextMenu = menu;
        menu.IsOpen = true;

        void AddChoice(string label, bool isCurrent, BrowseSort sort, long? fieldId, bool descending)
        {
            var item = new MenuItem { Header = label, IsCheckable = true, IsChecked = isCurrent };
            item.Click += async (_, _) =>
            {
                if (!isCurrent) await _viewModel.SortTableAsync(sort, fieldId, descending);
            };
            menu.Items.Add(item);
        }
    }
    private bool _layoutLoaded;

    /// <summary>
    /// 在 <see cref="Window.Show"/> 之前套用保存的窗口布局：位置、尺寸、最大化、三栏宽度与表格列宽。
    /// 这样窗口只出现一次，不再经历"先默认尺寸、后改成保存布局"的跳动。
    /// </summary>
    private void ApplyStartupLayout(DesktopLayout? saved)
    {
        // 没有保存布局时也按工作区夹一次尺寸：XAML 默认 1480×880 在高缩放屏上会超出工作区，
        // 贴边显示时底部会被任务栏盖住；留一点边距，首次启动看起来仍是普通窗口而不是"像最大化"。
        const double defaultMargin = 48;
        var placement = WindowPlacementResolver.Resolve(
            saved is null
                ? new SavedWindowPlacement(null, null, Width - defaultMargin, Height - defaultMargin, false)
                : new SavedWindowPlacement(saved.Left, saved.Top, saved.Width, saved.Height, saved.Maximized),
            Width, Height, MinWidth, MinHeight,
            ToRectArea(SystemParameters.WorkArea),
            new WindowRectArea(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight));

        Width = placement.Width;
        Height = placement.Height;
        if (saved is null)
        {
            _layoutLoaded = _viewModel.SettingsService is not null;
            return;
        }

        if (placement.Left is { } left && placement.Top is { } top)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Left = left;
            Top = top;
        }

        _leftPreference = Math.Clamp(saved.LeftWidth, WorkspaceLayout.MinimumLeft, WorkspaceLayout.MaximumLeft);
        _rightPreference = Math.Clamp(saved.RightWidth, WorkspaceLayout.MinimumRight, WorkspaceLayout.MaximumRight);
        _viewModel.IsLeftPaneVisible = saved.LeftVisible;
        _viewModel.IsRightPaneVisible = saved.RightVisible;
        foreach (var view in _recordsViews)
            foreach (var (key, width) in saved.Columns)
                if (DetailsColumnLayout.RestoreWidth(key, width, saved.Columns.ContainsKey("")) is double preferred)
                    view.ColumnWidths[key] = preferred;
        ApplyPaneVisibility();
        // 最大化也必须在显示前完成，避免显示后再最大化触发一次整窗重排。
        if (placement.Maximized) WindowState = WindowState.Maximized;
        _layoutLoaded = true;
    }

    private static Presentation.WindowRectArea ToRectArea(Rect rect)
        => new(rect.Left, rect.Top, rect.Width, rect.Height);

    private async Task SaveDesktopLayoutAsync()
    {
        if (_viewModel.IsReadOnly || _viewModel.SettingsService is not { } settings || !_layoutLoaded) return;
        var bounds = WindowState == WindowState.Normal ? new Rect(Left, Top, ActualWidth, ActualHeight) : RestoreBounds;
        double width = double.IsFinite(bounds.Width) && bounds.Width > 0 ? bounds.Width : Width;
        double height = double.IsFinite(bounds.Height) && bounds.Height > 0 ? bounds.Height : Height;
        if (!double.IsFinite(width) || width <= 0) width = 1480;
        if (!double.IsFinite(height) || height <= 0) height = 880;
        // 最大化时 RestoreBounds 仍是"还原后的常规位置"，正好用于下次启动。
        double? left = double.IsFinite(bounds.Left) ? bounds.Left : null;
        double? top = double.IsFinite(bounds.Top) ? bounds.Top : null;
        double leftWidth = double.IsFinite(_leftPreference) ? _leftPreference : 216;
        double rightWidth = double.IsFinite(_rightPreference) ? _rightPreference : 320;
        var columns = new Dictionary<string, double>(ActiveRecords.ColumnWidths);
        await settings.SetJsonAsync(SettingsService.WindowLayoutKey, new DesktopLayout(width, height,
            WindowState == WindowState.Maximized, leftWidth, rightWidth,
            _viewModel.IsLeftPaneVisible, _viewModel.IsRightPaneVisible,
            _viewModel.RecordSplit == RecordSplitMode.Single ? _viewModel.IsGridView : _viewModel.RecordPanes.First().IsGridView, columns,
            left, top));
    }

    private void OnExitClick(object sender, RoutedEventArgs e) => Close();
    private void OnChoiceMenuClick(object sender, RoutedEventArgs e)
    {
        // A checked view/theme is a choice, so clicking the current choice must not leave it unchecked.
        if (sender is MenuItem item)
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind,
                new Action(() => item.GetBindingExpression(MenuItem.IsCheckedProperty)?.UpdateTarget()));
    }
    private void OnSelectAllClick(object sender, RoutedEventArgs e) => SelectAllRows();
    private void SelectAllRows()
    {
        if (_viewModel.IsGlobalGraphOpen) return;
        if (_viewModel.IsGridView)
        {
            FileGridListBox.SelectAll();
            return;
        }
        _syncingSelection = true;
        try
        {
            FileTableGrid.SelectedItems.Clear();
            foreach (var item in FileTableGrid.Items.OfType<FileItemViewModel>().Where(row => row.IsDetailsRecord))
                FileTableGrid.SelectedItems.Add(item);
        }
        finally { _syncingSelection = false; }
        ReadActiveSelection(FileTableGrid);
    }
    private void OnShowShortcutsClick(object sender, RoutedEventArgs e) => new Dialogs.ShortcutsWindow { Owner = this }.ShowDialog();
    private void OnAboutClick(object sender, RoutedEventArgs e) => new Dialogs.AboutWindow { Owner = this }.ShowDialog();
    internal HelpActions GuideActions { get; set; } = HelpActions.Desktop;
    private void OnGuideClick(object sender, RoutedEventArgs e) => Dialogs.AppDialog.OpenGuide(this, GuideActions);
    private void OnCheckUpdatesClick(object sender, RoutedEventArgs e) => new Dialogs.UpdateWindow { Owner = this }.ShowDialog();
    private void OnFeedbackClick(object sender, RoutedEventArgs e) => new Dialogs.SupportWindow { Owner = this }.ShowDialog();

    // ---------------------------------------------------------------------
    // 统一导航树：点击路由与拖放归类。点击走 Button.Click（不再截断隧道事件），
    // 避免“按下后 ItemsSource 重建导致抬起丢失”的切换失败。
    // ---------------------------------------------------------------------
    private async void OnNavNodeClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: NavNode node })
        {
            return;
        }

        try
        {
            await _viewModel.NavigateNavNodeAsync(node);
            if (_workspacePage == WorkspacePage.Navigation) ReturnToFiles();
        }
        catch (Exception ex) { _viewModel.StatusText = $"导航失败：{FailureText.Describe(ex)}"; }
    }

    private void OnTagTreeExpansionClick(object sender, RoutedEventArgs e) =>
        _viewModel.SetTagTreeExpansion(sender is MenuItem { Tag: "Expand" });

    /// <summary>
    /// 滚轮回归修复：TreeView 内部滚动面已禁用但仍会吞掉冒泡滚轮，外层容器收不到事件；
    /// 在隧道阶段（早于内部 ScrollViewer）直接换算外层偏移。无可滚空间时不接管，交给窗口默认行为。
    /// </summary>
    private void OnNavTreePreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (NavigationScroller.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled)
        {
            return;
        }

        if (NavigationWheelScroller.NextVerticalOffset(NavigationScroller.VerticalOffset, e.Delta, NavigationScroller.ScrollableHeight) is double next)
        {
            NavigationScroller.ScrollToVerticalOffset(next);
            e.Handled = true;
        }
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}

public sealed record DesktopLayout(double Width, double Height, bool Maximized, double LeftWidth, double RightWidth,
    bool LeftVisible, bool RightVisible, bool Grid, Dictionary<string, double> Columns,
    double? Left = null, double? Top = null);
