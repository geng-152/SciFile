using System.Collections.ObjectModel;
using SciFile.App.Presentation;
using SciFile.Core.Domain;

namespace SciFile.App.ViewModels;

public sealed partial class MainViewModel
{
    public ObservableCollection<FileItemViewModel> TableRows => ActiveRecordPane.TableRows;

    private bool CanLoadDetails(RecordPaneState pane) => !pane.IsGridView && CurrentProject is not null;

    private async Task LoadDetailsTreeAsync(RecordPaneState pane, BrowseNavigationState nav,
        IReadOnlyList<long> restoreIds, IReadOnlyList<long> rangeIds, long? restoreSelectedId, CancellationToken ct)
    {
        string query = nav.Query.Trim();
        bool autoExpand = query.Length > 0 || nav.Favorites || nav.Trash || nav.Missing ||
            nav.Filter.Extension is not null || nav.Filter.TagIds is { Count: > 0 } ||
            nav.Filter.FieldFilters is { Count: > 0 } || nav.Filter.FileStatus is not null ||
            nav.Filter.RelatedObjectId is not null || nav.Filter.CollectionId is not null ||
            nav.Filter.RecordStatus == RecordStatus.Archived || nav.Filter.LinkFilter != FileLinkFilterMode.All ||
            nav.Filter.DerivationFilter != DerivationFilterMode.All;
        string? root = CurrentProject?.RootPath;
        var toggled = autoExpand ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : new HashSet<string>(pane.ManualBranches, StringComparer.OrdinalIgnoreCase);
        var session = await Task.Run(async () =>
        {
            var keys = await _searchService!.ReadBrowseTreeKeysAsync(query, nav.Filter, ct);
            var tree = new DetailsTree(keys, root, ct);
            foreach (long id in restoreIds) tree.Reveal(id, autoExpand, toggled);
            return new DetailsSession(tree, autoExpand, toggled)
            {
                Index = new DetailsIndex(tree.GetVisibleRows(autoExpand, toggled, ct: ct))
            };
        }, ct);
        var (start, end) = DetailRange(session, rangeIds, 0, PageSize);
        var rows = await ReadDetailRowsAsync(pane, session, start, end, ct);
        ct.ThrowIfCancellationRequested();
        pane.OrderedIds = [];
        pane.Details = session;
        PublishDetailRange(pane, session, rows, start, end, restoreIds, restoreSelectedId);
    }

    private static (int Start, int End) DetailRange(DetailsSession session, IReadOnlyList<long> ids,
        int preferredStart, int length)
    {
        int start = Math.Clamp(preferredStart, 0, Math.Max(0, session.Entries.Count - 1));
        int end = Math.Min(start + length, session.Entries.Count);
        if (ids.Count == 0) return (start, end);
        int first = -1, last = -1;
        foreach (long id in ids)
        {
            int position = session.Index.Position(id);
            if (position < 0) continue;
            first = first < 0 ? position : Math.Min(first, position);
            last = Math.Max(last, position);
        }
        if (first >= 0 && (first < start || last >= end))
        {
            start = first / PageSize * PageSize;
            end = Math.Min(session.Entries.Count, Math.Max(start + length, (last / PageSize + 1) * PageSize));
        }
        return (start, end);
    }

    private async Task<List<FileItemViewModel>> ReadDetailRowsAsync(RecordPaneState pane, DetailsSession session, int start, int end, CancellationToken ct)
    {
        var entries = session.Entries.GetRange(start, end - start);
        long[] missing = entries.Where(entry => entry.Branch is null && !session.LoadedRecords.ContainsKey(entry.Id))
            .Select(entry => entry.Id).ToArray();
        foreach (long[] ids in missing.Chunk(PageSize))
        {
            var batch = await Task.Run(() => _lifecycle!.ReadBrowseRowsByIdAsync(ids, ct), ct);
            ct.ThrowIfCancellationRequested();
            var mapped = MapBrowseRows(batch);
            await ApplyFavoriteStatesAsync(mapped, ct);
            foreach (var row in mapped) session.LoadedRecords.Add(row.ObjectId, row);
            _ = LoadTableFieldCellsAsync(mapped, pane, ct);
        }
        var rows = new List<FileItemViewModel>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry.Branch is { } branch)
            {
                if (!session.LoadedFolders.TryGetValue(branch, out var folder))
                {
                    folder = new FileItemViewModel
                    {
                        DetailsBranch = branch, Name = branch.Label, StatusLabel = string.Empty, DetailsDepth = entry.Depth
                    };
                    session.LoadedFolders.Add(branch, folder);
                }
                folder.IsDetailsExpanded = DetailsTree.IsExpanded(branch, session.AutoExpand, session.Toggled);
                rows.Add(folder);
            }
            else if (session.LoadedRecords.TryGetValue(entry.Id, out var row))
            {
                row.DetailsDepth = entry.Depth;
                rows.Add(row);
            }
        }
        return rows;
    }

    private void PublishDetailRange(RecordPaneState pane, DetailsSession session, List<FileItemViewModel> rows,
        int start, int end, IReadOnlyList<long> restore, long? primary, bool selectFirst = true, int splice = -1, int removed = 0, int inserted = 0)
    {
        if (ReferenceEquals(pane, ActiveRecordPane) && (HasCellDraft || HasPendingDetailSave)) return;
        if (!session.AutoExpand) pane.ManualBranches = session.Toggled;
        session.MaxDepth = rows.Count == 0 ? 0 : rows.Max(r => r.DetailsDepth);
        if (pane.DetailsRows is not { } page ||
            !DetailsPagePatch.TryApply(page, rows, splice, removed, inserted)) pane.DetailsRows = new(rows);
        pane.Items = new(rows.Where(item => item.IsDetailsRecord));
        var visibleIds = pane.Items.Select(row => row.ObjectId).ToHashSet();
        pane.Selection = restore.Where(visibleIds.Contains).ToArray();
        pane.SelectedId = pane.Items.FirstOrDefault(row => row.ObjectId == primary)?.ObjectId ??
            pane.Selection.Select(id => (long?)id).FirstOrDefault() ??
            (selectFirst ? pane.Items.FirstOrDefault()?.ObjectId : null);
        pane.IsListEmpty = session.Tree.RecordCount == 0;
        UpdateDetailBoundaries(pane, session, start, end);
        PublishPane(pane);
    }

    private void UpdateDetailBoundaries(RecordPaneState pane, DetailsSession session, int start, int end)
    {
        session.Start = start;
        session.End = end;
        pane.HasPrevious = start > 0;
        pane.HasMore = end < session.Entries.Count;
        pane.ResultSummary = StatusTextBuilder.Browse(session.Tree.RecordCount, pane.Items.Count);
        if (!ReferenceEquals(pane, ActiveRecordPane)) return;
        HasPreviousItems = pane.HasPrevious;
        HasMoreItems = pane.HasMore;
        ResultSummary = pane.ResultSummary;
        OnPropertyChanged(nameof(CountStatus));
    }

    internal async Task ToggleDetailsBranchAsync(RecordPaneState pane, FileItemViewModel item)
    {
        using var operation = _requests.TryStart();
        if (operation is null) return;
        if (item.DetailsBranch is not { } branch || pane.Details is not { } session ||
            pane.Request is not { } request || pane.IsListLoading) return;
        var ct = request.Token;
        var selected = ReferenceEquals(pane, ActiveRecordPane)
            ? SelectedItems.Select(row => row.ObjectId).ToArray() : pane.Selection;
        long? primary = ReferenceEquals(pane, ActiveRecordPane) ? SelectedItem?.ObjectId : pane.SelectedId;
        SetPaneLoading(pane, true);
        int branchIndex = session.Index.Position(branch);
        if (branchIndex < 0) { SetPaneLoading(pane, false); return; }
        var next = new HashSet<string>(session.Toggled, StringComparer.OrdinalIgnoreCase);
        DetailsTree.Toggle(branch, next);
        bool changed = false;
        try
        {
            var root = session.Entries[branchIndex];
            var children = await Task.Run(() => session.Tree.GetVisibleRows(session.AutoExpand, next, root, ct), ct);
            ct.ThrowIfCancellationRequested();
            DetailsTree.Toggle(branch, session.Toggled);
            int before = session.Entries.Count;
            session.Index.ReplaceChildren(branchIndex, children);
            int removed = before - session.Entries.Count + children.Count;
            changed = true;
            int preferredStart = Math.Min(session.Start, Math.Max(0, branchIndex));
            var (start, end) = DetailRange(session, selected, preferredStart, Math.Max(PageSize, session.End - session.Start));
            var rows = await ReadDetailRowsAsync(pane, session, start, end, ct);
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(pane.Details, session)) return;
            PublishDetailRange(pane, session, rows, start, end, selected, primary, selectFirst: false,
                splice: start == session.Start ? branchIndex + 1 - start : -1, removed: removed, inserted: children.Count);
        }
        catch
        {
            if (changed)
            {
                DetailsTree.Toggle(branch, session.Toggled);
                session.Index.ReplaceChildren(branchIndex, session.Tree.GetVisibleRows(session.AutoExpand, session.Toggled,
                    session.Entries[branchIndex]));
            }
            throw;
        }
        finally
        {
            if (ReferenceEquals(pane.Request, request)) SetPaneLoading(pane, false);
        }
    }

    // 从链接跳到中间页后，上级目录可能远在多页之前。直接定位该页，避免加载中间的所有记录。
    internal async Task LoadDetailsParentPageAsync(RecordPaneState pane, int index)
    {
        using var operation = _requests.TryStart();
        if (operation is null) return;
        if (pane.Details is not { } session || pane.Request is not { } request || pane.IsListLoading ||
            index < 0 || index >= session.Start || session.Entries[index].Branch is null) return;
        var ct = request.Token;
        int start = index / PageSize * PageSize;
        int end = Math.Min(start + PageSize, session.Entries.Count);
        SetPaneLoading(pane, true);
        try
        {
            var rows = await ReadDetailRowsAsync(pane, session, start, end, ct);
            ct.ThrowIfCancellationRequested();
            if (ReferenceEquals(pane.Details, session))
                PublishDetailRange(pane, session, rows, start, end, [], null, selectFirst: false);
        }
        finally
        {
            if (ReferenceEquals(pane.Request, request)) SetPaneLoading(pane, false);
        }
    }

    private async Task ExtendDetailRangeAsync(RecordPaneState pane, DetailsSession session,
        bool previous, Action? onPrepend, CancellationTokenSource request)
    {
        int start = previous ? Math.Max(0, session.Start - PageSize) : session.End;
        int end = previous ? session.Start : Math.Min(session.End + PageSize, session.Entries.Count);
        CancellationToken ct = request.Token;
        SetPaneLoading(pane, true);
        try
        {
            var rows = await ReadDetailRowsAsync(pane, session, start, end, ct);
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(pane.Details, session) || pane.DetailsRows is not { } visual) return;
            var records = rows.Where(row => row.IsDetailsRecord).ToList();
            if (rows.Count != 0) session.MaxDepth = Math.Max(session.MaxDepth, rows.Max(r => r.DetailsDepth));
            if (previous) onPrepend?.Invoke();
            await AppendPageAsync(visual, rows, previous, ct);
            await AppendPageAsync(pane.Items, records, previous, ct);
            UpdateDetailBoundaries(pane, session, previous ? start : session.Start, previous ? session.End : end);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(pane.Request, request)) SetPaneLoading(pane, false);
        }
    }
}
