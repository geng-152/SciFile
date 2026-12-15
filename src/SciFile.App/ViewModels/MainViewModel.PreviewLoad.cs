using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SciFile.App.Presentation;
using SciFile.App.Workflows;
using SciFile.App.Services;
using SciFile.Core.Domain;
using SciFile.Core.Scanning;
using SciFile.Core.Search;
using SciFile.Core.Services;


namespace SciFile.App.ViewModels;

public sealed partial class MainViewModel
{
    private Task OnWatcherDirectoryChangedAsync(DirectoryChange change)
        => ScanWatcherAsync(change.Directory, false, null, change);
    private Task OnWatcherOverflowRescanAsync(ScanRootEntry root) => ScanWatcherAsync(root.RootPath, root.IncludeSubdirs, "监测目录已重新核对", null);
    private Task OnWatcherRootReconnectedAsync(ScanRootEntry root) => ScanWatcherAsync(root.RootPath, root.IncludeSubdirs, "监测目录已恢复", null);

    private async Task ScanWatcherAsync(string path, bool recursive, string? reason, DirectoryChange? change)
    {
        using var operation = _requests.TryStart();
        if (operation is null) return;
        var ct = _projectLifetime.Token;
        if (_scanner is null || ct.IsCancellationRequested || StorageGuard?.IsCurrent() == false || DeferWatcher(recursive, change)) return;
        try
        {
            var summary = change is null
                ? await _scanner.RefreshDirectoryAsync(path, recursive, cancellationToken: ct).ConfigureAwait(false)
                : await _scanner.RefreshChangesAsync(change, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested) return;
            if (reason is null && summary.AddedCount + summary.UpdatedCount + summary.MissingCount + summary.IgnoredCleanedCount == 0 &&
                summary.ReadFailedCount == 0 && summary.EnumerationCompleted) return;
            await Application.Current.Dispatcher.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested) return;
                if (_watcher?.OfflineRootCount == 0) MonitorWarning = "";
                if (recursive || !summary.EnumerationCompleted || summary.ReadFailedCount > 0)
                    ScanWarning = StatusTextBuilder.ScanFailure(summary);
                if (!summary.EnumerationCompleted || summary.ReadFailedCount > 0) StatusText = ScanWarning;
                else if (reason is not null) StatusText = $"{reason} · 新增 {summary.AddedCount} · 更新 {summary.UpdatedCount}";
                QueueWatcherRefresh();
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                await Application.Current.Dispatcher.InvokeAsync(() => ScanWarning = $"无法自动检查文件变化，请点击「刷新」：{FailureText.Describe(ex)}");
        }
    }

    private long _firstChange, _lastChange;
    private bool _refreshScheduled;
    internal event Action<bool>? RefreshingPanes;
    private async void QueueWatcherRefresh()
    {
        _lastChange = Environment.TickCount64;
        if (_refreshScheduled) return;
        _refreshScheduled = true;
        _firstChange = _lastChange;
        try
        {
            var ct = _projectLifetime.Token;
            while (true)
            {
                var now = Environment.TickCount64;
                int delay = (int)Math.Min(_firstChange + 1000 - now, _lastChange + 250 - now);
                if (delay <= 0 && !HasCellDraft && !HasPendingDetailSave && !RecordPanes.Any(p => p.IsListLoading)) break;
                await Task.Delay(delay > 0 ? delay : 100, ct);
            }
            _refreshScheduled = false;
            await RefreshRecordPanesAsync();
        }
        catch (OperationCanceledException) when (_projectLifetime.IsCancellationRequested) { }
        catch (Exception ex) { StatusText = $"刷新列表失败：{FailureText.Describe(ex)}"; }
    }

    internal async Task RefreshRecordPanesAsync()
    {
        using var operation = _requests.TryStart();
        if (operation is null) return;
        RefreshingPanes?.Invoke(true);
        try
        {
            await Task.WhenAll(RecordPanes.Select(pane => LoadFilesAsync(
                pane == ActiveRecordPane ? SelectedItem?.ObjectId : pane.SelectedId, pane: pane)));
            NotifySelectionChanged();
        }
        finally { RefreshingPanes?.Invoke(false); }
    }

    private async Task LoadSelectedPreviewAsync(FileItemViewModel? item)
    {
        using var operation = _requests.TryStart();
        if (operation is null) return;
        if (SelectedItem != item || _projectLifetime.IsCancellationRequested || (item is not null && !_showPreview)) return;
        var pane = ActiveRecordPane;
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        if (IsChecking)
        {
            _previewWorkflow.PrioritizePreview(false);
            SetPreviewPlaceholder(PreviewState.Empty, "正在检查文件", "完成后自动显示预览");
            return;
        }
        _previewWorkflow.PrioritizePreview(item is { IsPersistedRecord: true });

        if (item is null)
        {
            SetPreviewPlaceholder(PreviewState.Empty, "未选择记录", string.Empty);
            return;
        }

        if (!item.IsPersistedRecord)
        {
            SetPreviewPlaceholder(PreviewState.Empty, "暂无预览", string.Empty);
            return;
        }

        BeginPreviewLoad();
        _previewCts = CancellationTokenSource.CreateLinkedTokenSource(_projectLifetime.Token);
        CancellationToken ct = _previewCts.Token;

        try
        {
            string previewPath = item.DisplayPath;
            bool isManualCover = false;
            if (_covers is not null)
            {
                string? coverPath = await Task.Run(() => _covers.GetCoverFilePathAsync(item.ObjectId, ct), ct);
                if (ct.IsCancellationRequested || SelectedItem != item || ActiveRecordPane != pane) return;
                if (!string.IsNullOrEmpty(coverPath))
                {
                    previewPath = coverPath;
                    isManualCover = true;
                }
            }

            // 封面状态驱动右键/右栏「删除手工封面」是否出现。
            item.HasManualCover = isManualCover;

            if (item.IsVirtualEntity && !isManualCover)
            {
                SetPreviewPlaceholder(
                    PreviewState.Entity,
                    "这条记录没有对应的文件", string.Empty);
                return;
            }

            if (!isManualCover && item.FileStatus is FileAccessStatus.Missing or FileAccessStatus.Detached)
            {
                SetPreviewPlaceholder(PreviewState.Missing, "在原位置找不到文件", "请检查文件是否改名、移走，或所在硬盘是否已连接。原有笔记和标签仍保留。");
                return;
            }

            PreviewOutcome outcome;
            if (!isManualCover && _thumbCache is not null &&
                string.Equals(Path.GetExtension(previewPath), ".pdf", StringComparison.OrdinalIgnoreCase))
            {
                BitmapSource? cached = await Task.Run(() => _thumbCache.GetOrCreateThumbnailAsync(
                    item.Guid, item.Revision, item.SizeBytes, previewPath, 640, cancellationToken: ct), ct);
                outcome = cached is not null ? new PreviewOutcome(cached, null, null)
                    : await PreviewService.LoadPreviewAsync(previewPath, 640, ct);
            }
            else if (!isManualCover && _thumbCache is { } cache && PrivateFormatThumbnail.Supports(previewPath))
            {
                outcome = await PreviewService.LoadPreviewWithCachedThumbnailAsync(previewPath,
                    (size, token) => cache.GetOrCreateThumbnailAsync(
                        item.Guid, item.Revision, item.SizeBytes, previewPath, size, cancellationToken: token), ct);
            }
            else
            {
                outcome = await PreviewService.LoadPreviewAsync(previewPath, 640, ct);
            }
            if (ct.IsCancellationRequested || ActiveRecordPane != pane || !ReferenceEquals(SelectedItem, item))
            {
                return;
            }

            PreviewDisplayAtNativeSize = outcome.DisplayAtNativeSize;
            PreviewImage = outcome.Image;
            PreviewText = outcome.TextPreview ?? string.Empty;
            HasTextPreview = !string.IsNullOrEmpty(outcome.TextPreview);
            PreviewTable = outcome.TablePreview;
            HasTablePreview = outcome.TablePreview is not null;
            PreviewMessage = outcome.Message ?? string.Empty;

            if (outcome.TablePreview is { Table: { } previewTable })
            {
                PreviewCaption = PreviewCaptionBuilder.Table(previewTable.Rows.Count, previewTable.Columns.Count, outcome.Limits, outcome.TextEncoding);
                SetPreviewState(PreviewState.Table, string.Empty, string.Empty);
            }
            else if (outcome.Image is not null)
            {
                PreviewCaption = isManualCover ? "自定义封面" : string.Empty;
                SetPreviewState(PreviewState.Image, string.Empty, string.Empty);
            }
            else if (outcome.TextPreview is { } textPreview)
            {
                if (textPreview.Length == 0)
                {
                    SetPreviewPlaceholder(
                        PreviewState.Unsupported,
                        "文件为空", string.Empty);
                }
                else
                {
                    PreviewCaption = PreviewCaptionBuilder.Text(outcome.Limits, outcome.TextEncoding, outcome.Message);
                    SetPreviewState(PreviewState.Text, string.Empty, string.Empty);
                }
            }
            else
            {
                string message = outcome.Message ?? string.Empty;
                if (item.FileStatus == FileAccessStatus.Missing ||
                    message.Contains("不存在", StringComparison.Ordinal))
                {
                    SetPreviewPlaceholder(
                        PreviewState.Missing,
                        "在原位置找不到文件", "请检查文件是否改名、移走，或所在硬盘是否已连接。原有笔记和标签仍保留。");
                }
                else if (item.HasReadFailure || message.Contains("失败", StringComparison.Ordinal))
                {
                    SetPreviewPlaceholder(PreviewState.ReadFailed, "读取失败", message);
                }
                else
                {
                    SetPreviewPlaceholder(PreviewState.Unsupported, "暂不支持预览", message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && SelectedItem == item && ActiveRecordPane == pane)
            {
                SetPreviewPlaceholder(PreviewState.ReadFailed, "预览失败", FailureText.Describe(ex));
            }
        }
        finally
        {
            if (_previewCts?.Token == ct) _previewWorkflow.PrioritizePreview(false);
        }
    }
}
