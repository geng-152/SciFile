using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SciFile.App.Presentation;
using SciFile.App.ViewModels;

namespace SciFile.App;

public partial class MainWindow
{
    private sealed record RecordPress(RecordsView View, Selector Source, Point Start, FileItemViewModel Item,
        FileItemViewModel[] Selection, ModifierKeys Modifiers, DependencyObject Hit);

    private RecordPress? _recordPress;
    private (RecordsView View, Point Start)? _blankPress;
    private int _pointerVersion;

    private static bool BeyondDragThreshold(Point start, Point end) =>
        Math.Abs(end.X - start.X) > SystemParameters.MinimumHorizontalDragDistance ||
        Math.Abs(end.Y - start.Y) > SystemParameters.MinimumVerticalDragDistance;

    private void OnWorkspacePointerDown(object sender, MouseButtonEventArgs e)
    {
        EndRecordPress();
        _blankPress = null;
        _pointerVersion++;
        if (e.ClickCount > 1 || _recordDrag is not null || e.OriginalSource is not DependencyObject hit) return;

        // 侧栏等空白也能退出输入，但只有工作区空白会在松手时清选。
        if (SearchSurface.IsKeyboardFocusWithin && hit is UIElement element &&
            element != SearchSurface && !element.IsDescendantOf(SearchSurface) && !IsInteractiveChildHit(hit))
            WindowSurface.Focus();

        if (BlankAreaView(hit) is not { } view) return;
        _blankPress = (view, e.GetPosition(WindowSurface));
        e.Handled = true;
    }

    private async void OnWorkspacePointerUp(object sender, MouseButtonEventArgs e)
    {
        if (_blankPress is not { } press) return;
        _blankPress = null;
        if (e.OriginalSource is not DependencyObject hit || !ReferenceEquals(BlankAreaView(hit), press.View) ||
            BeyondDragThreshold(press.Start, e.GetPosition(WindowSurface))) return;
        e.Handled = true;
        if (!await PrepareRecordClickAsync(press.View)) return;
        press.View.SelectionAnchor = null;
        ApplyPointerSelection(press.View.Selector, []);
        WindowSurface.Focus();
    }

    // 仅工作区背景可以清选，按钮、表头、编辑器、筛选条件及左右侧栏保留各自的点击语义。
    private RecordsView? BlankAreaView(DependencyObject hit)
    {
        if (FileWorkspace.Visibility != Visibility.Visible || _recordsViews.Count == 0 || IsInteractiveChildHit(hit) ||
            FindAncestor<Thumb>(hit) is not null || FindAncestor<DataGridColumnHeadersPresenter>(hit) is not null ||
            FindAncestor<DataGridColumnHeader>(hit) is not null || FindAncestor<DataGridRow>(hit) is not null ||
            FindAncestor<ListBoxItem>(hit) is not null || hit is TextBlock) return null;

        if (ReferenceEquals(hit, WorkspaceBackdrop)) return ActiveRecords;
        if (hit is not UIElement element) return null;
        bool In(UIElement area) => ReferenceEquals(element, area) || element.IsDescendantOf(area);
        if (In(WindowTopBand)) return In(GlobalMenu) || In(SearchSurface) ? null : ActiveRecords;
        if (In(WorkspaceStatus)) return ActiveRecords;
        if (!In(FileWorkspace) || In(FilterPanel) || In(AppliedFilters) || In(WorkspaceSelection)) return null;
        return _recordsViews.FirstOrDefault(view => In(view.Host)) ?? ActiveRecords;
    }

    private static bool TryPressRecord(Selector source, MouseButtonEventArgs e, out FileItemViewModel? item)
    {
        item = null;
        return e.ChangedButton == MouseButton.Left && e.ClickCount <= 1 &&
            e.OriginalSource is DependencyObject hit && !IsInteractiveChildHit(hit) &&
            TryGetListRowTarget(source, hit, out item, out _);
    }

    private void OnListPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Selector source || RecordsAt(source) is not { } view ||
            !TryPressRecord(source, e, out var item) || item is null) return;

        // 在 WPF 根据 Ctrl / Shift 改选之前留住原始选区。只有单击在抬起时才会提交选择。
        e.Handled = true;
        var selection = GetSelectedRows(source)!.OfType<FileItemViewModel>().Where(row => row.IsDetailsRecord).ToArray();
        _recordPress = new(view, source, e.GetPosition(source), item, selection, Keyboard.Modifiers,
            (DependencyObject)e.OriginalSource);
        if (source.IsVisible && e.LeftButton == MouseButtonState.Pressed && Mouse.Capture(source, CaptureMode.SubTree))
            source.LostMouseCapture += OnRecordCaptureLost;
    }

    private void OnRecordCaptureLost(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(sender, e.OriginalSource)) EndRecordPress();
    }

    private void EndRecordPress()
    {
        if (_recordPress is not { } press) return;
        _recordPress = null;
        press.Source.LostMouseCapture -= OnRecordCaptureLost;
        if (ReferenceEquals(Mouse.Captured, press.Source)) press.Source.ReleaseMouseCapture();
    }

    private async void OnListPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_recordPress is not { } press || !ReferenceEquals(press.Source, sender)) return;
        e.Handled = true;
        EndRecordPress();
        if (BeyondDragThreshold(press.Start, e.GetPosition(press.Source)) ||
            e.OriginalSource is not DependencyObject hit || IsInteractiveChildHit(hit) ||
            !TryGetListRowTarget(press.Source, hit, out var released, out var container) ||
            !ReferenceEquals(released, press.Item) || !await PrepareRecordClickAsync(press.View) ||
            !ReferenceEquals(press.Source, press.View.Selector) || !press.Source.Items.Contains(press.Item)) return;

        var anchor = press.View.SelectionAnchor ?? press.Source.SelectedItem as FileItemViewModel;
        var rows = press.View.Pane.IsGridView ? press.View.Pane.Items : press.View.Pane.TableRows;
        var next = RecordInteraction.ClickRows(rows, press.Item, press.Selection, anchor, press.Modifiers);
        if (!press.Modifiers.HasFlag(ModifierKeys.Shift) || anchor is null || !rows.Contains(anchor))
            press.View.SelectionAnchor = press.Item;
        ApplyPointerSelection(press.Source, next);
        FocusListTarget(press.Source, container, press.Hit);
    }

    private async Task<bool> PrepareRecordClickAsync(RecordsView view)
    {
        try
        {
            int version = _pointerVersion;
            if (ReferenceEquals(view, ActiveRecords)) await SavePendingProjectEditsAsync();
            else if (!await ActivateRecordsAsync(view)) return false;
            return version == _pointerVersion && ReferenceEquals(DataContext, _viewModel) && ReferenceEquals(view, ActiveRecords);
        }
        catch (Exception ex)
        {
            _viewModel.StatusText = FailureText.Describe(ex);
            return false;
        }
    }

    private void ApplyPointerSelection(Selector source, FileItemViewModel[] next)
    {
        _syncingSelection = true;
        try
        {
            var selection = GetSelectedRows(source)!;
            selection.Clear();
            foreach (var row in next) selection.Add(row);
            if (source is DataGrid grid && next.Length == 0) grid.CurrentCell = default;
        }
        finally { _syncingSelection = false; }
        ReadActiveSelection(source);
    }

    private void OnListPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_recordPress is not { } press || !ReferenceEquals(press.Source, sender)) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            EndRecordPress();
            return;
        }
        e.Handled = true;
        if (!BeyondDragThreshold(press.Start, e.GetPosition(press.Source))) return;
        EndRecordPress();
        if (!ReferenceEquals(press.View.Selector, press.Source) || !press.Source.Items.Contains(press.Item)) return;
        var rows = RecordInteraction.DragRows(press.Item, press.Selection);
        if (rows.Length > 0) BeginRecordDrag(press.Source, rows);
    }
}
