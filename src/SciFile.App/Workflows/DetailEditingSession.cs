using System.Windows;
using System.Windows.Threading;
using SciFile.App.ViewModels;
using SciFile.Core.Domain;
using SciFile.Core.Services;

namespace SciFile.App.Workflows;

/// <summary>编辑保存管线需要的主机能力：绑定状态与刷新动作由 ViewModel 提供，本类不持有界面状态。</summary>
internal interface IDetailEditingHost
{
    FileItemViewModel? ActiveDetailItem { get; }
    string DetailSummary { get; set; }
    IReadOnlyList<EditableFieldViewModel> FieldEditors { get; }
    string DetailSaveStateLabel { get; set; }
    bool DetailSaveFailed { get; set; }
    string StatusText { get; set; }
    MetadataService? Metadata { get; }
    SessionUndoService? Undo { get; }
    Task RefreshUnitSuggestionsAsync();
    Task RefreshRowCellsAsync(IReadOnlyList<FileItemViewModel> rows);
    void NotifyUndoStateChanged();

    /// <summary>后台去抖自动保存：只落简介与会话，不得提交正在录入的属性行草稿。</summary>
    Task AutoSaveRequestedAsync();
}

internal sealed record DetailSaveSnapshot(
    FileItemViewModel Item,
    string Summary,
    IReadOnlyList<FieldValueSaveInput> Inputs,
    EditContext Context);

internal sealed class EditContext(ObjectMetadataSnapshot basis, IReadOnlyList<FieldValueSaveInput> displayed)
{
    public ObjectMetadataSnapshot Basis { get; set; } = basis;
    public Dictionary<long, FieldValueSaveInput> Displayed { get; } = displayed.ToDictionary(f => f.FieldId);
}

/// <summary>
/// 详情自动保存：80ms/400ms 去抖、单飞提交、取消与失败后保留待保存标记。
/// 只持有定时器与在途任务，绑定状态继续留在 ViewModel。
/// </summary>
internal sealed class DetailEditingSession
{
    private readonly IDetailEditingHost _host;
    private DispatcherTimer? _timer;
    private Task? _pendingFlush;
    private bool _hasUnsaved;
    private EditContext? _context;
    private readonly SemaphoreSlim _save = new(1, 1);
    public bool ReloadResolvedField { get; set; }
    public void Loaded(ObjectDetailDto detail)
    {
        _context = new(ObjectMetadataSnapshot.FromDetail(detail), BuildInputs());
        ReloadResolvedField = false;
    }

    public void Attached(EditableFieldViewModel editor)
    {
        if (_context is not { } state) return;
        state.Displayed[editor.FieldId] = FieldValueInputFactory.Build(editor.ToDraft());
        state.Basis = state.Basis with
        {
            PreviousFieldValues = state.Basis.PreviousFieldValues.Where(x => x.FieldId != editor.FieldId)
                .Append(new FieldValueSaveInput(editor.FieldId)).ToArray()
        };
    }

    public DetailSaveSnapshot Capture(FileItemViewModel item, IReadOnlyList<FieldValueSaveInput> inputs)
    {
        if (_context is null || _context.Basis.Guid != item.Guid || _context.Basis.ObjectId != item.ObjectId)
            throw new InvalidOperationException("记录尚未加载完成。");
        return new(item, _host.DetailSummary, inputs.Where(v =>
            !MetadataService.SameValue(_context.Displayed.GetValueOrDefault(v.FieldId), v)).ToArray(), _context);
    }

    public DetailEditingSession(IDetailEditingHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public bool SuppressAutoSave { get; set; }

    public bool HasPending => _hasUnsaved || _pendingFlush is { IsCompleted: false };

    public void MarkClean()
    {
        _hasUnsaved = false;
        _host.DetailSaveFailed = false;
    }

    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
    }

    public void ScheduleAutoSave(bool immediate)
    {
        if (SuppressAutoSave || _host.Metadata is null || _host.ActiveDetailItem is not { IsPersistedRecord: true })
        {
            return;
        }

        _hasUnsaved = true;
        _host.DetailSaveStateLabel = "待保存...";
        if (Application.Current is null)
        {
            return;
        }

        if (_timer is null)
        {
            _timer = new DispatcherTimer();
            _timer.Tick += async (_, _) =>
            {
                _timer?.Stop();
                // 自动保存只负责简介/会话；属性行草稿由 Enter 或真正离行决定，后台保存不能把编辑器强行收起。
                await _host.AutoSaveRequestedAsync();
            };
        }

        _timer.Stop();
        _timer.Interval = TimeSpan.FromMilliseconds(immediate ? 80 : 400);
        _timer.Start();
    }

    public async Task SaveNowAsync()
    {
        await WaitForInFlightAsync();
        if (_host.ActiveDetailItem is not { IsPersistedRecord: true }) return;
        _hasUnsaved = true;
        await FlushAsync(showSavedStatusInBar: true);
    }

    public async Task<bool> FlushAsync(bool interactive = true, bool showSavedStatusInBar = false)
    {
        _timer?.Stop();
        await WaitForInFlightAsync();
        if (!_hasUnsaved) return true;
        if (_host.Metadata is null || _host.ActiveDetailItem is not { IsPersistedRecord: true } item) return false;
        var snapshot = Capture(item, BuildInputs());
        _hasUnsaved = false;
        var commit = CommitAsync(snapshot, showSavedStatusInBar, interactive);
        _pendingFlush = commit;
        return await commit;
    }

    public async Task WaitForInFlightAsync()
    {
        while (_pendingFlush is { IsCompleted: false } inFlight) await inFlight;
    }

    public async Task<bool> CommitAsync(DetailSaveSnapshot snapshot, bool showSavedStatusInBar = false, bool interactive = true)
    {
        await _save.WaitAsync();
        try { return await SaveCoreAsync(snapshot, showSavedStatusInBar, interactive); }
        finally { _save.Release(); }
    }

    private async Task<bool> SaveCoreAsync(DetailSaveSnapshot snapshot, bool showSavedStatusInBar, bool interactive)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        MetadataService? metadata = _host.Metadata;
        if (metadata is null)
        {
            return false;
        }

        bool isStillCurrent = ReferenceEquals(_host.ActiveDetailItem, snapshot.Item);
        if (isStillCurrent)
        {
            _host.DetailSaveStateLabel = "正在保存…";
        }

        try
        {
            var state = snapshot.Context;
            var basis = state.Basis;
            var change = await EditResolution.SaveAsync(metadata, basis,
                snapshot.Summary == basis.Summary ? null : snapshot.Summary, snapshot.Inputs, interactive);
            if (_host.Undo is { } undo && change.Changed)
            {
                undo.Record($"修改“{snapshot.Item.Name}”属性", change);
                _host.NotifyUndoStateChanged();
            }

            var changedIds = snapshot.Inputs.Select(v => v.FieldId).ToHashSet();
            state.Basis = basis with
            {
                Summary = snapshot.Summary != basis.Summary || _host.DetailSummary == snapshot.Summary
                    ? change.After.Summary : basis.Summary,
                PreviousFieldValues = basis.PreviousFieldValues.Where(v => !changedIds.Contains(v.FieldId))
                    .Concat(change.After.PreviousFieldValues.Where(v => changedIds.Contains(v.FieldId))).ToArray()
            };
            foreach (var input in snapshot.Inputs) state.Displayed[input.FieldId] = input;
            snapshot.Item.Summary = change.After.Summary;
            if (ReferenceEquals(_host.ActiveDetailItem, snapshot.Item) && state == _context)
            {
                if (_host.DetailSummary == snapshot.Summary && change.After.Summary != snapshot.Summary)
                {
                    SuppressAutoSave = true;
                    try { _host.DetailSummary = change.After.Summary; }
                    finally { SuppressAutoSave = false; }
                }
                ReloadResolvedField = snapshot.Inputs.Any(v => !MetadataService.SameValue(change.After.Field(v.FieldId), v));
                _host.DetailSaveFailed = false;
                _host.DetailSaveStateLabel = _hasUnsaved ? "待保存..." : string.Empty;
            }

            try
            {
                await _host.RefreshUnitSuggestionsAsync();
                await _host.RefreshRowCellsAsync([snapshot.Item]);
            }
            catch (Exception refreshError)
            {
                _host.StatusText = $"内容已保存，列表刷新失败。{Presentation.FailureText.Describe(refreshError)}";
                return true;
            }
            if (showSavedStatusInBar)
            {
                _host.StatusText = $"已保存属性与笔记：{snapshot.Item.Name}";
            }

            return true;
        }
        catch (Exception ex)
        {
            if (ReferenceEquals(_host.ActiveDetailItem, snapshot.Item))
            {
                _hasUnsaved = true;
                _host.DetailSaveFailed = true;
                _host.DetailSaveStateLabel = $"保存失败「{snapshot.Item.Name}」";
            }
            _host.StatusText = ex is MetadataConflictException
                ? "记录已有其他修改，草稿已保留。请在离开前核对。"
                : Presentation.FailureText.Describe(ex);
            return false;
        }
    }

    private IReadOnlyList<FieldValueSaveInput> BuildInputs()
        => FieldValueInputFactory.BuildAll(_host.FieldEditors.Select(editor => editor.ToDraft()));
}
