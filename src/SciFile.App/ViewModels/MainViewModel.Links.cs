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
using SciFile.Core.Projects;
using SciFile.Core.Scanning;
using SciFile.Core.Search;
using SciFile.Core.Services;


namespace SciFile.App.ViewModels;

public sealed partial class MainViewModel
{
    [RelayCommand]
    private async Task JumpToPeerAsync(FileLinkView? link)
    {
        if (link is null || _lifecycle is null)
        {
            return;
        }

        try
        {
            await NavigateToObjectByIdAsync(link.PeerObjectId, link.PeerGuid, link.PeerName);
        }
        catch (Exception ex)
        {
            StatusText = $"定位关联文件失败：{FailureText.Describe(ex)}";
        }
    }

    [RelayCommand]
    private async Task AcknowledgeLinkChangeAsync(FileLinkView? link)
    {
        if (_fileLinks is null || link is null || SelectedItem is not { IsPersistedRecord: true } item)
        {
            return;
        }

        await _fileLinks.AcknowledgeLinkChangeAsync(link.LinkId, item.ObjectId, link.PeerRevision);
        await LoadSelectedDetailAsync(item);
        StatusText = $"已核对「{link.PeerName}」";
    }

    internal event Action? RelationEdited;

    public async Task AddDerivationsAsync(
        FileItemViewModel current,
        IReadOnlyList<long> peerIds,
        bool peersAreUpstream)
    {
        if (_derivations is null || !current.IsPersistedRecord || peerIds.Count == 0)
        {
            return;
        }

        try
        {
            if (peersAreUpstream)
            {
                int added = await _derivations.BatchAddDerivationsAsync(peerIds, [current.ObjectId]);
                if (added > 0) RelationEdited?.Invoke();
                StatusText = $"已为“{current.Name}”添加 {added} 条来源";
            }
            else
            {
                int added = await _derivations.BatchAddDerivationsAsync([current.ObjectId], peerIds);
                if (added > 0) RelationEdited?.Invoke();
                StatusText = $"已为“{current.Name}”添加 {added} 条产出";
            }

            await LoadSelectedDetailAsync(current);
        }
        catch (Exception ex)
        {
            StatusText = $"无法添加来源或产出：{FailureText.Describe(ex)}";
            throw;
        }
    }

    public async Task AddFileLinksAsync(FileItemViewModel current, IReadOnlyList<long> peerIds)
    {
        if (_fileLinks is null || !current.IsPersistedRecord || peerIds.Count == 0)
        {
            return;
        }

        int added = await _fileLinks.AddFileLinksAsync(current.ObjectId, peerIds);
        if (added > 0) RelationEdited?.Invoke();
        await LoadSelectedDetailAsync(current);
        StatusText = added == 0
            ? "所选记录已有关联"
            : $"已为“{current.Name}”建立 {added} 条普通关联";
    }

    public async Task AddDroppedRelationsAsync(string? projectId, IReadOnlyList<RelationEndpoint> sources,
        RelationEndpoint target, RelationDropKind kind)
    {
        if (_fileLinks is null || projectId is null || CurrentProject?.Id != projectId ||
            IsReadOnly || IsProjectBusy || IsTrashView)
            throw new InvalidOperationException("当前项目不可编辑，无法建立关系。");

        int added = await _fileLinks.AddDroppedRelationsAsync(sources, target, kind, _projectLifetime.Token);
        if (added > 0) RelationEdited?.Invoke();
        if (added > 0)
        {
            bool IsAffected(BrowseFilter filter) => filter.RelatedObjectId is not null ||
                (kind == RelationDropKind.Ordinary && filter.LinkFilter != FileLinkFilterMode.All) ||
                (kind != RelationDropKind.Ordinary && filter.DerivationFilter != DerivationFilterMode.All);
            var active = ActiveRecordPane;
            var background = RecordPanes.Where(pane => !ReferenceEquals(pane, active) &&
                pane.Navigation is { Filter: { } filter } && IsAffected(filter))
                .Select(pane => LoadFilesAsync(pane.SelectedId, pane: pane)).ToArray();
            if (IsAffected(CurrentBrowseFilter()))
                await LoadFilesAsync(SelectedItem?.ObjectId);
            else if (SelectedItem is { } selected &&
                (selected.ObjectId == target.ObjectId || sources.Any(source => source.ObjectId == selected.ObjectId)))
                await LoadSelectedDetailAsync(selected);
            await Task.WhenAll(background);
        }

        StatusText = added == 0 ? "没有新增关系" : $"已新增 {added} 条关系";
    }

    [RelayCommand]
    private async Task JumpToDerivationPeerAsync(DerivationEdgeView? edge)
    {
        if (edge is null)
        {
            return;
        }

        await NavigateToObjectByIdAsync(edge.PeerObjectId, edge.PeerGuid, edge.PeerName);
    }

    private int _multiPendingDownstreamVersion;
    private PendingDownstreamSummary _multiPendingDownstreams = new(0, new Dictionary<long, long>());

    public int PendingDownstreamReviewCount => DownstreamDerivations.Count(edge => edge.IsDownstreamPendingReview);
    public bool HasPendingDownstreamReviews => PendingDownstreamReviewCount > 0;
    public string PendingDownstreamHeader => PendingDownstreamReviewCount > 0
        ? $"产出 · 待核对 {PendingDownstreamReviewCount} 项"
        : "产出";

    public int MultiPendingDownstreamCount => _multiPendingDownstreams.PendingEdgeCount;
    public bool HasMultiPendingDownstreams => !IsTrashView && HasMultipleSelection && MultiPendingDownstreamCount > 0;
    public string MultiAcknowledgeDownstreamsLabel => $"全部标为已核对 ({MultiPendingDownstreamCount})";

    private void NotifyDownstreamReviewSummaryChanged()
    {
        OnPropertyChanged(nameof(PendingDownstreamReviewCount));
        OnPropertyChanged(nameof(HasPendingDownstreamReviews));
        OnPropertyChanged(nameof(PendingDownstreamHeader));
    }

    private void NotifyMultiPendingDownstreamsChanged()
    {
        OnPropertyChanged(nameof(MultiPendingDownstreamCount));
        OnPropertyChanged(nameof(HasMultiPendingDownstreams));
        OnPropertyChanged(nameof(MultiAcknowledgeDownstreamsLabel));
    }

    private async Task RefreshMultiPendingDownstreamsAsync()
    {
        int version = Interlocked.Increment(ref _multiPendingDownstreamVersion);
        if (IsTrashView || !HasMultipleSelection || _derivations is null)
        {
            _multiPendingDownstreams = new(0, new Dictionary<long, long>());
            NotifyMultiPendingDownstreamsChanged();
            return;
        }

        long[] sourceIds = ActiveSelection
            .Where(item => item.IsPersistedRecord && item.IsPhysicalFile)
            .Select(item => item.ObjectId)
            .Distinct()
            .ToArray();
        if (sourceIds.Length == 0)
        {
            _multiPendingDownstreams = new(0, new Dictionary<long, long>());
            NotifyMultiPendingDownstreamsChanged();
            return;
        }

        try
        {
            PendingDownstreamSummary summary = await _derivations
                .GetPendingDownstreamsBySourcesAsync(sourceIds, _projectLifetime.Token);
            if (version != _multiPendingDownstreamVersion || _projectLifetime.IsCancellationRequested) return;
            _multiPendingDownstreams = summary;
            NotifyMultiPendingDownstreamsChanged();
        }
        catch (OperationCanceledException) when (_projectLifetime.IsCancellationRequested) { }
    }

    [RelayCommand]
    private async Task AcknowledgeAllDownstreamsForSelectedAsync()
    {
        if (IsReadOnly || _derivations is null || SelectedItem is not { IsPersistedRecord: true } item) return;
        DerivationEdgeView[] pending = DownstreamDerivations.Where(edge => edge.IsDownstreamPendingReview).ToArray();
        if (pending.Length == 0) return;

        long observedRevision = pending.Max(edge => edge.SourceFileRevision);
        int acknowledged = await _derivations.AcknowledgeBySourcesAsync(
            new Dictionary<long, long> { [item.ObjectId] = observedRevision },
            _projectLifetime.Token);
        await LoadSelectedDetailAsync(item);
        await RefreshMultiPendingDownstreamsAsync();
        StatusText = acknowledged > 0
            ? $"已将「{item.Name}」的 {acknowledged} 条直接产出标为已核对"
            : "这条记录没有需要核对的产出";
    }

    [RelayCommand]
    private async Task AcknowledgeMultiDownstreamsAsync()
    {
        if (IsReadOnly || _derivations is null) return;
        IReadOnlyDictionary<long, long> observed = _multiPendingDownstreams.ObservedSourceRevisions;
        if (observed.Count == 0) return;

        int acknowledged = await _derivations.AcknowledgeBySourcesAsync(observed, _projectLifetime.Token);
        if (SelectedItem is { IsPersistedRecord: true } item)
        {
            await LoadSelectedDetailAsync(item);
        }
        await RefreshMultiPendingDownstreamsAsync();
        StatusText = acknowledged > 0
            ? $"已将选中来源的 {acknowledged} 条直接产出标为已核对"
            : "所选记录没有需要核对的产出";
    }

    [RelayCommand]
    private async Task AcknowledgeDerivationChangeAsync(DerivationEdgeView? edge)
    {
        if (IsReadOnly) return;
        if (_derivations is null || edge is null || !edge.HasUnreviewedSourceChange || SelectedItem is not { IsPersistedRecord: true } item)
        {
            return;
        }

        await _derivations.AcknowledgeSourceChangeAsync(edge.DerivationId, edge.PeerFileRevision);
        await LoadSelectedDetailAsync(item);
        StatusText = $"已核对来源「{edge.PeerName}」";
    }

    [RelayCommand]
    private async Task RemoveDerivationAsync(DerivationEdgeView? edge)
    {
        if (IsReadOnly) return;
        if (_derivations is null || edge is null || SelectedItem is not { IsPersistedRecord: true } item)
        {
            return;
        }

        await _derivations.RemoveDerivationAsync(edge.DerivationId);
        RelationEdited?.Invoke();
        await LoadSelectedDetailAsync(item);
        StatusText = $"已解除来源与产出关系：{edge.PeerName}";
    }

    [RelayCommand]
    private async Task JumpToReverseRefAsync(ReverseReferenceView? rev)
    {
        if (rev is null || _lifecycle is null)
        {
            return;
        }

        await NavigateToObjectByIdAsync(rev.SourceObjectId, rev.SourceGuid, rev.SourceName);
    }

    [RelayCommand]
    private async Task JumpToObjectRefTargetAsync(ObjectRefTargetDto? target)
    {
        if (target is null || _lifecycle is null)
        {
            return;
        }

        await NavigateToObjectByIdAsync(target.ObjectId, target.Guid, target.DisplayName);
    }

    public Task NavigateToObjectByIdAsync(long objectId, string? expectedGuid = null, string? label = null)
        => TryNavigateToObjectAsync(objectId, expectedGuid, label);

    internal async Task<bool> TryNavigateToObjectAsync(long objectId, string? expectedGuid, string? label)
    {
        if (_lifecycle is null)
        {
            return false;
        }

        // Microsoft.Data.Sqlite executes its async queries synchronously. Keep navigation reads off the dispatcher.
        BrowseRow? target = (await Task.Run(() => _lifecycle.BrowsePageAsync(new BrowseFilter(IncludeArchived: true),
            limit: 1, objectId: objectId, cancellationToken: _projectLifetime.Token))).Rows.SingleOrDefault();
        if (target is null || (expectedGuid is not null && target.Guid != expectedGuid))
        {
            StatusText = $"无法找到关联记录“{label ?? $"#{objectId}"}”：可能已移入回收站或被永久删除。";
            return false;
        }

        if (!await TryLeaveDetailAsync()) return false;
        RememberNavigation();
        FileItemViewModel? found = Items.FirstOrDefault(row => row.ObjectId == target.ObjectId && row.Guid == target.Guid);
        if (found is not null)
        {
            SelectedItem = found;
            FileNavigationRequested?.Invoke(found);
        }
        else
        {
            SetListScope(null, clearSearch: true);
            _settingListScope = true;
            try
            {
                SelectedRecordStatusFilter = RecordStatusFilterOptions.First(o => Equals(o.Value, "active_and_archived"));
                SelectedObjectKindFilter = ObjectKindFilterOptions[0]; SelectedExtensionFilter = "全部格式";
                SelectedFileStatusFilter = FileStatusFilterOptions[0]; SelectedLinkFilter = LinkFilterOptions[0]; SelectedDerivationFilter = DerivationFilterOptions[0];
                ActiveTagFilters.Clear(); ClearFieldFilterCore(); FilterRelatedObjectId = null; FilterRelatedObjectLabel = string.Empty;
                OnPropertyChanged(nameof(HasRelatedObjectFilter));
            }
            finally { _settingListScope = false; }
            RebuildActiveFilterChips();
            SelectedItems.Clear();
            await LoadFilesAsync(target.ObjectId, linkedRow: target);
        }

        RememberNavigation();
        StatusText = $"已定位到：{target.Name}";
        return true;
    }

    [RelayCommand]
    private async Task FilterBySelectedRelatedAsync()
    {
        if (SelectedItem is not { IsPersistedRecord: true } item)
        {
            return;
        }

        FilterRelatedObjectId = item.ObjectId;
        FilterRelatedObjectLabel = item.Name;
        OnPropertyChanged(nameof(HasRelatedObjectFilter));
        SetListScope(null, clearSearch: false);
        await LoadFilesAsync(item.ObjectId);
        StatusText = $"已筛选与“{item.Name}”相关联的所有条目";
    }

    [RelayCommand]
    private async Task ClearRelatedObjectFilterAsync()
    {
        FilterRelatedObjectId = null;
        FilterRelatedObjectLabel = string.Empty;
        OnPropertyChanged(nameof(HasRelatedObjectFilter));
        await LoadFilesAsync(SelectedItem?.ObjectId);
    }

    public bool CanEditObjectRef(FileItemViewModel item, EditableFieldViewModel editor) =>
        ReferenceEquals(_activeDetailItem, item) && ReferenceEquals(SelectedItem, item) &&
        editor.IsObjectRef && FieldEditors.Contains(editor);

    public async Task ApplyObjectRefSelectionAsync(FileItemViewModel item, EditableFieldViewModel editor, IReadOnlyList<ObjectRefTargetDto> chosen)
    {
        if (!await FlushPendingDetailSaveAsync()) return;
        if (!CanEditObjectRef(item, editor))
        {
            StatusText = "当前记录已切换或刷新，请重新打开引用选择窗口。";
            return;
        }

        editor.ReplaceObjectRefs(chosen);
        ScheduleDetailAutoSave(immediate: true);
        await FlushPendingDetailSaveAsync();
    }

    public async Task CreateEntityAndSelectAsync(ObjectKind kind, string title, string code, string summary)
    {
        if (_entities is null)
        {
            return;
        }

        EntitySummaryDto created;
        _suppressEntityCreatedReload = true;
        try
        {
            created = await _entities.CreateEntityAsync(kind, title, code, summary);
        }
        catch (ProjectReadOnlyException ex)
        {
            StatusText = FailureText.Describe(ex);
            return;
        }
        finally
        {
            _suppressEntityCreatedReload = false;
        }
        SetListScope(null, clearSearch: true);
        if (SelectedObjectKindFilter?.Value is ObjectKind selectedKind && selectedKind != created.Kind)
        {
            _settingListScope = true;
            try { SelectedObjectKindFilter = ObjectKindFilterOptions[0]; }
            finally { _settingListScope = false; }
        }
        await LoadFilesAsync(created.ObjectId);
        StatusText = $"已创建{ObjectKindHelper.ToDisplayLabel(created.Kind)}：{created.Title}";
    }

    public async Task UpdateSelectedEntityAsync(EntitySummaryDto expected, string title, string code, string summary)
    {
        if (_entities is null || SelectedItem is not { IsVirtualEntity: true } item)
        {
            return;
        }

        if (!await FlushPendingDetailSaveAsync() || item.Guid != expected.Guid)
            throw new InvalidOperationException("请先保存当前记录。");
        while (true)
        {
            try
            {
                await _entities.UpdateEntityAsync(item.ObjectId, title, code, summary, expected: expected);
                break;
            }
            catch (MetadataConflictException conflict)
            {
                summary = Workflows.EditResolution.ResolveNote(conflict, summary);
                expected = expected with { Summary = conflict.Current.Summary };
            }
        }
        await LoadFilesAsync(item.ObjectId);
        StatusText = $"已更新记录：{title}";
    }

    [RelayCommand]
    private async Task RemoveLinkAsync(FileLinkView? link)
    {
        if (IsReadOnly) return;
        if (_fileLinks is null || link is null)
        {
            return;
        }

        await _fileLinks.RemoveFileLinkAsync(link.LinkId);
        RelationEdited?.Invoke();
        await LoadSelectedDetailAsync(SelectedItem);
    }

    public async Task ReloadCollectionsAsync()
    {
        if (_collections is null)
        {
            return;
        }

        // 归档只读时不能顺手创建收藏集合；已有收藏照常显示，没有就保持空。
        if (!IsReadOnly)
        {
            _favoriteCollectionId ??= await _collections.EnsureFavoriteCollectionAsync();
        }

        IReadOnlyList<CollectionDto> all = await _collections.GetCollectionsAsync();
        _favoriteCollectionId ??= all.FirstOrDefault(c => c.Kind == CollectionKind.Favorite)?.Id;
        long? prevId = SelectedCollection?.Id;

        _settingListScope = true;
        try
        {
            UserCollections = new ObservableCollection<CollectionDto>(all.Where(c => c.Kind != CollectionKind.Favorite));
            if (prevId is long pid)
            {
                SelectedCollection = UserCollections.FirstOrDefault(c => c.Id == pid);
            }
        }
        finally
        {
            _settingListScope = false;
        }
    }

    [RelayCommand]
    private async Task ToggleFavoriteSelectedAsync()
    {
        if (IsReadOnly) return;
        if (_collections is null)
        {
            return;
        }

        List<FileItemViewModel> targets = GetTargetSelection();
        if (targets.Count == 0)
        {
            return;
        }

        IReadOnlyList<long> targetIds = [];
        bool added = await _collections.ToggleFavoriteAsync(targets.Select(t => t.ObjectId).ToArray(),
            onChanged: ids => targetIds = ids);
        foreach (FileItemViewModel target in targets)
        {
            target.IsFavorite = added;
        }

        if (_undo is not null)
        {
            long favId = _favoriteCollectionId ??= await _collections.EnsureFavoriteCollectionAsync();
            _undo.PushEntry(new SessionUndoEntry(
                added ? $"收藏 {targetIds.Count} 项" : $"取消收藏 {targetIds.Count} 项",
                CollectionDelta: added
                    ? new CollectionMembershipDelta(favId, targetIds, Array.Empty<long>())
                    : new CollectionMembershipDelta(favId, Array.Empty<long>(), targetIds),
                IsMetadataEdit: false));
            NotifyUndoStateChanged();
        }
        await ReloadCollectionsAsync();
        await LoadSelectedDetailAsync(SelectedItem);
        if (IsFavoritesView && !added)
        {
            await LoadFilesAsync();
        }
        StatusText = added ? $"已收藏 {targets.Count} 项" : $"已取消收藏 {targets.Count} 项";
    }

    /// <summary>网格/表格星标：切换单条记录的收藏成员关系，同步星标、撤销条目与收藏视图。</summary>
    [RelayCommand]
    private async Task ToggleFavoriteAsync(FileItemViewModel? item)
    {
        if (IsReadOnly) return;
        if (_collections is null || item is not { IsPersistedRecord: true })
        {
            return;
        }

        bool added = await _collections.ToggleFavoriteAsync([item.ObjectId]);
        item.IsFavorite = added;
        if (_undo is not null)
        {
            long favId = _favoriteCollectionId ??= await _collections.EnsureFavoriteCollectionAsync();
            _undo.PushEntry(new SessionUndoEntry(
                added ? $"加入收藏：{item.Name}" : $"移出收藏：{item.Name}",
                CollectionDelta: added
                    ? new CollectionMembershipDelta(favId, [item.ObjectId], [])
                    : new CollectionMembershipDelta(favId, [], [item.ObjectId]),
                IsMetadataEdit: false));
            NotifyUndoStateChanged();
        }

        await ReloadCollectionsAsync();
        if (ReferenceEquals(item, SelectedItem))
        {
            await LoadSelectedDetailAsync(item);
        }

        if (IsFavoritesView && !added)
        {
            await LoadFilesAsync();
        }

        StatusText = added ? $"已加入收藏夹：{item.Name}" : $"已移出收藏夹：{item.Name}";
    }

    public async Task AddSelectionToCollectionAsync(long collectionId)
    {
        if (_collections is null)
        {
            return;
        }

        List<FileItemViewModel> targets = GetTargetSelection();
        if (targets.Count == 0)
        {
            return;
        }

        IReadOnlyList<long> targetIds = [];
        await _collections.AddObjectsToCollectionAsync(collectionId, targets.Select(t => t.ObjectId).ToArray(),
            onChanged: ids => targetIds = ids);
        if (_undo is not null && targetIds.Count > 0)
        {
            _undo.PushEntry(new SessionUndoEntry(
                $"加入集合 {targetIds.Count} 项",
                CollectionDelta: new CollectionMembershipDelta(collectionId, targetIds, Array.Empty<long>()),
                IsMetadataEdit: false));
            NotifyUndoStateChanged();
        }
        await ReloadCollectionsAsync();
        await LoadSelectedDetailAsync(SelectedItem);
        StatusText = $"已将 {targets.Count} 条记录加入集合/工作区";
    }

    [RelayCommand]
    private async Task RemoveSelectedFromActiveCollectionAsync()
    {
        if (_collections is null)
        {
            return;
        }

        long? activeColId = IsFavoritesView ? (_favoriteCollectionId ??= await _collections.EnsureFavoriteCollectionAsync()) : SelectedCollection?.Id;
        if (activeColId is not long cid)
        {
            StatusText = "当前不在收藏夹或集合/工作区视图下";
            return;
        }

        List<FileItemViewModel> targets = GetTargetSelection();
        if (targets.Count == 0)
        {
            return;
        }

        IReadOnlyList<long> removed = [];
        await _collections.RemoveObjectsFromCollectionAsync(cid, targets.Select(t => t.ObjectId).ToArray(),
            onChanged: ids => removed = ids);
        if (_undo is not null && removed.Count > 0)
        {
            _undo.PushEntry(new SessionUndoEntry(
                $"移出集合 {removed.Count} 项",
                CollectionDelta: new CollectionMembershipDelta(cid, Array.Empty<long>(), removed),
                IsMetadataEdit: false));
            NotifyUndoStateChanged();
        }
        await ReloadCollectionsAsync();
        await LoadFilesAsync();
        StatusText = $"已从集合移出 {targets.Count} 条记录";
    }

    [RelayCommand]
    private async Task RemoveCollectionMembershipAsync(CollectionDto? collection)
    {
        if (_collections is null || collection is null || SelectedItem is not { IsPersistedRecord: true } item)
        {
            return;
        }

        await _collections.RemoveObjectsFromCollectionAsync(collection.Id, [item.ObjectId]);
        await ReloadCollectionsAsync();
        await LoadSelectedDetailAsync(item);
        if ((IsFavoritesView && collection.Kind == CollectionKind.Favorite) || SelectedCollection?.Id == collection.Id)
        {
            await LoadFilesAsync();
        }
        StatusText = $"已移出“{collection.Name}”";
    }

    public async Task<long?> CreateCollectionAsync(CollectionKind kind, string name, long? parentId = null, bool addSelected = false)
    {
        if (_collections is null)
        {
            return null;
        }

        long newId = await _collections.CreateCollectionAsync(kind, name, parentId);
        if (addSelected)
        {
            List<FileItemViewModel> targets = GetTargetSelection();
            if (targets.Count > 0)
            {
                await _collections.AddObjectsToCollectionAsync(newId, targets.Select(t => t.ObjectId).ToArray());
            }
        }
        await ReloadCollectionsAsync();
        await LoadSelectedDetailAsync(SelectedItem);
        StatusText = $"已创建{(kind == CollectionKind.Workspace ? "临时工作区" : "手动集合")}：{name}";
        return newId;
    }

    public async Task ClearSelectedCollectionAsync(CollectionDto? col)
    {
        if (IsReadOnly) return;
        CollectionDto? target = col ?? SelectedCollection;
        if (_collections is null || target is null)
        {
            return;
        }

        await _collections.ClearCollectionMembersAsync(target.Id);
        await ReloadCollectionsAsync();
        if (SelectedCollection?.Id == target.Id || (IsFavoritesView && target.Kind == CollectionKind.Favorite))
        {
            await LoadFilesAsync();
        }
        StatusText = $"已清空“{target.Name}”成员引用";
    }

    public async Task DeleteSelectedCollectionAsync(CollectionDto? col)
    {
        if (IsReadOnly) return;
        CollectionDto? target = col ?? SelectedCollection;
        if (_collections is null || target is null)
        {
            return;
        }

        bool wasSelected = SelectedCollection?.Id == target.Id;
        await _collections.DeleteCollectionAsync(target.Id);
        await ReloadCollectionsAsync();
        if (wasSelected)
        {
            SetListScope(null);
            await LoadFilesAsync();
        }
        StatusText = $"已删除集合/工作区：{target.Name}";
    }

    private void InvalidateViewportCover(FileItemViewModel item, bool manual)
    {
        foreach (var match in RecordPanes.SelectMany(p => p.Items).Where(i => i.Guid == item.Guid).Append(item).Distinct())
        {
            _previewWorkflow.CancelViewportThumbnail(match);
            match.HasNoThumbnailSource = false;
            match.HasManualCover = manual;
            match.Thumbnail = null;
        }
        ThumbnailViewportRefreshRequested?.Invoke();
    }

    public async Task SetManualCoverForSelectedAsync(string imagePath)
    {
        if (IsReadOnly) return;
        if (_covers is null || SelectedItem is not { IsPersistedRecord: true } item)
        {
            return;
        }

        await ChangeCoverAsync(item, imagePath);
    }

    /// <summary>清除当前记录的手工封面，恢复文件自动预览；没有封面时只更新状态文案。</summary>
    public async Task ClearManualCoverForSelectedAsync()
    {
        if (IsReadOnly) return;
        if (_covers is null || SelectedItem is not { IsPersistedRecord: true } item)
        {
            return;
        }

        await ChangeCoverAsync(item, null);
    }

    private async Task ChangeCoverAsync(FileItemViewModel item, string? path)
    {
        using var operation = _requests.TryStart();
        if (operation is null || _covers is null) return;
        using var busy = TrackProjectImport();
        var ct = _projectLifetime.Token;
        bool committed = false;
        try
        {
            bool removed = false;
            if (path is null) removed = await _covers.ClearManualCoverAsync(item.ObjectId, ct);
            else await _covers.SetManualCoverAsync(item.ObjectId, path, ct, CoverImage.Validate);
            committed = true;
            if (ct.IsCancellationRequested) return;
            InvalidateViewportCover(item, path is not null);
            if (SelectedItem?.ObjectId == item.ObjectId) await LoadSelectedPreviewAsync(SelectedItem);
            ThumbnailViewportRefreshRequested?.Invoke();
            StatusText = path is not null ? $"已自定义封面：{item.Name}" :
                removed ? $"已清除自定义封面：{item.Name}" : $"当前记录没有自定义封面：{item.Name}";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            StatusText = committed ? $"封面已保存，预览刷新失败。{FailureText.Describe(ex)}" :
                $"封面未更改，请检查图片和访问权限后重试。{FailureText.Describe(ex)}";
        }
    }

    /// <summary>右键菜单打开前补查封面状态，保证「删除手工封面」只在确有封面时出现。</summary>
    internal async Task RefreshManualCoverStateAsync(FileItemViewModel? item)
    {
        if (_covers is null || item is not { IsPersistedRecord: true })
        {
            return;
        }

        try
        {
            (string Path, long UpdatedAt)? info = await _covers.GetCoverInfoAsync(item.ObjectId);
            item.HasManualCover = info is not null;
        }
        catch
        {
            // 封面查询失败只影响菜单项可见性，不影响记录状态。
        }
    }

}
