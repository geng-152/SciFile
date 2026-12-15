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
    private static List<FileItemViewModel> MapBrowseRows(IReadOnlyList<BrowseRow> rows)
        => FileRowMapper.MapBrowseRows(rows);

    private static string FormatRefreshSummary(RefreshSummary s)
        => StatusTextBuilder.Refresh(s);

    public List<FileItemViewModel> GetTargetSelection()
        => IsGlobalGraphOpen ? [] : SelectionResolver.TargetSelection(SelectedItem, SelectedItems);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSaveRetryAvailable))]
    private bool _cellSaveFailed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsSaveRetryAvailable))]
    private bool _detailSaveFailed;

    internal bool HasCellDraft { get; set; }

    public bool IsSaveRetryAvailable => CellSaveFailed || DetailSaveFailed;

    public bool HasPendingDetailSave =>
        _detailEditing.HasPending || HasUncommittedFieldDraft || !_activeFieldCommit.IsCompleted;

    private async Task SaveDetailsAsync()
    {
        if (_activeDetailItem is not { IsPersistedRecord: true })
        {
            return;
        }

        if (!await CommitActiveFieldEditAsync())
        {
            return;
        }

        await _detailEditing.SaveNowAsync();
    }

    private void ScheduleDetailAutoSave(bool immediate) => _detailEditing.ScheduleAutoSave(immediate);

    public async Task<bool> FlushPendingDetailSaveAsync()
    {
        if (HasCellDraft)
        {
            StatusText = "表格还有未保存的输入，请先重试或取消该单元格的修改。";
            return false;
        }
        if (!await TryLeaveFieldEditAsync()) return false;
        return await _detailEditing.FlushAsync() && !HasPendingDetailSave;
    }

    /// <summary>
    /// 后台去抖自动保存：只落简介/笔记，不提交正在录入的属性行草稿。
    /// 否则 80ms/400ms 定时器会把「用户还在输入」误判成离行，编辑器被强行收起。
    /// </summary>
    private async Task AutoSaveDetailAsync()
    {
        if (!_activeFieldCommit.IsCompleted) return;
        await _detailEditing.FlushAsync(interactive: false);
    }

    FileItemViewModel? IDetailEditingHost.ActiveDetailItem => _activeDetailItem;

    string IDetailEditingHost.DetailSummary
    {
        get => DetailSummary;
        set => DetailSummary = value;
    }

    IReadOnlyList<EditableFieldViewModel> IDetailEditingHost.FieldEditors => FieldEditors;

    string IDetailEditingHost.DetailSaveStateLabel
    {
        get => DetailSaveStateLabel;
        set => DetailSaveStateLabel = value;
    }

    string IDetailEditingHost.StatusText
    {
        get => StatusText;
        set => StatusText = value;
    }

    MetadataService? IDetailEditingHost.Metadata => _metadata;

    SessionUndoService? IDetailEditingHost.Undo => _undo;

    Task IDetailEditingHost.RefreshUnitSuggestionsAsync() => RefreshUnitSuggestionsOnlyAsync();

    Task IDetailEditingHost.RefreshRowCellsAsync(IReadOnlyList<FileItemViewModel> rows) => LoadTableFieldCellsAsync(rows);

    void IDetailEditingHost.NotifyUndoStateChanged() => NotifyUndoStateChanged();


    Task IDetailEditingHost.AutoSaveRequestedAsync() => AutoSaveDetailAsync();

    public void StopBackgroundTimers()
    {
        _detailEditing.Stop();
    }

    internal int ThumbnailBatches => _previewWorkflow.ThumbnailBatches + _previewWorkflow.Pending;
    public bool IsThumbnailBusy => _previewWorkflow.ThumbnailBatches > 0;

    internal event Action? ThumbnailViewportRefreshRequested;

    [RelayCommand]
    private async Task ClearThumbnailCacheAsync()
    {
        _previewCts?.Cancel();
        await _previewWorkflow.ClearCacheAsync();
        await LoadSelectedPreviewAsync(SelectedItem);
        ThumbnailViewportRefreshRequested?.Invoke();
    }

    internal Task StopThumbnailsAsync() => _previewWorkflow.StopAsync();

    internal void UpdateViewportThumbnails(IReadOnlyList<FileItemViewModel> items)
        => _previewWorkflow.UpdateViewportThumbnails(IsChecking ? [] : items);

    ThumbnailCacheService? IPreviewHost.ThumbnailCache => _thumbCache;

    CoverService? IPreviewHost.Covers => _covers;

    IReadOnlyList<FileItemViewModel> IPreviewHost.Items => RecordPanes.SelectMany(pane => pane.Items).ToArray();

    string IPreviewHost.StatusText
    {
        get => StatusText;
        set => StatusText = value;
    }

    void IPreviewHost.ThumbnailBatchChanged()
    {
        OnPropertyChanged(nameof(IsThumbnailBusy));
        OnPropertyChanged(nameof(BackgroundStatus));
    }
}
