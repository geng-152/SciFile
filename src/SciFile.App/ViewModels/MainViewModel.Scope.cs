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
    private void SetListScope(ScanRootRow? root, NavKind scope = NavKind.AllRecords,
        FilterChoiceOption? entity = null, bool clearSearch = false)
    {
        _settingListScope = true;
        try
        {
            IsTrashView = scope == NavKind.Trash;
            OnlyMissingView = scope == NavKind.Missing;
            IsFavoritesView = scope == NavKind.Favorites;
            SelectedCollection = null;
            SelectedRoot = root;
            SelectedObjectKindFilter = entity ?? ObjectKindFilterOptions[0];
            if (clearSearch)
            {
                SearchQuery = string.Empty;
            }
        }
        finally
        {
            _settingListScope = false;
        }
    }

    [RelayCommand]
    private Task LoadMoreAsync() => LoadAdjacentPageAsync(previous: false);

    // WPF collection views do not accept multi-item Add notifications. Keep actual
    // row identities and yield between small slices instead of issuing a Reset.
    private static async Task AppendPageAsync(ObservableCollection<FileItemViewModel> items,
        List<FileItemViewModel> rows, bool previous, CancellationToken ct)
    {
        var slice = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < rows.Count; i++)
        {
            if (previous) items.Insert(i, rows[i]);
            else items.Add(rows[i]);
            if (slice.Elapsed.TotalMilliseconds >= 4 && i + 1 < rows.Count)
            {
                await Dispatcher.Yield(DispatcherPriority.Background);
                ct.ThrowIfCancellationRequested();
                slice.Restart();
            }
        }
    }

    internal async Task LoadAdjacentPageAsync(bool previous, Action? onPrepend = null, RecordPaneState? pane = null)
    {
        using var operation = _requests.TryStart();
        if (operation is null) return;
        pane ??= ActiveRecordPane;
        bool IsActive() => ReferenceEquals(pane, ActiveRecordPane);
        if (_lifecycle is null || (previous ? !pane.HasPrevious : !pane.HasMore) || pane.IsListLoading ||
            pane.Request is not { IsCancellationRequested: false } request || pane.Navigation is not { } navigation)
        {
            return;
        }

        if (!pane.IsGridView && pane.Details is { } details)
        {
            await ExtendDetailRangeAsync(pane, details, previous, onPrepend, request);
            return;
        }

        string query = navigation.Query.Trim();
        if (query.Length == 1)
        {
            if (IsActive()) StatusText = "再输入一个字就能搜索了";
            return;
        }

        CancellationToken ct = request.Token;
        int version = pane.Version;
        SetPaneLoading(pane, true);
        try
        {
            var ids = pane.OrderedIds;
            int total = ids.Length;
            int start = previous ? Math.Max(0, pane.StartOffset - PageSize) : pane.Offset;
            int end = previous ? pane.StartOffset : Math.Min(total, pane.Offset + PageSize);
            var added = await Task.Run(() => ReadGridRangeAsync(ids, start, end, ct), ct);
            ct.ThrowIfCancellationRequested();
            if (version != pane.Version) return;
            if (previous) pane.StartOffset = start;
            else pane.Offset = end;
            bool hasMore = pane.HasMore = pane.Offset < total;
            pane.HasPrevious = pane.StartOffset > 0;
            if (previous && added.Count > 0) onPrepend?.Invoke();
            await AppendPageAsync(pane.Items, added, previous, ct);

            pane.ResultSummary = query.Length > 0
                ? StatusTextBuilder.Search(pane.Items.Count, hasMore)
                : StatusTextBuilder.Browse(total, pane.Items.Count);
            if (IsActive())
            {
                HasMoreItems = pane.HasMore;
                HasPreviousItems = pane.HasPrevious;
                ResultSummary = pane.ResultSummary;
                OnPropertyChanged(nameof(CountStatus));
                OnPropertyChanged(nameof(ScopeOverview));
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested && IsActive())
            {
                StatusText = $"加载{(previous ? "上一页" : "下一页")}失败：{FailureText.Describe(ex)}";
            }
        }
        finally
        {
            if (version == pane.Version) SetPaneLoading(pane, false);
        }
    }

    [RelayCommand]
    private Task RefreshCurrentDirectoryAsync() => RefreshAsync(false);

    [RelayCommand]
    private Task RetryScanAsync() => RefreshAsync(true);

    private async Task RefreshAsync(bool wholeProject)
    {
        using var operation = _requests.TryStart();
        if (operation is null) return;
        if (IsChecking) { if (CheckFailed) RetryCheck(); return; }
        if (IsReadOnly)
        {
            StatusText = "项目已归档，不会自动扫描；取消归档后再刷新。";
            return;
        }

        if (_scanner is null || _lifecycle is null || IsRefreshing)
        {
            return;
        }

        long? previousSelectedId = SelectedItem?.ObjectId;
        _refreshCts?.Dispose();
        _refreshCts = CancellationTokenSource.CreateLinkedTokenSource(_projectLifetime.Token);
        IsRefreshing = true;

        try
        {
            var scanProgress = new Progress<ScanProgressReport>(p =>
                StatusText = $"扫描中 · 已扫 {p.ScannedFiles:N0} 项 · 新增 {p.AddedCount} · 更新 {p.UpdatedCount}");

            if (!wholeProject && SelectedRoot is { } selectedRoot)
            {
                StatusText = $"正在刷新：{selectedRoot.DisplayPath} ...";
                RefreshSummary summary = await _scanner.RefreshDirectoryAsync(
                    selectedRoot.FullPath,
                    selectedRoot.IncludeSubdirs,
                    highPriority: true,
                    clearChangedStatus: true,
                    cancellationToken: _refreshCts.Token,
                    progress: scanProgress);
                await ReloadCurrentListPreservingSearchAsync(previousSelectedId);
                await ReloadFilterOptionsAsync();
                if (!summary.IsCancelled && (!summary.EnumerationCompleted || summary.ReadFailedCount > 0 ||
                    (selectedRoot.IncludeSubdirs && selectedRoot.FullPath.Equals(CurrentProject?.RootPath, StringComparison.OrdinalIgnoreCase))))
                    ScanWarning = StatusTextBuilder.ScanFailure(summary);
                StatusText = FormatRefreshSummary(summary);
            }
            else
            {
                IReadOnlyList<ScanRootEntry> roots = await _lifecycle.GetScanRootsAsync(_refreshCts.Token);
                int totalAdded = 0, totalUpdated = 0, totalMissing = 0, totalSkippedTrash = 0, totalReadFailed = 0, totalReparse = 0, totalIgnoredCleaned = 0, totalIgnoredKept = 0, totalNested = 0;
                bool anyCancelled = false, incomplete = false;
                string? failedDirectory = null, failedFile = null;
                int failedDirectoryCount = 0;

                foreach (ScanRootEntry root in roots.Where(r => r.IsEnabled && r.EntryType == "dir"))
                {
                    StatusText = $"正在刷新：{ProjectRelativePath(root.RootPath)} ...";
                    RefreshSummary s = await _scanner.RefreshDirectoryAsync(
                        root.RootPath,
                        root.IncludeSubdirs,
                        highPriority: true,
                        clearChangedStatus: true,
                        cancellationToken: _refreshCts.Token,
                        progress: scanProgress);
                    totalAdded += s.AddedCount;
                    totalUpdated += s.UpdatedCount;
                    totalMissing += s.MissingCount;
                    totalSkippedTrash += s.SkippedTrashedCount;
                    totalReadFailed += s.ReadFailedCount;
                    totalReparse += s.SkippedReparseCount;
                    totalNested += s.SkippedNestedProjectsCount;
                    totalIgnoredCleaned += s.IgnoredCleanedCount;
                    totalIgnoredKept += s.IgnoredKeptCount;
                    incomplete |= !s.EnumerationCompleted;
                    failedDirectory ??= s.FailedDirectory;
                    failedFile ??= s.FirstFailedFile;
                    failedDirectoryCount += s.FailedDirectoryCount;
                    anyCancelled |= s.IsCancelled;
                    if (s.IsCancelled)
                    {
                        break;
                    }
                }

                if (!anyCancelled)
                {
                    List<string> singleFiles = roots
                        .Where(r => r.IsEnabled && r.EntryType == "file")
                        .Select(r => ProjectRelativePath(r.RootPath))
                        .ToList();
                    if (singleFiles.Count > 0)
                    {
                        RefreshSummary singleSummary = await _scanner.RefreshSingleFilesAsync(
                            singleFiles,
                            highPriority: true,
                            clearChangedStatus: true,
                            cancellationToken: _refreshCts.Token);
                        totalUpdated += singleSummary.UpdatedCount;
                        totalMissing += singleSummary.MissingCount;
                        totalReadFailed += singleSummary.ReadFailedCount;
                        failedFile ??= singleSummary.FirstFailedFile;
                        anyCancelled |= singleSummary.IsCancelled;
                    }
                }

                await ReloadCurrentListPreservingSearchAsync(previousSelectedId);
                await ReloadFilterOptionsAsync();
                var summary = new RefreshSummary(totalAdded, totalUpdated, totalMissing,
                    totalSkippedTrash, totalReadFailed, !incomplete, anyCancelled, totalReparse,
                    totalIgnoredCleaned, totalIgnoredKept, totalNested, failedDirectory, failedDirectoryCount, failedFile);
                if (!summary.IsCancelled) ScanWarning = StatusTextBuilder.ScanFailure(summary);
                StatusText = FormatRefreshSummary(summary);
            }
        }
        catch (OperationCanceledException)
        {
            await ReloadCurrentListPreservingSearchAsync(previousSelectedId);
            StatusText = "刷新已取消";
        }
        catch (Exception ex)
        {
            StatusText = $"刷新失败：{FailureText.Describe(ex)}";
        }
        finally
        {
            IsRefreshing = false;
        }
    }

    [RelayCommand]
    private void CancelRefresh() => _refreshCts?.Cancel();

    [RelayCommand]
    private void ToggleViewMode() => IsGridView = !IsGridView;

    [RelayCommand]
    private void AddTagFilter()
    {
        if (SelectedTagToAdd is null || ActiveTagFilters.Any(t => t.Id == SelectedTagToAdd.Id))
        {
            return;
        }

        ActiveTagFilters.Add(SelectedTagToAdd);
        RebuildActiveFilterChips();
        _ = LoadFilesAsync();
    }

    [RelayCommand]
    private void RemoveTagFilter(TagDto? tag)
    {
        if (tag is null)
        {
            return;
        }

        TagDto? target = ActiveTagFilters.FirstOrDefault(t => t.Id == tag.Id);
        if (target is not null && ActiveTagFilters.Remove(target))
        {
            RebuildActiveFilterChips();
            _ = LoadFilesAsync();
        }
    }

    [RelayCommand]
    private void ApplyFieldFilter() => ApplyFieldFilterCore();

    [RelayCommand]
    private void ClearAllFilters()
    {
        _settingListScope = true;
        try
        {
            SelectedObjectKindFilter = ObjectKindFilterOptions[0];
            SelectedExtensionFilter = "全部格式";
            SelectedRecordStatusFilter = RecordStatusFilterOptions[0];
            SelectedFileStatusFilter = FileStatusFilterOptions[0];
            SelectedLinkFilter = LinkFilterOptions[0];
            SelectedDerivationFilter = DerivationFilterOptions[0];
            FilterRelatedObjectId = null;
            FilterRelatedObjectLabel = string.Empty;
            OnPropertyChanged(nameof(HasRelatedObjectFilter));
            ActiveTagFilters.Clear();
            ClearFieldFilterCore();
        }
        finally
        {
            _settingListScope = false;
        }

        RebuildActiveFilterChips();
        _ = LoadFilesAsync();
    }

    [RelayCommand]
    private async Task ShowAllFilesAsync()
    {
        SetListScope(null, clearSearch: true);
        _settingListScope = true;
        try
        {
            SelectedObjectKindFilter = ObjectKindFilterOptions[0];
            SelectedExtensionFilter = "全部格式";
            SelectedRecordStatusFilter = RecordStatusFilterOptions[0];
            SelectedFileStatusFilter = FileStatusFilterOptions[0];
            SelectedLinkFilter = LinkFilterOptions[0];
            SelectedDerivationFilter = DerivationFilterOptions[0];
            ActiveTagFilters.Clear(); ClearFieldFilterCore();
            FilterRelatedObjectId = null; FilterRelatedObjectLabel = string.Empty;
        }
        finally { _settingListScope = false; }
        RaiseScopeChanged(); RebuildActiveFilterChips(); OnPropertyChanged(nameof(TagTree));
        await LoadFilesAsync();
    }

    [RelayCommand]
    private Task ShowTrashAsync() => NavigateScopeAsync(NavKind.Trash);

    [RelayCommand]
    private Task ShowMissingFilesAsync() => NavigateScopeAsync(NavKind.Missing);

    [RelayCommand]
    private Task ShowFavoritesAsync() => NavigateScopeAsync(NavKind.Favorites);

}
