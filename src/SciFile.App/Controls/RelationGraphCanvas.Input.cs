using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SciFile.App.Presentation;

namespace SciFile.App.Controls;

internal partial class RelationGraphCanvas
{
    private RelationGraphPointerGesture? _pointer;
    // 所有节点共享一个 WPF 命中元素，跨节点不会触发 ToolTipService 的元素切换。
    internal ToolTip NodeHint { get; } = new()
    {
        Placement = PlacementMode.Relative,
        IsHitTestVisible = false,
        Focusable = false,
        StaysOpen = true
    };

    protected virtual Point PointerPosition(MouseEventArgs args) => args.GetPosition(this);
    protected virtual bool CapturePointer() => CaptureMouse();

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        if (PassiveOverview) ExitHover();
        if (PassiveOverview || e.ChangedButton != MouseButton.Left || _pointer.HasValue)
        {
            return;
        }

        Point point = PointerPosition(e);
        if (!new Rect(RenderSize).Contains(point) || !CapturePointer())
        {
            return;
        }

        if (IsMouseCaptured)
        {
            Focus();
        }

        PointerStarting?.Invoke();
        if (!_releaseRequested) StopMotion();
        FlushCamera();
        long? id = HitNode(point);
        if (_releaseRequested && id.HasValue)
        {
            if (_drag is not { IsPrepared: true } returning) StopMotion();
            else if (returning.RootId == id) HoldPublishedFrame(returning);
            // A press elsewhere must not pause the whole return while we
            // wait for the pointer to cross the drag threshold.
        }
        Vector grabOffset = id is long objectId
            ? _viewport.ToWorld(point) - _paintedViewport.ToWorld(GetScreenNode(objectId).Position)
            : default;
        _pointer = new RelationGraphPointerGesture(point, id, id.HasValue && id != _projection?.CenterObjectId, grabOffset, _viewport);
        ExitHover(drag: true);
        e.Handled = true;
    }

    protected override void OnPreviewMouseMove(MouseEventArgs e)
    {
        base.OnPreviewMouseMove(e);
        Point point = PointerPosition(e);
        if (_pointer.HasValue)
        {
            TrackPointer(point);
            e.Handled = true;
        }
        else if (_drag is null)
        {
            FlushCamera();
            if (new Rect(RenderSize).Contains(point)) SetHover(HitNode(point), point);
            else ExitHover();
        }
    }

    protected override void OnPreviewMouseUp(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseUp(e);
        if (e.ChangedButton != MouseButton.Left || !_pointer.HasValue)
        {
            return;
        }

        Point point = PointerPosition(e);
        RelationGraphPointerGesture finished = TrackPointer(point);
        CancelPointer();
        if (finished.HasDragged && finished.CanMoveNode)
        {
            ReleaseDrag();
        }
        else if (!finished.HasDragged && finished.NodeId.HasValue && _releaseRequested) FinishDrag();
        e.Handled = true;
        // 短点击使用按下时的记录身份，后台坐标更新不会把点击转给另一节点。
        if (finished.HasDragged || !new Rect(RenderSize).Contains(point))
        {
            return;
        }

        if (finished.NodeId is long id)
        {
            InvokeNode(id);
        }
    }

    protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
    {
        base.OnPreviewMouseWheel(e);
        if (PassiveOverview)
        {
            ExitHover();
            return;
        }
        if (!_pointer.HasValue)
        {
            Point point = PointerPosition(e);
            if (!_releaseRequested) StopMotion();
            if (_hoverId.HasValue || !HoverIdle || _hover.Target.HasValue) ExitHover();
            SetViewport(_viewport.Zoom(point, Math.Pow(1.2, e.Delta / 120.0)), interactive: true);
        }

        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_pointer.HasValue)
        {
            if (_releaseRequested && _pointer.Value.NodeId.HasValue) FinishDrag();
            else ReleaseDrag();
        }
        _pointer = null;
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        ExitHover();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_pointer.HasValue)
        {
            return;
        }

        // Modifier keys and unrelated shortcuts must not cut a release short.
        if (e.Key is not (Key.Left or Key.Right or Key.Up or Key.Down or Key.Add or Key.OemPlus
            or Key.Subtract or Key.OemMinus or Key.Enter)) return;
        FinishDrag();
        var center = new Point(RenderSize.Width / 2, RenderSize.Height / 2);
        switch (e.Key)
        {
            case Key.Left: FreezeLayout(); SetViewport(_viewport.Pan(new Vector(32, 0))); break;
            case Key.Right: FreezeLayout(); SetViewport(_viewport.Pan(new Vector(-32, 0))); break;
            case Key.Up: FreezeLayout(); SetViewport(_viewport.Pan(new Vector(0, 32))); break;
            case Key.Down: FreezeLayout(); SetViewport(_viewport.Pan(new Vector(0, -32))); break;
            case Key.Add:
            case Key.OemPlus: FreezeLayout(); SetViewport(_viewport.Zoom(center, 1.2)); break;
            case Key.Subtract:
            case Key.OemMinus: FreezeLayout(); SetViewport(_viewport.Zoom(center, 1 / 1.2)); break;
            case Key.Enter when _activeId is long id: InvokeNode(id); break;
            default: return;
        }

        e.Handled = true;
    }

    private void HoldPublishedFrame(RelationGraphDynamics motion)
    {
        _dragTimer.Stop();
        _dragIndexBuild?.Cancel();
        _dragFrameGeneration++;
        motion.RestorePaintedPositions();
        motion.CopyPositionsTo(_positions);
        foreach (long id in motion.NodeIds) _screen.Remove(id);
    }

    private RelationGraphPointerGesture TrackPointer(Point point)
    {
        RelationGraphPointerGesture gesture = _pointer!.Value.Track(point,
            SystemParameters.MinimumHorizontalDragDistance, SystemParameters.MinimumVerticalDragDistance);
        _pointer = gesture;
        if (gesture.HasDragged)
        {
            if (gesture.CanMoveNode && gesture.NodeId is long id)
            {
                RelationGraphDynamics? previous = null;
                if (_releaseRequested && _drag is { } returning)
                {
                    _releaseRequested = _finishOnPublishedFrame = _releaseAfterPublishedFrame = false;
                    _rebound = null;
                    _lastNeighborhoodUpdate = 0;
                    if (returning.RootId == id) returning.Regrab(_viewport.Scale);
                    else
                    {
                        HoldPublishedFrame(returning);
                        previous = returning;
                        CancelDrag();
                    }
                }
                PullNode(id, gesture.NodePosition(point), previous);
            }
            else
            {
                RelationGraphViewport panned = gesture.PannedViewport(point);
                if (panned != _viewport)
                {
                    SetViewport(panned, interactive: true);
                }
            }
        }

        return gesture;
    }

    private void CancelPointer()
    {
        _pointer = null;
        if (IsMouseCaptured)
        {
            ReleaseMouseCapture();
        }
    }

    private void InvokeNode(long id)
    {
        _activeId = id;
        Redraw();
        NodeInvoked?.Invoke(_nodes[id]);
    }

    private void SetHover(long? id, Point pointer = default)
    {
        if (_hoverId == id)
        {
            return;
        }

        double hitAt = _hoverClock.Elapsed.TotalMilliseconds;
        _hoverId = id;
        if (id is long pointId && IsVisible)
        {
            NodeHint.PlacementTarget = this;
            NodeHint.HorizontalOffset = pointer.X + 12;
            NodeHint.VerticalOffset = pointer.Y + 16;
            NodeHint.Content = _nodes[pointId].Name;
            NodeHint.IsOpen = true;
        }
        else NodeHint.IsOpen = false;
        if (_projection?.CenterObjectId is null)
        {
            _hover.PointAt(id, _viewport.Scale < .28, hitAt);
            UpdateHover();
        }
        else
        {
            RedrawHighlight();
            if (_swap is not null) RefreshGpuHover();
        }
    }
    private void ClearNodeHint()
    {
        _hoverId = null;
        NodeHint.IsOpen = false;
        NodeHint.PlacementTarget = null;
        ResetHover();
    }
}
