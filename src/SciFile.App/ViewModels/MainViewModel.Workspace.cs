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
    public async Task AddDirectoryRootAndScanAsync(string dirPath, bool includeSubdirs = true)
    {
        if (IsReadOnly)
        {
            throw new ProjectReadOnlyException("项目已归档，当前只能查看；取消归档后才能修改扫描范围。");
        }

        using var importing = TrackProjectImport();
        if (_lifecycle is null || _scanner is null)
        {
            return;
        }

        await _lifecycle.AddDirectoryRootAsync(dirPath, includeSubdirs);
        await ReloadRootsAndFilesAsync();

        ScanRootRow? added = ScanRoots.FirstOrDefault(row => string.Equals(
            row.FullPath.TrimEnd('\\', '/'),
            dirPath.TrimEnd('\\', '/'),
            StringComparison.OrdinalIgnoreCase));
        if (added is not null)
        {
            _settingListScope = true;
            try
            {
                SelectedRoot = added;
            }
            finally
            {
                _settingListScope = false;
            }
        }

        var progress = new Progress<ScanProgressReport>(p =>
            StatusText = $"首次扫描中 · 已扫 {p.ScannedFiles:N0} 项 · 新增 {p.AddedCount}");
        StatusText = $"正在首次扫描：{dirPath} ...";
        RefreshSummary summary = await _scanner.RefreshDirectoryAsync(dirPath, includeSubdirs, highPriority: false, progress: progress, cancellationToken: _projectLifetime.Token);
        await LoadFilesAsync();
        await ReloadFilterOptionsAsync();
        StatusText = FormatRefreshSummary(summary);
    }

    public async Task HandleManualAddFileAsync(string filePath, Func<string, int> promptTrashedConflict)
    {
        using var importing = TrackProjectImport();
        if (_lifecycle is null)
        {
            return;
        }

        (ManualAddConflict conflict, long? existingId) = await _lifecycle.CheckManualAddFileAsync(filePath);
        if (conflict == ManualAddConflict.AlreadyActive)
        {
            await LoadFilesAsync(existingId);
            StatusText = "文件已在项目中，已找到对应记录";
            return;
        }

        if (conflict == ManualAddConflict.OccupiedByTrashed && existingId is not null)
        {
            int choice = promptTrashedConflict(filePath);
            if (choice == 1)
            {
                await _lifecycle.RestoreFromTrashAsync(existingId.Value);
                await LoadFilesAsync(existingId);
                StatusText = "已还原记录";
            }
            else if (choice == 2)
            {
                await _lifecycle.AddSingleFileAsync(filePath, deleteExistingTrashed: true);
                await LoadFilesAsync();
                StatusText = "已删除回收站中的旧记录，并为文件新建记录";
            }
            return;
        }

        await _lifecycle.AddSingleFileAsync(filePath);
        await LoadFilesAsync();
        StatusText = $"已添加文件：{Path.GetFileName(filePath)}";
    }

    [RelayCommand]
    private async Task MoveSelectedToTrashAsync()
    {
        List<FileItemViewModel> targets = GetTargetSelection();
        if (_lifecycle is null || targets.Count == 0)
        {
            return;
        }

        foreach (FileItemViewModel item in targets)
        {
            await _lifecycle.MoveToTrashAsync(item.ObjectId);
        }
        await ReloadCurrentListPreservingSearchAsync(null);
        StatusText = targets.Count == 1 ? $"记录「{targets[0].Name}」已移入回收站，原文件不受影响" : $"已将 {targets.Count} 条记录移入回收站，原文件不受影响";
    }

    [RelayCommand]
    private async Task RestoreSelectedAsync()
    {
        List<FileItemViewModel> targets = GetTargetSelection();
        if (_lifecycle is null || targets.Count == 0)
        {
            return;
        }

        foreach (FileItemViewModel item in targets)
        {
            await _lifecycle.RestoreFromTrashAsync(item.ObjectId);
        }
        await LoadFilesAsync();
        StatusText = targets.Count == 1 ? $"已还原记录：{targets[0].Name}" : $"已还原 {targets.Count} 条记录";
    }

    [RelayCommand]
    private async Task ArchiveSelectedAsync()
    {
        List<FileItemViewModel> targets = GetTargetSelection();
        if (_lifecycle is null || targets.Count == 0)
        {
            return;
        }

        foreach (FileItemViewModel item in targets)
        {
            await _lifecycle.ArchiveAsync(item.ObjectId);
        }
        await ReloadCurrentListPreservingSearchAsync(null);
        StatusText = targets.Count == 1 ? $"已归档：{targets[0].Name}" : $"已归档 {targets.Count} 条记录";
    }

    [RelayCommand]
    private async Task UnarchiveSelectedAsync()
    {
        List<FileItemViewModel> targets = GetTargetSelection();
        if (_lifecycle is null || targets.Count == 0)
        {
            return;
        }

        foreach (FileItemViewModel item in targets)
        {
            await _lifecycle.UnarchiveAsync(item.ObjectId);
        }
        await ReloadCurrentListPreservingSearchAsync(SelectedItem?.ObjectId);
        StatusText = targets.Count == 1 ? $"已取消归档：{targets[0].Name}" : $"已取消归档 {targets.Count} 条记录";
    }

    [RelayCommand]
    private async Task AcknowledgeFileChangedAsync()
    {
        List<FileItemViewModel> targets = GetTargetSelection().Where(item => item.IsPhysicalFile && item.FileStatus == FileAccessStatus.Changed).ToList();
        if (_lifecycle is null || targets.Count == 0)
        {
            return;
        }

        foreach (FileItemViewModel item in targets)
        {
            await _lifecycle.AcknowledgeFileChangedAsync(item.ObjectId);
        }
        await ReloadCurrentListPreservingSearchAsync(SelectedItem?.ObjectId);
        StatusText = targets.Count == 1 ? $"已标记为已查看：{targets[0].Name}" : $"已将 {targets.Count} 个文件标记为已查看";
    }

    public async Task PermanentDeleteSelectedAsync(
        Func<IReadOnlyList<FileItemViewModel>, AffectedRelationsPreview, bool?> confirm)
    {
        if (_lifecycle is null || !IsTrashView || IsReadOnly)
        {
            return;
        }

        List<FileItemViewModel> targets = GetTargetSelection();
        if (targets.Count == 0 || targets.Any(item => item.RecordStatus != RecordStatus.Trashed))
        {
            return;
        }

        long[] ids = targets.Select(item => item.ObjectId).ToArray();
        try
        {
            AffectedRelationsPreview preview = _entities is not null
                ? await _entities.PreviewPermanentDeleteRelationsAsync(ids)
                : new AffectedRelationsPreview(await _lifecycle.CountAffectedLinksAsync(ids), 0, 0, 0);
            if (confirm(targets, preview) is not bool addIgnoreRule)
            {
                return;
            }

            if (_entities is not null)
            {
                await _entities.PermanentDeleteTrashedObjectsAsync(ids, addIgnoreRule, preview);
            }
            else
            {
                await _lifecycle.PermanentDeleteAsync(ids, addIgnoreRule, preview.FileLinkCount);
            }
            await LoadFilesAsync();
            StatusText = addIgnoreRule
                ? $"已永久删除 {ids.Length} 条记录，原文件保留并已设为忽略"
                : $"已永久删除 {ids.Length} 条记录及相关信息，原文件不受影响";
        }
        catch (Exception ex)
        {
            StatusText = $"永久删除失败：{FailureText.Describe(ex)}";
        }
    }

    public async Task<RelocationPreview?> PreviewRelocationForSelectedAsync(string targetPath)
    {
        if (_lifecycle is null || SelectedItem is not { IsPhysicalFile: true } item)
        {
            return null;
        }

        if (CurrentProject is null) return null;
        return await _lifecycle.PreviewRelocationAsync(item.ObjectId, targetPath, CurrentProject.RootPath);
    }

    public async Task ApplyRelocationForSelectedAsync(RelocationPreview preview)
    {
        if (_lifecycle is null || CurrentProject is null || SelectedItem?.ObjectId != preview.MissingObjectId) return;
        long keepId = preview.MissingObjectId;
        await _lifecycle.ApplyRelocationAsync(preview, CurrentProject.RootPath);
        await LoadFilesAsync(keepId);
        StatusText = $"已更新文件位置，原有整理信息已保留";
    }

    internal void BindEditingSessions(EditingSessionTracker tracker)
    {
        _editingSessions = tracker;
        NotifyEditingSessionChanged();
    }

    private IEnumerable<long> SelectedPhysicalFileIdsForEditing => ActiveSelection
        .Where(i => i.IsPhysicalFile && !i.IsArchived && !i.IsIdentityChanged &&
            i.FileStatus is FileAccessStatus.Accessible or FileAccessStatus.Changed)
        .Select(i => i.ObjectId)
        .Distinct();

    public bool CanUseEditingSession =>
        !IsTrashView &&
        IsEditable &&
        SelectedItem is { IsPhysicalFile: true, IsArchived: false, IsIdentityChanged: false,
            FileStatus: FileAccessStatus.Accessible or FileAccessStatus.Changed };

    public bool HasSelectedPhysicalFilesForEditingSession =>
        !IsTrashView &&
        IsEditable &&
        SelectedPhysicalFileIdsForEditing.Any();

    public bool IsSelectedEditingSessionActive
    {
        get => SelectedItem is { IsPhysicalFile: true } item && _editingSessions?.IsActive(item.ObjectId) == true;
        set
        {
            if (_editingSessions is null || SelectedItem is not { IsPhysicalFile: true, IsArchived: false } item) return;
            if (value)
            {
                if (!CanUseEditingSession) return;
                _editingSessions.Enable([item.ObjectId]);
                StatusText = $"连续保存「{item.Name}」时将自动保留原记录。每次更新后 30 分钟内有效。";
            }
            else
            {
                _editingSessions.Disable([item.ObjectId]);
                StatusText = $"已关闭「{item.Name}」的自动保留原记录功能。";
            }
            NotifyEditingSessionChanged();
        }
    }

    public bool IsMultiEditingSessionActive
    {
        get
        {
            if (_editingSessions is null) return false;
            long[] ids = SelectedPhysicalFileIdsForEditing.ToArray();
            return ids.Length > 0 && _editingSessions.CountActive(ids) == ids.Length;
        }
        set
        {
            if (_editingSessions is null) return;
            long[] ids = SelectedPhysicalFileIdsForEditing.ToArray();
            if (ids.Length == 0) return;
            if (value)
            {
                if (!IsEditable) return;
                _editingSessions.Enable(ids);
                StatusText = $"连续保存这 {ids.Length} 个文件时将自动保留原记录。每次更新后 30 分钟内有效。";
            }
            else
            {
                _editingSessions.Disable(ids);
                StatusText = $"已为 {ids.Length} 个文件关闭自动保留原记录功能。";
            }
            NotifyEditingSessionChanged();
        }
    }

    private void NotifyEditingSessionChanged()
    {
        OnPropertyChanged(nameof(CanUseEditingSession));
        OnPropertyChanged(nameof(HasSelectedPhysicalFilesForEditingSession));
        OnPropertyChanged(nameof(IsSelectedEditingSessionActive));
        OnPropertyChanged(nameof(IsMultiEditingSessionActive));
    }

    [RelayCommand]
    private async Task KeepReplacementRecordAsync()
    {
        if (IsReadOnly || _lifecycle is null || SelectedItem is not { IsPhysicalFile: true } item) return;
        try
        {
            int resolved = await _lifecycle.ResolveIdentityChangedAsOriginalBatchAsync([item.ObjectId],
                expectedRevisions: new Dictionary<long, long> { [item.ObjectId] = item.Revision });
            await RefreshRecordPanesAsync();
            await LoadSelectedDetailAsync(SelectedItem);
            NotifySelectionChanged();
            StatusText = resolved == 1 ? "已保留原记录及全部整理信息。" : "文件已变化或无法读取，请刷新后重新核对。";
        }
        catch (Exception ex)
        {
            StatusText = $"处理疑似替换失败：{FailureText.Describe(ex)}";
        }
    }

    [RelayCommand]
    private async Task KeepReplacementRecordsBatchAsync()
    {
        if (IsReadOnly || _lifecycle is null) return;
        var targets = ActiveSelection.Where(item => item.IsPhysicalFile && item.IsIdentityChanged)
            .DistinctBy(item => item.ObjectId).ToDictionary(item => item.ObjectId, item => item.Revision);
        if (targets.Count == 0) return;

        try
        {
            int resolved = await _lifecycle.ResolveIdentityChangedAsOriginalBatchAsync(targets.Keys, expectedRevisions: targets);
            await RefreshRecordPanesAsync();
            if (SelectedItem is not null) await LoadSelectedDetailAsync(SelectedItem);
            NotifySelectionChanged();
            StatusText = StatusTextBuilder.ReplacementResult(targets.Count, resolved);
        }
        catch (Exception ex)
        {
            StatusText = $"批量处理疑似替换失败：{FailureText.Describe(ex)}";
        }
    }

    [RelayCommand]
    private async Task TreatReplacementAsNewFileAsync()
    {
        if (IsReadOnly || _lifecycle is null || _scanner is null || SelectedItem is not { IsPhysicalFile: true } item) return;
        try
        {
            string? path = await _lifecycle.ResolveIdentityChangedAsNewFileAsync(item.ObjectId, expectedRevision: item.Revision);
            if (path is null) return;
            // 单文件核对只更新已有记录；先把旧记录脱钩，再刷新所在目录以建立空白新记录。
            var result = await _scanner.RefreshDirectoryAsync(Path.GetDirectoryName(path)!, includeSubdirectories: false, highPriority: true);
            IsReplacementCandidate = false;
            await LoadFilesAsync(item.ObjectId);
            await LoadSelectedDetailAsync(SelectedItem);
            StatusText = result.EnumerationCompleted && result.AddedCount > 0
                ? "已为新文件建立空白记录。旧记录已保留，原文件标为“未找到”。"
                : "旧记录已保留，原文件标为“未找到”。请刷新后检查新记录。";
        }
        catch (InvalidOperationException ex)
        {
            QueueWatcherRefresh();
            StatusText = FailureText.Describe(ex);
        }
        catch (Exception ex)
        {
            StatusText = $"处理疑似替换失败：{FailureText.Describe(ex)}";
        }
    }

    private async Task ReloadRootsAndFilesAsync()
    {
        if (_lifecycle is null)
        {
            return;
        }

        long? keepRootId = SelectedRoot?.Id;
        IReadOnlyList<ScanRootEntry> roots = await _lifecycle.GetScanRootsAsync();
        ApplyScanRoots(roots, keepRootId);

        if (!IsArchivedProject)
        {
            _watcher?.UpdateWatchedRoots(roots);
        }

        await LoadFilesAsync(SelectedItem?.ObjectId);
    }

    private async Task ReloadTemplatesAsync(long? selectId = null)
    {
        if (_metadata is null)
        {
            return;
        }

        IReadOnlyList<TemplateDto> list = await _metadata.GetTemplatesAsync();
        Templates = new ObservableCollection<TemplateDto>(list);
        SelectedTemplate = selectId is not null
            ? Templates.FirstOrDefault(t => t.Id == selectId.Value) ?? Templates.FirstOrDefault()
            : Templates.FirstOrDefault();
    }

    private BrowseFilter CurrentBrowseFilter()
    {
        RecordStatusScope recordScope = IsTrashView
            ? RecordStatusScope.Trashed
            : !OnlyMissingView && SelectedRecordStatusFilter?.Value is string mode
                ? mode switch
                {
                    "archived" => RecordStatusScope.Archived,
                    "active_and_archived" => RecordStatusScope.ActiveAndArchived,
                    _ => RecordStatusScope.Active
                }
                : RecordStatusScope.Active;

        string? extension = string.IsNullOrWhiteSpace(SelectedExtensionFilter) || SelectedExtensionFilter == "全部格式"
            ? null
            : SelectedExtensionFilter;
        long[]? tagIds = ActiveTagFilters.Count > 0
            ? ActiveTagFilters.Select(t => t.Id).Distinct().ToArray()
            : null;

        return BrowseFilterFactory.Create(new BrowseFilterState(
            RecordStatusScope: recordScope,
            DirectoryKey: IsTrashView || OnlyMissingView || IsFavoritesView || SelectedCollection is not null
                ? null
                : SelectedRoot?.FullPath,
            IncludeSubdirectories: SelectedRoot?.IncludeSubdirs ?? true,
            FileStatus: !IsTrashView && !OnlyMissingView && SelectedFileStatusFilter?.Value is FileAccessStatus fileStatus ? fileStatus : null,
            Extension: extension,
            TagIds: tagIds,
            FieldFilters: BuildActiveFieldFilters(),
            OnlyMissing: OnlyMissingView,
            Kind: SelectedObjectKindFilter?.Value is ObjectKind kindFilter ? kindFilter : null,
            RelatedObjectId: FilterRelatedObjectId,
            // 只读项目可能从未创建过收藏。null 表示不限制集合，空收藏应当查不到记录。
            CollectionId: IsFavoritesView ? _favoriteCollectionId ?? 0 : SelectedCollection?.Id,
            LinkFilter: SelectedLinkFilter?.Value is FileLinkFilterMode linkMode ? linkMode : FileLinkFilterMode.All,
            DerivationFilter: SelectedDerivationFilter?.Value is DerivationFilterMode derivationMode
                ? derivationMode
                : DerivationFilterMode.All,
            Sort: SortOrder,
            SortDescending: SortDescending,
            SortFieldId: SortFieldId));
    }

    private List<FieldFilterCriterion>? BuildActiveFieldFilters()
    {
        if (AppliedFieldFilters.Count == 0)
        {
            return null;
        }

        return AppliedFieldFilters.Select(filter => filter.Criterion).ToList();
    }
}
