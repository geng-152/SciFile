using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SciFile.App.Controls;
using SciFile.App.Presentation;
using SciFile.App.Services;
using SciFile.App.ViewModels;
using SciFile.Core.Domain;

namespace SciFile.App;

public partial class MainWindow
{
    private const string RecordDragFormat = "SciFile.ProjectRecords";
    private enum WorkspaceDropKind { Tag, Favorite, Relation, Import }
    private sealed record WorkspaceDropTarget(WorkspaceDropKind Kind, FrameworkElement Anchor, long? TagId = null,
        FileItemViewModel? Record = null, NavNode? Node = null);
    private sealed record RecordDrag(string Token, string? ProjectId, RelationEndpoint[] Rows, string[] Names, bool FromTrash)
    {
        public bool HandledInside { get; set; }
    }

    private RecordDrag? _recordDrag;
    private WorkspaceDropTarget? _highlightedDrop;
    private string? _dropCaption;
    private DropCueAdorner? _dropCue;
    private DispatcherTimer? _dragHoverTimer;
    private ScrollViewer? _dragScroll;
    private int _dragScrollDirection;
    private FrameworkElement? _recordDragSurface;
    private Point _recordDragPoint;
    private DragDropKeyStates _recordDragKeys;
    private bool _dragTickPending;
    private int _dragHoverVersion;
    private long _dragHoverStart;
    private long _dragScrollAt;
    private bool _handlingWorkspaceDrop;

    private void BeginRecordDrag(ItemsControl source, FileItemViewModel[] rows)
    {
        if (_viewModel.IsChecking) return;
        var data = CreateFileDrop(rows, out int fileCount) ?? new DataObject();
        FileItemViewModel[] persisted = rows.Where(row => row.IsPersistedRecord).ToArray();
        var drag = new RecordDrag(Guid.NewGuid().ToString("N"), _viewModel.CurrentProject?.Id,
            persisted.Select(row => new RelationEndpoint(row.ObjectId, row.Guid)).ToArray(),
            persisted.Select(row => row.Name).ToArray(),
            RecordsAt(source)?.Pane.Navigation?.Trash == true);
        if (drag.Rows.Length == 0 && fileCount == 0) return;
        _recordDrag = drag;
        data.SetData(RecordDragFormat, drag.Token, false);
        string previous = _viewModel.StatusText;
        _viewModel.StatusText = $"正在拖动 {drag.Rows.Length} 项";
        try
        {
            var effect = DragDrop.DoDragDrop(source, data, DragDropEffects.Copy);
            if (!drag.HandledInside)
                _viewModel.StatusText = effect == DragDropEffects.None ? previous
                    : $"已向目标提供 {fileCount} 个文件，跳过 {rows.Length - fileCount} 项";
        }
        finally
        {
            _recordDrag = null;
            ClearDropCue();
        }
    }

    private bool CanWriteDrop => !_handlingWorkspaceDrop && _recordDrag?.FromTrash != true && !_viewModel.IsReadOnly &&
                                 !_viewModel.IsTrashView && !_viewModel.IsProjectBusy &&
                                 _viewModel.CurrentProject is not null;

    private WorkspaceDropTarget? FindWorkspaceDropTarget(FrameworkElement surface, DependencyObject? hit, bool external)
    {
        if (ReferenceEquals(surface, NavigationScroller))
        {
            if (FindAncestor<Button>(hit) is not { Name: "NavEntry", DataContext: NavNode node } row) return null;
            if (node is { Kind: NavKind.Tag, Tag: { } tag }) return new(WorkspaceDropKind.Tag, row, tag.Id, Node: node);
            if (node.Kind == NavKind.Favorites) return new(WorkspaceDropKind.Favorite, row);
            return null;
        }

        RecordsView? view = RecordsAt(surface);
        if (external) return view is not null &&
            (hit is null || !IsInteractiveChildHit(hit)) ? new(WorkspaceDropKind.Import, surface) : null;
        if (view is not null && view.Pane.Navigation?.Trash != true && hit is not null && !IsInteractiveChildHit(hit) &&
            TryGetListRowTarget(view.Selector, hit, out var record, out var container) &&
            container is FrameworkElement anchor && record is { IsPersistedRecord: true })
            return new(WorkspaceDropKind.Relation, anchor, Record: record);

        if (ReferenceEquals(surface, RelationsDropSurface) && _viewModel.SelectedItem is { IsPersistedRecord: true } current)
            return new(WorkspaceDropKind.Relation, surface, Record: current);
        return null;
    }

    private void OnWorkspaceDragOver(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement surface) return;
        var drag = _recordDrag;
        bool internalDrag = drag is not null && e.Data.GetDataPresent(RecordDragFormat, false);
        bool external = !internalDrag && ExternalDropFiles.CanReceive(e.Data);
        if (!internalDrag && !external) return;
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        var target = CanWriteDrop ? FindWorkspaceDropTarget(surface, e.OriginalSource as DependencyObject, external) : null;
        RelationDropKind? relation = GetDropRelation(e.KeyStates);
        if (target?.Record is { } record &&
            (relation is null || drag!.Rows.All(row => row.ObjectId == record.ObjectId))) target = null;
        if (target is not null && e.AllowedEffects.HasFlag(DragDropEffects.Copy)) e.Effects = DragDropEffects.Copy;
        _recordDragSurface = internalDrag && RecordsAt(surface) is not null ? surface : null;
        _recordDragPoint = e.GetPosition(surface);
        _recordDragKeys = e.KeyStates;
        ShowDropCue(e.Effects == DragDropEffects.Copy ? target : null, drag?.Rows.Length ?? 0, surface, e,
            external ? target?.Kind switch
            {
                WorkspaceDropKind.Tag => "复制到项目并添加标签",
                WorkspaceDropKind.Favorite => "复制到项目并加入收藏",
                _ => "复制到当前项目"
            } : target?.Record is { } dropRecord ? RelationDropText.FormatDragCue(relation!.Value, drag!.Names, dropRecord.Name) : null);
    }

    private async void OnWorkspaceDrop(object sender, DragEventArgs e)
    {
        if (sender is not FrameworkElement surface) return;
        if (_recordDrag is not { } drag || !e.Data.GetDataPresent(RecordDragFormat, false))
        {
            if (ExternalDropFiles.CanReceive(e.Data)) await OnExternalFilesDropAsync(surface, e);
            return;
        }
        e.Handled = true;
        e.Effects = DragDropEffects.None;
        ClearDropCue();
        if (!CanWriteDrop || !e.AllowedEffects.HasFlag(DragDropEffects.Copy) ||
            e.Data.GetData(RecordDragFormat, false) is not string token || token != drag.Token) return;
        var target = FindWorkspaceDropTarget(surface, surface.InputHitTest(e.GetPosition(surface)) as DependencyObject,
            external: false);
        var rows = drag.Rows.Where(row => row.ObjectId != target?.Record?.ObjectId).ToArray();
        RelationDropKind? relation = GetDropRelation(e.KeyStates);
        if (target is null || rows.Length == 0 || (target.Record is not null && relation is null)) return;

        e.Effects = DragDropEffects.Copy;
        drag.HandledInside = true;
        _handlingWorkspaceDrop = true;
        try
        {
            await Dispatcher.Yield(DispatcherPriority.Background);
            if (_viewModel.IsReadOnly || _viewModel.IsTrashView || _viewModel.IsProjectBusy || !IsVisible ||
                drag.ProjectId != _viewModel.CurrentProject?.Id) return;
            if (target.Record is { } peer)
            {
                await SavePendingProjectEditsAsync();
                await _viewModel.AddDroppedRelationsAsync(drag.ProjectId, rows,
                    new RelationEndpoint(peer.ObjectId, peer.Guid), relation!.Value);
            }
            else await ClassifyDropAsync(target, rows.Select(row => row.ObjectId).ToArray());
        }
        catch (Exception ex) { _viewModel.StatusText = $"无法完成拖放：{FailureText.Describe(ex)}"; }
        finally { _handlingWorkspaceDrop = false; }
    }

    private Task ClassifyDropAsync(WorkspaceDropTarget target, long[] ids) =>
        target.Kind switch
        {
            WorkspaceDropKind.Tag when target.TagId is long id => _viewModel.ClassifyWithTagAsync(ids, id),
            WorkspaceDropKind.Favorite => _viewModel.AddDroppedFavoritesAsync(ids),
            _ => Task.CompletedTask
        };

    internal static RelationDropKind? GetDropRelation(DragDropKeyStates state)
    {
        return (state & (DragDropKeyStates.ControlKey | DragDropKeyStates.ShiftKey)) switch
        {
            DragDropKeyStates.None => RelationDropKind.Ordinary,
            DragDropKeyStates.ControlKey => RelationDropKind.SourceToTarget,
            DragDropKeyStates.ShiftKey => RelationDropKind.TargetToSource,
            _ => null
        };
    }

    private void ShowDropCue(WorkspaceDropTarget? target, int count, FrameworkElement surface, DragEventArgs e,
        string? externalCaption = null)
    {
        SetDropCue(target, count, externalCaption, surface);
        _dragScroll = ReferenceEquals(surface, NavigationScroller) ? NavigationScroller :
            RecordsAt(surface) is { } view ? FindVisualChild<ScrollViewer>(view.Selector) : null;
        _dragScrollDirection = 0;
        if (_dragScroll is { } scroll)
        {
            Point p = e.GetPosition(scroll);
            if (p.X >= 0 && p.X < scroll.ActualWidth && p.Y >= 0 && p.Y < scroll.ActualHeight)
                _dragScrollDirection = p.Y < 25 ? -1 : p.Y > scroll.ActualHeight - 25 ? 1 : 0;
        }
        if (_dragHoverTimer is null)
        {
            _dragHoverTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(16) };
            _dragHoverTimer.Tick += OnDragHoverTick;
        }
        _dragHoverTimer.Start();
    }

    private void SetDropCue(WorkspaceDropTarget? target, int count, string? captionOverride, FrameworkElement surface)
    {
        if (target != _highlightedDrop || captionOverride != _dropCaption)
        {
            _dropCue?.Remove();
            _dropCue = null;
            if (target != _highlightedDrop) _dragHoverStart = Stopwatch.GetTimestamp();
            _highlightedDrop = target;
            _dropCaption = captionOverride;
            if (target is not null)
            {
                string caption = captionOverride ?? (target.Kind switch
                {
                    WorkspaceDropKind.Tag => $"添加标签 · {count} 项",
                    WorkspaceDropKind.Favorite => $"加入收藏 · {count} 项",
                    _ => string.Empty
                });
                _dropCue = DropCueAdorner.Show(target.Anchor, caption);
            }
        }
        _dropCue?.Move(surface, _recordDragPoint);
    }

    private async void OnDragHoverTick(object? sender, EventArgs e)
    {
        if (_highlightedDrop?.Node is { IsExpanded: false, Children.Count: > 0 } node &&
            Stopwatch.GetElapsedTime(_dragHoverStart) >= TimeSpan.FromMilliseconds(600))
            node.IsExpanded = true;
        if (_dragTickPending || _dragScrollDirection == 0 || _dragScroll is not { } scroll) return;
        if (_recordDragSurface is not { IsVisible: true } surface || _recordDrag is not { } drag ||
            RecordsAt(surface) is not { } view)
        {
            if (_dragScrollDirection < 0) scroll.LineUp();
            else scroll.LineDown();
            return;
        }

        int version = _dragHoverVersion;
        _dragTickPending = true;
        try
        {
            double elapsed = _dragScrollAt == 0 ? 16 : Stopwatch.GetElapsedTime(_dragScrollAt).TotalMilliseconds;
            _dragScrollAt = Stopwatch.GetTimestamp();
            await ScrollRecordDragEdgeAsync(view, scroll, _dragScrollDirection,
                () => version == _dragHoverVersion && ReferenceEquals(_recordDragSurface, surface) && _dragScrollDirection != 0, elapsed);
            if (version != _dragHoverVersion || !ReferenceEquals(_recordDragSurface, surface) || _dragScrollDirection == 0) return;
            RelationDropKind? kind = GetDropRelation(_recordDragKeys);
            var target = CanWriteDrop && kind is not null
                ? FindWorkspaceDropTarget(surface, surface.InputHitTest(_recordDragPoint) as DependencyObject, external: false)
                : null;
            if (target?.Record is { } record && drag.Rows.All(item => item.ObjectId == record.ObjectId)) target = null;
            SetDropCue(target, drag.Rows.Length,
                target?.Record is { } targetRecord ? RelationDropText.FormatDragCue(kind!.Value, drag.Names, targetRecord.Name) : null,
                surface);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _viewModel.StatusText = $"拖动时无法显示更多记录：{FailureText.Describe(ex)}"; ClearDropCue(); }
        finally { _dragTickPending = false; }
    }

    private async Task ScrollRecordDragEdgeAsync(RecordsView view, ScrollViewer scroll, int direction, Func<bool> stillDragging, double elapsedMs = 16)
    {
        if (!stillDragging()) return;
        scroll.ScrollToVerticalOffset(scroll.VerticalOffset + direction * Math.Clamp(elapsedMs, 1, 50) * .32);
        await Dispatcher.Yield(DispatcherPriority.Loaded);
        if (!stillDragging()) return;
        bool previous = direction < 0 && scroll.VerticalOffset <= 1 && view.Pane.HasPrevious;
        bool next = direction > 0 && scroll.ScrollableHeight - scroll.VerticalOffset <= 1 && view.Pane.HasMore;
        if (previous || next) await ExtendRecordListAsync(view.Selector, previous);
        if ((previous || next) && stillDragging()) await Dispatcher.Yield(DispatcherPriority.Loaded);
    }

    private void OnWorkspaceDragLeave(object sender, DragEventArgs e)
    {
        if (_recordDragSurface is null) ClearDropCue();
        else if (ReferenceEquals(sender, _recordDragSurface))
        {
            Point location = e.GetPosition(_recordDragSurface);
            if (!new Rect(_recordDragSurface.RenderSize).Contains(location)) ClearDropCue();
        }
    }

    private void ClearDropCue()
    {
        _dragScrollAt = 0;
        _dragHoverTimer?.Stop();
        _dragHoverVersion++;
        _dropCue?.Remove();
        _dropCue = null;
        _highlightedDrop = null;
        _dropCaption = null;
        _dragScroll = null;
        _recordDragSurface = null;
        _dragScrollDirection = 0;
    }
}
