using System.Diagnostics;
using SciFile.App.Presentation;

namespace SciFile.App.ViewModels;

public sealed partial class MainViewModel
{
    private long? _lastSelection;
    private CancellationTokenSource? _selectionCts;
    private CancellationTokenSource? _detailCts;
    private bool _showInspector = true;
    private bool _showPreview = true;
    internal Task SelectionQuiet { get; private set; } = Task.CompletedTask;

    private void StartSelectionLoad(FileItemViewModel? item)
    {
        _selectionCts?.Cancel();
        _selectionCts?.Dispose();
        _selectionCts = CancellationTokenSource.CreateLinkedTokenSource(_projectLifetime.Token);
        _detailCts?.Cancel();
        _previewCts?.Cancel();
        IsReplacementCandidate = false;
        bool defer = SelectionTiming.ShouldDefer(_lastSelection is long at ? Stopwatch.GetElapsedTime(at) : null);
        _lastSelection = Stopwatch.GetTimestamp();
        var ct = _selectionCts.Token;
        SelectionQuiet = defer ? Task.Delay(SelectionTiming.QuietMilliseconds, ct) : Task.CompletedTask;
        if (item is not null && defer) BeginPreviewLoad();
        _selectionFrameTask = FinishSelectionAsync(ActiveRecordPane, item, ct);
    }

    private async Task FinishSelectionAsync(RecordPaneState pane, FileItemViewModel? item, CancellationToken ct)
    {
        try
        {
            await SelectionQuiet;
            if (ct.IsCancellationRequested || ActiveRecordPane != pane || SelectedItem != item) return;
            await Task.WhenAll(_showPreview || item is null ? LoadSelectedPreviewAsync(item) : Task.CompletedTask,
                _showInspector || item is null ? LoadSelectedDetailAsync(item) : Task.CompletedTask);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    internal void SetInspectorVisibility(bool visible, bool preview)
    {
        preview &= visible;
        if (_showInspector == visible && _showPreview == preview) return;
        bool resumeDetail = visible && !_showInspector && !IsSelectedDetailReady;
        bool resumePreview = preview && !_showPreview;
        _showInspector = visible;
        _showPreview = preview;
        if (!visible) _detailCts?.Cancel();
        if (!preview) _previewCts?.Cancel();
        if (!SelectionQuiet.IsCompleted || _projectLifetime.IsCancellationRequested || SelectedItem is null) return;
        if (resumeDetail || resumePreview)
            _selectionFrameTask = Task.WhenAll(resumeDetail ? LoadSelectedDetailAsync(SelectedItem) : Task.CompletedTask,
                resumePreview ? LoadSelectedPreviewAsync(SelectedItem) : Task.CompletedTask);
    }
}
