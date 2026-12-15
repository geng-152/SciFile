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
    private readonly WorkspaceRequests _requests = new();
    internal Task DrainRequestsAsync() => _requests.CloseAsync();

    /// <summary>一次查询当前页的收藏成员关系；查询失败只影响星标，不阻塞列表。</summary>
    private async Task ApplyFavoriteStatesAsync(IReadOnlyList<FileItemViewModel> rows, CancellationToken cancellationToken)
    {
        if (_collections is null)
        {
            return;
        }

        long[] ids = rows.Where(row => row.IsPersistedRecord).Select(row => row.ObjectId).Distinct().ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        try
        {
            IReadOnlySet<long> favorites = await _collections.GetFavoriteObjectIdsAsync(ids, cancellationToken);
            foreach (FileItemViewModel row in rows)
            {
                if (row.IsPersistedRecord)
                {
                    row.IsFavorite = favorites.Contains(row.ObjectId);
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // 星标是辅助信息：收藏查询失败不改变列表状态。
        }
    }

    private async Task LoadFilesAsync(long? restoreSelectedId = null, bool debounce = false, BrowseRow? linkedRow = null,
        bool preserveOnTooShort = false, RecordPaneState? pane = null)
    {
        using var operation = _requests.TryStart();
        if (operation is null) return;
        if (_lifecycle is null || _searchService is null || _projectLifetime.IsCancellationRequested)
        {
            return;
        }

        pane ??= ActiveRecordPane;
        bool IsActive() => ReferenceEquals(pane, ActiveRecordPane);
        if (IsActive() && (HasCellDraft || HasPendingDetailSave || IsFieldEditActive) && !await TryLeaveDetailAsync()) return;
        var nav = IsActive() ? CaptureNavigation() : pane.Navigation;
        if (nav is null) return;
        pane.Navigation = nav;
        long[] previousSelection = IsActive() ? SelectedItems.Select(i => i.ObjectId).ToArray() : pane.Selection;
        long[] restoreIds = restoreSelectedId is null ? [] : previousSelection.Append(restoreSelectedId.Value).Distinct().ToArray();
        long[] rangeIds = pane.RefreshAnchor is long anchor ? [.. restoreIds, anchor] : restoreIds;
        pane.RefreshAnchor = null;
        CancellationToken ct = pane.BeginRequest(_projectLifetime.Token);
        int version = pane.Version;
        SetPaneLoading(pane, true);
        string query = nav.Query.Trim();
        BrowseFilter filter = nav.Filter;

        try
        {
            if (debounce)
            {
                await Task.Delay(200, ct);
            }

            if (query.Length == 1 && preserveOnTooShort)
            {
                if (IsActive()) StatusText = "再输入一个字就能搜索了";
                return;
            }

            pane.HasMore = false;
            pane.HasPrevious = false;
            if (IsActive()) { HasMoreItems = false; HasPreviousItems = false; }
            if (CanLoadDetails(pane))
            {
                await LoadDetailsTreeAsync(pane, nav, restoreIds, rangeIds, restoreSelectedId, ct);
                if (IsActive())
                {
                    StatusText = query.Length == 1 ? "再输入一个字就能搜索了" : string.Empty;
                    RememberNavigation();
                    if (restoreSelectedId is not null && SelectedItem?.ObjectId == restoreSelectedId)
                        FileNavigationRequested?.Invoke(SelectedItem);
                }
                return;
            }
            var result = await Task.Run(async () =>
            {
                var ids = await _searchService.ReadOrderedIdsAsync(query, filter, ct);
                var range = GridRange.ForSelection(ids, linkedRow is null ? rangeIds : [linkedRow.ObjectId], PageSize);
                var loaded = await ReadGridRangeAsync(ids, range.Start, range.End, ct);
                return (ids, range, loaded);
            }, ct);
            ct.ThrowIfCancellationRequested();
            if (version != pane.Version) return;
            if (IsActive() && (HasCellDraft || HasPendingDetailSave)) return;
            var rows = result.loaded;
            if (linkedRow is not null && rows.All(r => r.ObjectId != linkedRow.ObjectId))
            {
                if (IsActive()) StatusText = "当前项目中找不到这条关联记录。请检查记录回收站。";
                return;
            }
            int totalCount = result.ids.Length;
            bool hasMore = result.range.End < totalCount;
            pane.OrderedIds = result.ids;
            pane.Offset = result.range.End;
            pane.StartOffset = result.range.Start;
            pane.Details = null;
            pane.DetailsRows = null;
            pane.Items = new ObservableCollection<FileItemViewModel>(rows);
            pane.HasMore = hasMore;
            pane.HasPrevious = pane.StartOffset > 0;
            pane.SelectedId = (rows.FirstOrDefault(row => row.ObjectId == restoreSelectedId) ?? rows.FirstOrDefault())?.ObjectId;
            var restoreSet = restoreIds.ToHashSet();
            pane.Selection = rows.Where(row => restoreSet.Contains(row.ObjectId)).Select(row => row.ObjectId).ToArray();
            pane.Status = query.Length == 1 ? "再输入一个字就能搜索了" : string.Empty;
            pane.ResultSummary = query.Length > 0
                ? StatusTextBuilder.Search(rows.Count, hasMore)
                : StatusTextBuilder.Browse(totalCount, rows.Count);
            pane.IsListEmpty = rows.Count == 0;
            PublishPane(pane);
            if (IsActive())
            {
                StatusText = pane.Status;
                RememberNavigation();
                if (restoreSelectedId is not null && SelectedItem?.ObjectId == restoreSelectedId)
                    FileNavigationRequested?.Invoke(SelectedItem);
            }

        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (version == pane.Version)
            {
                pane.Status = $"加载记录失败：{FailureText.Describe(ex)}";
                if (IsActive()) StatusText = pane.Status;
            }
        }
        finally
        {
            if (version == pane.Version) SetPaneLoading(pane, false);
        }
    }

    private async Task<List<FileItemViewModel>> ReadGridRangeAsync(long[] ids, int start, int end, CancellationToken ct)
    {
        var rows = new List<FileItemViewModel>(end - start);
        for (int i = start; i < end; i += PageSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = ids[i..Math.Min(end, i + PageSize)];
            var page = await _lifecycle!.ReadBrowseRowsByIdAsync(batch, ct);
            var byId = MapBrowseRows(page).ToDictionary(row => row.ObjectId);
            foreach (long id in batch)
                if (byId.TryGetValue(id, out var row)) rows.Add(row);
            await ApplyFavoriteStatesAsync(byId.Values.ToList(), ct);
        }
        return rows;
    }

    public async Task ReloadRootsAndFilesPublicAsync() => await ReloadRootsAndFilesAsync();

    public async Task ReloadFilterOptionsAsync()
    {
        if (_lifecycle is null || _metadata is null)
        {
            return;
        }

        IReadOnlyList<string> exts = await _lifecycle.GetDistinctExtensionsAsync();
        var extList = new ObservableCollection<string> { "全部格式" };
        foreach (string e in exts)
        {
            extList.Add(e);
        }
        string keepExt = SelectedExtensionFilter;
        _settingListScope = true;
        try
        {
            AvailableExtensions = extList;
            SelectedExtensionFilter = extList.Contains(keepExt) ? keepExt : "全部格式";
        }
        finally
        {
            _settingListScope = false;
        }

        IReadOnlyList<TagDto> allTags = await _metadata.GetAllTagsAsync();
        long? previousTagId = SelectedTagToAdd?.Id;
        AvailableTags = new ObservableCollection<TagDto>(allTags);
        SelectedTagToAdd = allTags.FirstOrDefault(tag => tag.Id == previousTagId) ?? allTags.FirstOrDefault();
    }

    public IReadOnlyList<FieldDefinitionDto> ResolveActiveTableFields()
    {
        if (GlobalFields.Count == 0)
        {
            return Array.Empty<FieldDefinitionDto>();
        }

        // Null means no preference has ever been saved; an empty list explicitly hides every custom column.
        if (_configuredTableFieldIds is not null)
        {
            var byId = GlobalFields.ToDictionary(f => f.Id);
            return _configuredTableFieldIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
        }

        return GlobalFields.Take(5).ToList();
    }

    private async Task LoadTableFieldCellsAsync(IReadOnlyList<FileItemViewModel> rows, RecordPaneState? pane = null, CancellationToken ct = default)
    {
        using var operation = _requests.TryStart();
        if (operation is null) return;
        pane ??= ActiveRecordPane;
        if (ct == default) ct = pane.Request?.Token ?? _projectLifetime.Token;
        long[] fields = ResolveActiveTableFields().Select(f => f.Id).ToArray();
        if (_metadata is null || rows.Count == 0 || pane.IsGridView || fields.Length == 0)
        {
            return;
        }

        long[] recordIds = rows.Where(r => r.IsPersistedRecord).Select(r => r.ObjectId).Distinct().ToArray();
        if (recordIds.Length == 0)
        {
            return;
        }

        var raw = new Dictionary<long, IReadOnlyDictionary<long, FieldValueDto>>();
        IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>> values;
        try
        {
            values = await Task.Run(() => _metadata.GetFormattedFieldValuesForObjectsAsync(recordIds, fields, ct, (id, data) => raw[id] = data), ct);
            if (ct.IsCancellationRequested || pane.IsGridView) return;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) StatusText = $"读取属性列失败：{FailureText.Describe(ex)}";
            return;
        }

        foreach (FileItemViewModel item in rows)
        {
            item.CellValues = raw.GetValueOrDefault(item.ObjectId);
            if (values.TryGetValue(item.ObjectId, out IReadOnlyDictionary<long, string>? map))
            {
                item.FieldCells.ApplyBatch(map);
            }
        }
    }

    public async Task RefreshAfterMetadataManagementAsync()
    {
        await ReloadTemplatesAsync(SelectedTemplate?.Id);
        await ReloadGlobalFieldsAndUnitsAsync();
        await ReloadFilterOptionsAsync();
        SyncMetadataFilters();
        await LoadFilesAsync(SelectedItem?.ObjectId);
        if (_selectionFrameTask is { } frame) await frame;
    }

    private async Task RefreshDeletedMetadataFiltersAsync()
    {
        if (SyncMetadataFilters()) await LoadFilesAsync(SelectedItem?.ObjectId);
    }

    private bool SyncMetadataFilters()
    {
        int count = ActiveTagFilters.Count + AppliedFieldFilters.Count;

        var tagsById = AvailableTags.ToDictionary(tag => tag.Id);
        for (int index = ActiveTagFilters.Count - 1; index >= 0; index--)
        {
            TagDto previous = ActiveTagFilters[index];
            if (!tagsById.TryGetValue(previous.Id, out TagDto? current)) ActiveTagFilters.RemoveAt(index);
            else if (current != previous) ActiveTagFilters[index] = current;
        }
        SetAvailableAppliedFieldFilters(AppliedFieldFilters);
        RebuildActiveFilterChips();
        return count != ActiveTagFilters.Count + AppliedFieldFilters.Count;
    }

    private async Task RefreshUnitSuggestionsOnlyAsync()
    {
        if (_metadata is null)
        {
            return;
        }

        IReadOnlyList<string> dbUnits = await _metadata.GetDistinctUnitsAsync();
        var merged = new HashSet<string>(dbUnits, StringComparer.Ordinal);
        var templates = await _metadata.GetTemplatesAsync();
        foreach (string? u in GlobalFields.Select(f => MetadataService.ParseDefaultUnit(f.FormatConfigJson))
                     .Concat(templates.SelectMany(t => t.FieldSpecs ?? []).Select(s => s.DefaultValue?.UnitText)))
        {
            if (!string.IsNullOrWhiteSpace(u)) merged.Add(u.Trim());
        }
        UnitSuggestions = new ObservableCollection<string>(merged.OrderBy(x => x, StringComparer.Ordinal));
    }

    private async Task ReloadGlobalFieldsAndUnitsAsync()
    {
        if (_metadata is null)
        {
            return;
        }

        IReadOnlyList<FieldDefinitionDto> defs = await _metadata.GetFieldDefinitionsAsync();
        long? prevFilterFieldId = SelectedFilterField?.Id;
        GlobalFields = new ObservableCollection<FieldDefinitionDto>(defs);
        FieldDefinitionDto? previous = defs.FirstOrDefault(f => f.Id == prevFilterFieldId);
        SelectedFilterField = previous ?? defs.FirstOrDefault();
        if (prevFilterFieldId is not null && previous is null) ClearFieldFilterDraft();
        TableColumnsChanged?.Invoke(ResolveActiveTableFields());

        await RefreshUnitSuggestionsOnlyAsync();
    }
}
