using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SciFile.App.Presentation;
using SciFile.Core.Data;
using SciFile.Core.Domain;
using SciFile.Core.Scanning;

namespace SciFile.App.ViewModels;

public sealed partial class MainViewModel
{
    internal SciFile.Core.Projects.ProjectStorageGuard? StorageGuard { get; set; }

    internal void OnStorageDisconnected()
    {
        _editingSessions?.Clear();
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            if (_projectLifetime.IsCancellationRequested) return;
            MonitorWarning = SciFile.Core.Projects.ProjectStorageGuard.Message;
            StatusText = MonitorWarning;
            NotifyEditingSessionChanged();
        });
    }

    private SqliteWriteQueue? _checkingQueue;
    private readonly object _recheckGate = new();
    private readonly List<DirectoryChange> _changedDuringCheck = [];
    private bool _fullRecheck;
    private bool _holdWatcher;
    private bool _retryingInitialScan;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ScanNotice)), NotifyPropertyChangedFor(nameof(HasScanNotice))]
    private string _scanWarning = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ScanNotice)), NotifyPropertyChangedFor(nameof(HasScanNotice))]
    private string _monitorWarning = "";
    public string ScanNotice => string.Join("  ", new[] { MonitorWarning, ScanWarning }.Where(s => s.Length > 0));
    public bool HasScanNotice => MonitorWarning.Length > 0 || ScanWarning.Length > 0;
    internal Task Reconciliation { get; private set; } = Task.CompletedTask;
    [ObservableProperty] private bool _isChecking;
    [ObservableProperty] private bool _checkFailed;
    [ObservableProperty] private string _checkMessage = "";
    public bool IsArchivedProject => IsReadOnly && !IsChecking;

    internal void PrepareCheck(SqliteWriteQueue queue)
    {
        _checkingQueue = queue;
        queue.PauseUserWrites(true);
        lock (_recheckGate) _holdWatcher = true;
        IsChecking = true;
        IsReadOnly = true;
        CheckMessage = "正在检查文件。你可以先浏览和搜索，检查完成后即可预览和编辑。";
    }

    internal void HoldInitialChanges()
    {
        lock (_recheckGate) _holdWatcher = true;
    }

    internal async Task FinishInitialScanAsync(string root, SqliteWriteQueue queue, RefreshSummary summary, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (summary.EnumerationCompleted)
        {
            ScanWarning = StatusTextBuilder.ScanFailure(summary);
            foreach (var followUp in await DrainChangesAsync(root, ct))
            {
                if (!followUp.EnumerationCompleted) { summary = followUp; break; }
                if (followUp.ReadFailedCount > 0) ScanWarning = StatusTextBuilder.ScanFailure(followUp);
            }
            if (summary.EnumerationCompleted) return;
        }

        PrepareCheck(queue);
        _retryingInitialScan = true;
        CheckFailed = true;
        CheckMessage = StatusTextBuilder.ScanFailure(summary);
    }

    internal void StartCheck()
    {
        if (!CheckFailed && IsChecking && Reconciliation.IsCompleted && !_projectLifetime.IsCancellationRequested)
            Reconciliation = CheckFilesAsync(_projectLifetime.Token);
    }

    [RelayCommand]
    private void RetryCheck()
    {
        if (!Reconciliation.IsCompleted) return;
        CheckFailed = false;
        StartCheck();
    }

    private bool DeferWatcher(bool recursive, DirectoryChange? change)
    {
        lock (_recheckGate)
        {
            if (!_holdWatcher) return false;
            if (recursive || change is null || _changedDuringCheck.Count >= 250)
            {
                _fullRecheck = true;
                _changedDuringCheck.Clear();
            }
            else if (!_fullRecheck) _changedDuringCheck.Add(change);
            return true;
        }
    }

    private async Task<List<RefreshSummary>> DrainChangesAsync(string root, CancellationToken ct)
    {
        DirectoryChange[] changes;
        bool full;
        lock (_recheckGate)
        {
            changes = _changedDuringCheck.ToArray();
            _changedDuringCheck.Clear();
            full = _fullRecheck;
            _fullRecheck = _holdWatcher = false;
        }

        var results = new List<RefreshSummary>();
        if (full) results.Add(await _scanner!.RefreshDirectoryAsync(root, cancellationToken: ct, allowAutoAcknowledge: false));
        foreach (var change in changes) results.Add(await _scanner!.RefreshChangesAsync(change, ct));
        ct.ThrowIfCancellationRequested();
        if (_watcher?.OfflineRootCount == 0) MonitorWarning = "";
        return results;
    }

    private async Task CheckFilesAsync(CancellationToken ct)
    {
        CheckFailed = false;
        string root = CurrentProject!.RootPath;
        long last = 0;
        ScanWarning = "";
        var progress = new Progress<ScanProgressReport>(p =>
        {
            if (ct.IsCancellationRequested || !IsChecking || CheckFailed || Environment.TickCount64 - last < 100) return;
            last = Environment.TickCount64;
            CheckMessage = $"正在检查文件 · 已扫描 {p.ScannedFiles:N0} · 新增 {p.AddedCount:N0} · 更新 {p.UpdatedCount:N0} · 检查完成后可预览和编辑";
        });
        void Inspect(RefreshSummary result)
        {
            ct.ThrowIfCancellationRequested();
            if (!result.EnumerationCompleted) throw new IOException(StatusTextBuilder.ScanFailure(result));
            if (result.ReadFailedCount > 0) ScanWarning = StatusTextBuilder.ScanFailure(result);
        }
        try
        {
            Inspect(await _scanner!.RefreshDirectoryAsync(root, progress: progress, cancellationToken: ct,
                allowAutoAcknowledge: !_retryingInitialScan));
            foreach (var result in await DrainChangesAsync(root, ct)) Inspect(result);
            await RefreshRecordPanesAsync();
            ct.ThrowIfCancellationRequested();
            await ReloadFilterOptionsAsync();
            ct.ThrowIfCancellationRequested();
            _checkingQueue!.PauseUserWrites(false);
            _retryingInitialScan = false;
            IsChecking = false;
            IsReadOnly = false;
            StatusText = ScanWarning.Length > 0 ? ScanWarning : "文件检查完成，可以继续编辑";
            await ReloadCollectionsAsync();
            await LoadSelectedPreviewAsync(SelectedItem);
            ThumbnailViewportRefreshRequested?.Invoke();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested) return;
            if (!IsChecking) { StatusText = $"刷新视图失败：{Presentation.FailureText.Describe(ex)}"; return; }
            lock (_recheckGate) _holdWatcher = true;
            CheckFailed = true;
            CheckMessage = $"文件检查未完成，仍可浏览。{FailureText.Describe(ex)}";
        }
    }
}
