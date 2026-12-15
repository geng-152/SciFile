using System.Windows.Media.Imaging;
using SciFile.App.Services;
using SciFile.App.ViewModels;
using SciFile.Core.Domain;
using SciFile.Core.Services;

namespace SciFile.App.Workflows;

/// <summary>缩略图管线需要的主机能力：缓存、封面服务与列表由 ViewModel 提供。</summary>
internal interface IPreviewHost
{
    ThumbnailCacheService? ThumbnailCache { get; }
    CoverService? Covers { get; }
    IReadOnlyList<FileItemViewModel> Items { get; }
    string StatusText { get; set; }
    void ThumbnailBatchChanged();
}

/// <summary>Both panes share the latest visible order. All binding and queue state stays on the dispatcher.</summary>
internal sealed class PreviewWorkflow(IPreviewHost host)
{
    private FileItemViewModel[] _viewport = [];
    private readonly Dictionary<FileItemViewModel, CancellationTokenSource> _active = [];
    private readonly Dictionary<FileItemViewModel, (string Path, long UpdatedAt)?> _covers = [];
    private bool _pumping;
    private bool _previewPending;
    internal void PrioritizePreview(bool pending)
    {
        _previewPending = pending;
        if (!pending) Schedule();
    }

    private bool _clearing;
    private bool _stopped;
    private readonly CancellationTokenSource _lifetime = new();
    private Task _pump = Task.CompletedTask;
    private readonly HashSet<Task> _loads = [];
    public int ThumbnailBatches => _active.Count + (_pumping ? 1 : 0);
    public int Pending => _viewport.Count(CanLoad);

    public void UpdateViewportThumbnails(IReadOnlyList<FileItemViewModel> items)
    {
        if (_stopped) return;
        if (items.Count == _viewport.Length && items.SequenceEqual(_viewport))
        {
            Schedule();
            return;
        }
        var keep = items.ToHashSet();
        foreach (var item in _viewport)
        {
            if (keep.Contains(item)) continue;
            _covers.Remove(item);
            if (_active.TryGetValue(item, out var active)) active.Cancel();
            item.Thumbnail = null;
        }
        _viewport = items.Distinct().ToArray();
        Schedule();
    }

    public void CancelViewportThumbnail(FileItemViewModel item)
    {
        _coverEpoch++;
        _covers.Remove(item);
        if (_active.TryGetValue(item, out var request)) request.Cancel();
    }

    private bool CanLoad(FileItemViewModel item) =>
        item.IsPersistedRecord && item.Thumbnail is null && !item.HasNoThumbnailSource && !_active.ContainsKey(item);

    private void Schedule()
    {
        if (_stopped || _previewPending || _clearing || _pumping || host.ThumbnailCache is null || !_viewport.Any(CanLoad)) return;
        _pump = PumpAsync();
    }

    private async Task PumpAsync()
    {
        _pumping = true;
        host.ThumbnailBatchChanged();
        try
        {
            await Task.Yield();
            while (!_stopped && !_previewPending && !_clearing && _active.Count < 2)
            {
                var missing = _viewport.Where(i => CanLoad(i) && !_covers.ContainsKey(i)).ToArray();
                if (missing.Length > 0)
                {
                    long[] ids = missing.Select(i => i.ObjectId).Distinct().ToArray();
                    int epoch = _coverEpoch;
                    var covers = host.Covers is { } service
                        ? await Task.Run(() => service.GetCoverInfosAsync(ids, _lifetime.Token), _lifetime.Token)
                        : new Dictionary<long, (string Path, long UpdatedAt)>();
                    if (epoch != _coverEpoch || _clearing || _stopped) continue;
                    foreach (var item in missing)
                        if (_viewport.Contains(item)) _covers[item] = covers.TryGetValue(item.ObjectId, out var info) ? info : null;
                }

                if (_previewPending) break;
                var itemToLoad = _viewport.FirstOrDefault(i => CanLoad(i) && _covers.ContainsKey(i) &&
                    (!PreviewService.UsesViewportThumbnailQueue(i.DisplayPath) ||
                     !_active.Keys.Any(a => PreviewService.UsesViewportThumbnailQueue(a.DisplayPath))));
                if (itemToLoad is null)
                {
                    if (_viewport.Any(i => CanLoad(i) && !_covers.ContainsKey(i))) continue;
                    break;
                }
                var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                _active.Add(itemToLoad, cts);
                var task = LoadAsync(itemToLoad, cts);
                _loads.RemoveWhere(t => t.IsCompleted);
                _loads.Add(task);
            }
        }
        catch (OperationCanceledException) when (_stopped) { }
        catch (Exception ex)
        {
            if (!_stopped) host.StatusText = $"读取缩略图封面失败：{Presentation.FailureText.Describe(ex)}";
        }
        finally
        {
            _pumping = false;
            host.ThumbnailBatchChanged();
        }
    }

    private int _coverEpoch;
    private async Task LoadAsync(FileItemViewModel item, CancellationTokenSource request)
    {
        try
        {
            var ct = request.Token;
            var cover = _covers[item];
            item.HasManualCover = cover.HasValue;
            if (cover is null && (item.FileStatus is FileAccessStatus.Missing or FileAccessStatus.Detached ||
                !PreviewService.SupportsThumbnailRendering(item.DisplayPath)))
            {
                item.HasNoThumbnailSource = true;
                return;
            }
            var thumbnail = await host.ThumbnailCache!.GetOrCreateThumbnailAsync(item.Guid, item.Revision,
                item.SizeBytes, cover?.Path ?? item.DisplayPath, 240, cover?.UpdatedAt ?? 0, ct);
            if (ct.IsCancellationRequested) return;
            item.Thumbnail = thumbnail;
            item.HasNoThumbnailSource = thumbnail is null;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch { if (!request.IsCancellationRequested) item.HasNoThumbnailSource = true; }
        finally
        {
            _active.Remove(item);
            request.Dispose();
            if (!_pumping && !_stopped)
            {
                Schedule();
                if (ThumbnailBatches == 0) host.ThumbnailBatchChanged();
            }
        }
    }

    public async Task ClearCacheAsync()
    {
        if (_clearing || host.ThumbnailCache is not { } cache) return;
        _clearing = true;
        _coverEpoch++;
        try
        {
            UpdateViewportThumbnails([]);
            await cache.ClearAllCacheAsync();
            foreach (var item in host.Items)
            {
                item.Thumbnail = null;
                item.HasNoThumbnailSource = false;
            }
            host.StatusText = "已清理预览缓存";
        }
        finally { _clearing = false; Schedule(); }
    }

    public async Task StopAsync()
    {
        UpdateViewportThumbnails([]);
        _stopped = true;
        _lifetime.Cancel();
        await _pump;
        await Task.WhenAll(_loads);
        if (host.ThumbnailCache is { } cache) await cache.StopAsync();
        _lifetime.Dispose();
    }
}
