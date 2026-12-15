using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SciFile.App.Presentation;
using SciFile.App.ViewModels;

namespace SciFile.App;

public partial class MainWindow
{

    private void OnLocateCurrentRecord(object sender, RoutedEventArgs e)
    {
        if (_viewModel.HasNoSelection || _viewModel.SelectedItem is not { } record) return;
        if (GraphOpen) CloseGraph();
        if (_workspacePage != WorkspacePage.Files) ReturnToFiles();
        if (_workspaceMode == WorkspaceMode.Compact) _viewModel.IsFilterPanelOpen = false;

        // 等主区恢复布局后只滚动当前分栏，保留选中集合和浏览历史。
        Dispatcher.InvokeAsync(() =>
        {
            if (DataContext != _viewModel || _viewModel.SelectedItem != record || _viewModel.HasNoSelection) return;
            var view = ActiveFileView;
            if (!view.IsVisible || !view.Items.Contains(record)) return;
            if (view is DataGrid table) table.ScrollIntoView(record, NameColumn);
            else ScrollIntoView(view, record);
        }, DispatcherPriority.Loaded);
    }

    private void OnGridPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Shift) == 0 && sender is ListBox records)
            QueueRecordBoundaryLoad(records, e.Delta > 0 ? -1 : 1);
    }

    private void OnRecordsScrollBarScroll(object sender, ScrollEventArgs e)
    {
        if (sender is Selector records && e.OriginalSource is ScrollBar { Orientation: Orientation.Vertical } bar &&
            ReferenceEquals(FindAncestor<ScrollViewer>(bar), FindVisualChild<ScrollViewer>(records)))
            QueueRecordBoundaryLoad(records, 0);
    }

    // Only explicit wheel/scrollbar input queues a request. Layout, anchor restoration and
    // ScrollIntoView during a link jump must never pull in more pages by themselves.
    private readonly Dictionary<RecordsView, (DispatcherTimer Timer, Selector View, object Items, int Direction)> _boundaries = [];

    private void QueueRecordBoundaryLoad(Selector records, int direction)
    {
        if (RecordsAt(records) is not { } view || records != view.Selector ||
            view.Extending || view.Pane.IsListLoading || DataContext != _viewModel ||
            !view.Pane.HasMore && !view.Pane.HasPrevious) return;
        if (!_boundaries.TryGetValue(view, out var pending))
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(32) };
            timer.Tick += async (_, _) =>
            {
                timer.Stop();
                if (_boundaries.Remove(view, out var current) && current.View == view.Selector && current.Items == view.Pane.Items)
                    await CheckBoundaryAsync(view, current.Direction);
            };
            pending.Timer = timer;
        }
        _boundaries[view] = (pending.Timer, records, view.Pane.Items, direction);
        pending.Timer.Start();
    }

    // 实测首个已生成行容器的高度；还没生成容器时返回 0，由纯函数按 FallbackRowHeight 兜底。
    private static double MeasureRecordRowHeight(Selector records)
    {
        FrameworkElement? row = RealizedRecords(records).FirstOrDefault(candidate => candidate.ActualHeight > 0);
        return row?.ActualHeight ?? 0d;
    }

    // The anchor is a row or card, never one of its cells, labels or editor controls.
    // Stop at each realized container instead of traversing the full cell templates.
    private static IEnumerable<FrameworkElement> RealizedRecords(DependencyObject parent)
    {
        int count = VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ListBoxItem or DataGridRow)
                yield return (FrameworkElement)child;
            else
                foreach (var row in RealizedRecords(child)) yield return row;
        }
    }

    private static bool TryMapNavKey(Key key, out RecordNavKey navKey)
    {
        navKey = key switch
        {
            Key.Home => RecordNavKey.Home,
            Key.End => RecordNavKey.End,
            Key.PageUp => RecordNavKey.PageUp,
            Key.PageDown => RecordNavKey.PageDown,
            _ => default,
        };
        return key is Key.Home or Key.End or Key.PageUp or Key.PageDown;
    }

    // Home/End 把选中项移到首/末条并一起滚到端点，PageUp/PageDown 翻一屏后把选中项带到新位置；
    // 多选时只滚动，不改动已有选择。目标下标、是否移动选择、是否需要补滚都在
    // RecordKeyboardNavigation.TryResolve 里判定；
    // 这里只负责守卫、把计划落到控件上，并交给同一个延迟补页。
    private void OnRecordsPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source &&
            (FindAncestor<TextBoxBase>(source) is not null || FindAncestor<DataGridCell>(source) is { IsEditing: true })) return;
        if (Keyboard.Modifiers is not (ModifierKeys.None or ModifierKeys.Control)) return;
        if (sender is not Selector records || !ReferenceEquals(records, ActiveFileView)) return;
        if (records is DataGrid && TryUseDetailsTreeKey(e)) return;
        if (FindVisualChild<ScrollViewer>(records) is not { } scroll) return;
        if (!TryMapNavKey(e.Key, out RecordNavKey navKey)) return;

        // 只有翻屏需要行高；Home/End 不去遍历视觉树。
        double rowHeight = navKey is RecordNavKey.PageUp or RecordNavKey.PageDown ? MeasureRecordRowHeight(records) : 0;
        if (!RecordKeyboardNavigation.TryResolve(
                navKey, records.Items.Count, records.SelectedIndex, GetSelectedRows(records)?.Count ?? 0,
                scroll.ViewportHeight, rowHeight, out RecordNavPlan plan))
            return;

        // 先按按键滚动，再移动选中项：两者方向一致，不会出现"只滚视图、选中项没动"。
        switch (plan.Scroll)
        {
            case RecordNavScrollAction.ToTop: scroll.ScrollToTop(); break;
            case RecordNavScrollAction.ToBottom: scroll.ScrollToBottom(); break;
            case RecordNavScrollAction.PageUp: scroll.PageUp(); break;
            default: scroll.PageDown(); break;
        }

        // 单选（或尚未选中）时选中项跟着按键走；多选时只滚动，保留已有选择。
        if (plan.MoveSelection)
        {
            records.SelectedIndex = plan.TargetIndex;
            // 选中项已到端点、翻屏不再移动它时不要把视图拽回端点位置。
            if (plan.NudgeIntoView)
            {
                // 刚滚完读容器位置会拿到旧布局，先强制更新再决定是否补一次最小滚动。
                scroll.UpdateLayout();
                if (!IsRecordIndexVisible(records, scroll, plan.TargetIndex) &&
                    records.Items[plan.TargetIndex] is FileItemViewModel target)
                    ScrollIntoView(records, target);
            }
        }

        e.Handled = true;
        QueueRecordBoundaryLoad(records, plan.BoundaryDirection);
    }

    // 第 index 条是否完整落在可视区内；翻屏后只在选中项被截断时补一次最小滚动。
    private static bool IsRecordIndexVisible(Selector records, ScrollViewer scroll, int index) =>
        records.ItemContainerGenerator.ContainerFromIndex(index) is FrameworkElement container &&
        RecordKeyboardNavigation.IsRowFullyVisible(
            container.TranslatePoint(new Point(), scroll).Y, container.ActualHeight, scroll.ViewportHeight);

    private async Task CheckBoundaryAsync(RecordsView view, int direction)
    {
        var records = view.Selector;
        if (view.Extending || view.Pane.IsListLoading || DataContext != _viewModel ||
            FindVisualChild<ScrollViewer>(records) is not { } scroll) return;
        double lookahead = scroll.ViewportHeight * 0.75;
        bool previous = direction <= 0 && scroll.VerticalOffset <= lookahead && view.Pane.HasPrevious;
        bool next = direction >= 0 && scroll.ScrollableHeight - scroll.VerticalOffset <= lookahead && view.Pane.HasMore;
        if (previous || next) await ExtendRecordListAsync(records, previous);
    }

    private void StopRecordBoundaryCheck()
    {
        foreach (var pending in _boundaries.Values) pending.Timer.Stop();
        _boundaries.Clear();
    }

    private static (FrameworkElement? Row, double Y) VisibleAnchor(Selector records, ScrollViewer scroll, bool filesOnly = false)
    {
        FrameworkElement? top = null;
        double y = scroll.ViewportHeight;
        foreach (var c in RealizedRecords(records))
        {
            if (c.ActualHeight <= 0 ||
                c.DataContext is not FileItemViewModel item || filesOnly && !item.IsPersistedRecord) continue;
            double current = c.TranslatePoint(default, scroll).Y;
            if (current >= y || current + c.ActualHeight <= 0) continue;
            top = c;
            y = current;
        }
        return (top, y);
    }

    private readonly Dictionary<RecordsView, (long Id, double Y, int Version)> _refreshAnchors = [];
    private void OnRefreshingPanes(bool starting)
    {
        if (starting)
        {
            _refreshAnchors.Clear();
            CaptureRecordsScroll();
            foreach (var view in _recordsViews.Where(v => v.Host.IsVisible))
            {
                if (FindVisualChild<ScrollViewer>(view.Selector) is not { } scroll) continue;
                var anchor = VisibleAnchor(view.Selector, scroll, filesOnly: true);
                if (anchor.Row?.DataContext is not FileItemViewModel item) continue;
                view.Pane.RefreshAnchor = item.ObjectId;
                _refreshAnchors[view] = (item.ObjectId, anchor.Y, view.Pane.Version + 1);
            }
            return;
        }
        RestoreRecordsScroll();
        foreach (var (view, anchor) in _refreshAnchors)
            RestoreRefreshAnchor(view, anchor.Id, anchor.Y, anchor.Version);
        _refreshAnchors.Clear();
    }

    private async void RestoreRefreshAnchor(RecordsView view, long id, double y, int version)
    {
        bool Current() => ReferenceEquals(DataContext, _viewModel) && view.Host.IsVisible &&
            view.Pane.Version == version && !Dispatcher.HasShutdownStarted;
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (!Current() || FindVisualChild<ScrollViewer>(view.Selector) is not { } scroll ||
            view.Pane.Items.FirstOrDefault(i => i.ObjectId == id) is not { } item) return;
        ScrollIntoView(view.Selector, item);
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (Current() && view.Selector.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement row)
            scroll.ScrollToVerticalOffset(scroll.VerticalOffset + row.TranslatePoint(default, scroll).Y - y);
    }

    private async Task ExtendRecordListAsync(Selector records, bool previous)
    {
        if (RecordsAt(records) is not { Extending: false } view ||
            FindVisualChild<ScrollViewer>(records) is not { } scroll) return;
        view.Extending = true;
        var pane = view.Pane;
        var collection = pane.Items;
        FileItemViewModel? anchorItem = null;
        double anchorY = 0;
        bool IsCurrentView() => ReferenceEquals(collection, pane.Items) && ReferenceEquals(records, view.Selector)
            && ReferenceEquals(DataContext, _viewModel) && !Dispatcher.HasShutdownStarted;
        void CaptureAnchor()
        {
            if (!IsCurrentView()) return;
            var anchor = VisibleAnchor(records, scroll);
            anchorItem = anchor.Row?.DataContext as FileItemViewModel;
            anchorY = anchor.Y;
        }
        try
        {
            if (!previous)
            {
                await _viewModel.LoadAdjacentPageAsync(previous: false, pane: pane);
                if (records is DataGrid && IsCurrentView()) UpdateDetailsNameWidth(view);
                return;
            }
            await _viewModel.LoadAdjacentPageAsync(previous: true, CaptureAnchor, pane);
            if (records is DataGrid && IsCurrentView()) UpdateDetailsNameWidth(view);
            if (anchorItem is null || !IsCurrentView()) return;

            ScrollIntoView(records, anchorItem);
            await Dispatcher.InvokeAsync(() =>
            {
                if (IsCurrentView() && records.ItemContainerGenerator.ContainerFromItem(anchorItem) is FrameworkElement restored)
                    scroll.ScrollToVerticalOffset(scroll.VerticalOffset + restored.TranslatePoint(new Point(), scroll).Y - anchorY);
            }, DispatcherPriority.Loaded);
        }
        catch (OperationCanceledException) when (Dispatcher.HasShutdownStarted || !ReferenceEquals(DataContext, _viewModel)) { }
        finally
        {
            view.Extending = false;
            if (_pendingTreeKey is { } pending && pending.View == view)
            {
                _pendingTreeKey = null;
                _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
                {
                    if (IsCurrentDetailsView(view) && pane.Details == pending.Session && !pane.IsListLoading)
                        _ = MoveDetailsSelectionAsync(view, pending.Session, pending.Key);
                }));
            }
        }
    }
}
