using System.Diagnostics;
using System.Windows;
using SciFile.App.Presentation;

namespace SciFile.App.Controls;

internal partial class RelationGraphCanvas
{
    private bool _releaseRequested;
    private bool _releaseAfterPublishedFrame;
    private bool _finishOnPublishedFrame;
    internal double DragReleasePlanMs { get; private set; }

    private void ReleaseDrag()
    {
        if (_drag is not { } drag || _releaseRequested)
        {
            return;
        }
        _releaseRequested = true;
        if (!drag.IsPrepared)
        {
            // 快速拖放时邻域仍在准备，等首帧真正绘制后再解除指针约束。
            return;
        }
        // 松手时以最后显示的整簇为准，不再补画一帧追赶指针的位移。
        // 尚未发布首帧的快速拖放仍等它完成，避免丢失整次手势。
        if (PaintedDragPosition.HasValue)
        {
            // 让后台正在画的旧帧自然结束，但不再允许它覆盖松手起点。
            if (_rasterizingDrag) _dragFrameGeneration++;
            BeginRelease(drag);
        }
        else
        {
            _dragTimer.Start();
            AdvanceDrag();
        }
    }

    private void BeginRelease(RelationGraphDynamics drag)
    {
        _dragTimer.Stop();
        long started = Stopwatch.GetTimestamp();
        drag.RestorePaintedPositions();
        drag.CopyPositionsTo(_positions);
        drag.Release();
        DragReleasePlanMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        _lastNeighborhoodUpdate = 0;
        _rebound = Stopwatch.StartNew();
        _dragTimer.Start(wakeBetweenFrames: UsingGpu);
    }

    private bool AdvanceReleaseFrame(RelationGraphDynamics drag, TimeSpan elapsed)
    {
        long started = Stopwatch.GetTimestamp();
        bool moving = drag.AdvanceRelease(elapsed, _viewport.Scale);
        LastDragContactMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
        return moving;
    }
}
