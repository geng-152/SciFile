using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SciFile.App.Presentation;
using SciFile.Core.Services;
using SciFile.Core.Projects;
using System.Windows;
using SciFile.Core.Domain;
using SciFile.Core.Search;
using System.Collections.ObjectModel;
using System.Text.Json;

namespace SciFile.App.ViewModels;

public sealed partial class MainViewModel
{
    public event Action<IReadOnlyList<long>>? SelectionRestorationRequested;
    [ObservableProperty] private bool _isLeftPaneVisible = true;
    [ObservableProperty] private bool _isRightPaneVisible = true;
    // 默认按入库时间（记录创建时间）降序：新入库的在前；用户改过排序后按保存值覆盖。
    [ObservableProperty] private BrowseSort _sortOrder = BrowseSort.CreatedTime;
    [ObservableProperty] private bool _sortDescending = true;
    [ObservableProperty] private long? _sortFieldId;
    public IReadOnlyList<SortChoice> SortChoices { get; } = [new("名称", BrowseSort.Name), new("修改时间", BrowseSort.ModifiedTime), new("大小", BrowseSort.Size), new("格式", BrowseSort.Extension), new("添加时间", BrowseSort.CreatedTime)];
    public string BackgroundStatus => $"扫描：{(IsRefreshing ? "进行中" : "就绪")} · 缩略图：{(IsThumbnailBusy ? "处理中" : "就绪")}";
    public string CountStatus => $"已加载 {Items.Count:N0} 条 · 已选 {SelectedCount:N0} 项";
    public IReadOnlyList<TagTreeNode> TagTree => BuildTagTree();
    public IReadOnlyList<FilterChoiceOption> EntityScopes => ObjectKindFilterOptions.Skip(1).ToArray();
    public ObservableCollection<ProjectRecord> Projects { get; } = new();
    public ProjectRecord? CurrentProject { get; private set; }
    internal IReadOnlyDictionary<string, string> CaptureProjectDrafts() => new Dictionary<string, string>(_commentDrafts);
    internal void RestoreProjectDrafts(IReadOnlyDictionary<string, string> drafts)
    {
        _commentDrafts.Clear(); foreach (var pair in drafts) _commentDrafts.Add(pair.Key, pair.Value);
    }
    public void SetProjects(IReadOnlyList<ProjectRecord> projects, ProjectRecord current)
    {
        CurrentProject = current;
        Projects.Clear(); foreach (var project in projects) Projects.Add(project);
        OnPropertyChanged(nameof(CurrentProject));
    }
    public string Breadcrumb => ScopeKindLabel == ScopeTitle ? $"SciFile  /  {ScopeTitle}" : $"SciFile  /  {ScopeKindLabel}  /  {ScopeTitle}";
    public bool CanGoBack => _navigation.CanGoBack;
    public bool CanGoForward => _navigation.CanGoForward;
    private NavigationHistoryService<BrowseNavigationState> _navigation => ActiveRecordPane.History;
    private BrowseNavigationState CaptureNavigation() => new(SelectedRoot?.Id, SelectedCollection?.Id, IsTrashView, OnlyMissingView,
        IsFavoritesView, SearchQuery, CurrentBrowseFilter(), SelectedItem?.ObjectId, AppliedFieldFilters.ToArray(), FilterRelatedObjectLabel);
    private void RememberNavigation()
    {
        if (ActiveRecordPane.RestoringNavigation) return;
        var state = CaptureNavigation();
        ActiveRecordPane.Navigation = state;
        string key = JsonSerializer.Serialize(new { state.RootId, state.CollectionId, state.Trash, state.Missing, state.Favorites, state.Query, state.Filter, state.SelectedId });
        _navigation.Visit(key, state); RaiseNavigation();
    }
    private void RaiseNavigation() { OnPropertyChanged(nameof(CanGoBack)); OnPropertyChanged(nameof(CanGoForward)); }
    private void ResetNavigationHistory() { _navigation.Clear(); RememberNavigation(); }
    [RelayCommand] private Task GoBackAsync() => CanGoBack ? RestoreNavigationAsync(_navigation.Back()) : Task.CompletedTask;
    [RelayCommand] private Task GoForwardAsync() => CanGoForward ? RestoreNavigationAsync(_navigation.Forward()) : Task.CompletedTask;
    private async Task RestoreNavigationAsync(BrowseNavigationState state)
    {
        var pane = ActiveRecordPane;
        pane.RestoringNavigation = true;
        try
        {
            ApplyNavigation(state);
            SelectedItems.Clear();
            await LoadFilesAsync(state.SelectedId);
        }
        finally { pane.RestoringNavigation = false; RaiseNavigation(); }
    }

    private void ApplyNavigation(BrowseNavigationState state)
    {
        _settingListScope = true;
        try
        {
            SelectedRoot = ScanRoots.FirstOrDefault(r => r.Id == state.RootId);
            SelectedCollection = UserCollections.FirstOrDefault(c => c.Id == state.CollectionId);
            IsTrashView = state.Trash; OnlyMissingView = state.Missing; IsFavoritesView = state.Favorites;
            SearchQuery = state.Query;
            SelectedExtensionFilter = state.Filter.Extension ?? "全部格式";
            SelectedObjectKindFilter = ObjectKindFilterOptions.FirstOrDefault(o => Equals(o.Value, state.Filter.Kind));
            SelectedRecordStatusFilter = RecordStatusFilterOptions.FirstOrDefault(o => Equals(o.Value, state.Filter.IncludeArchived ? "active_and_archived" : state.Filter.RecordStatus == RecordStatus.Archived ? "archived" : "active"));
            SelectedFileStatusFilter = FileStatusFilterOptions.FirstOrDefault(o => Equals(o.Value, state.Filter.FileStatus));
            SelectedLinkFilter = LinkFilterOptions.FirstOrDefault(o => Equals(o.Value, state.Filter.LinkFilter));
            SelectedDerivationFilter = DerivationFilterOptions.FirstOrDefault(o => Equals(o.Value, state.Filter.DerivationFilter));
            ActiveTagFilters = new(AvailableTags.Where(t => state.Filter.TagIds?.Contains(t.Id) == true));
            FilterRelatedObjectId = state.Filter.RelatedObjectId;
            FilterRelatedObjectLabel = state.RelatedLabel;
            SetAvailableAppliedFieldFilters(state.AppliedFilters);
            SortOrder = state.Filter.Sort; SortDescending = state.Filter.SortDescending; SortFieldId = state.Filter.SortFieldId;
        }
        finally { _settingListScope = false; }
        RebuildActiveFilterChips(); RaiseScopeChanged();
    }
    partial void OnSortOrderChanged(BrowseSort value) { if (value != BrowseSort.Field) SortFieldId = null; if (!_settingListScope) _ = ApplySortAsync(); }
    partial void OnSortDescendingChanged(bool value) { if (!_settingListScope) _ = ApplySortAsync(); }
    private async Task ApplySortAsync()
    {
        var pane = ActiveRecordPane;
        pane.Navigation = CaptureNavigation();
        if (_settings is not null && !IsReadOnly && RecordSplit == RecordSplitMode.Single)
        {
            _pendingSort = new(SortOrder, SortDescending, SortFieldId);
            if (SortSave.IsCompleted) SortSave = PersistSortAsync();
        }
        await LoadFilesAsync(pane: pane);
    }
    private SortSettings? _pendingSort;
    internal Task SortSave { get; private set; } = Task.CompletedTask;
    private async Task PersistSortAsync()
    {
        while (_pendingSort is not null)
        {
            await Task.Delay(80);
            var latest = _pendingSort;
            _pendingSort = null;
            try { await _settings!.SetJsonAsync(SettingsService.BrowseSortKey, latest); }
            catch (Exception ex) { StatusText = $"未能记住排序方式：{FailureText.Describe(ex)}"; }
        }
    }

    public async Task SortTableAsync(BrowseSort sort, long? fieldId, bool descending)
    {
        _settingListScope = true;
        try { SortFieldId = fieldId; SortOrder = sort; SortDescending = descending; }
        finally { _settingListScope = false; }
        await ApplySortAsync();
    }
    partial void OnAvailableTagsChanged(ObservableCollection<TagDto> value)
    {
        OnPropertyChanged(nameof(TagTree));
        OnPropertyChanged(nameof(HasAvailableTags));
        SyncTagNavigationNodes();
        RaiseScopeChanged();
    }
    private IReadOnlyList<TagTreeNode> BuildTagTree()
    {
        var nodes = AvailableTags.ToDictionary(t => t.Id, t =>
        {
            if (!_tagNodes.TryGetValue(t.Id, out var node)) node = new TagTreeNode(t);
            node.Tag = t; node.Active = ActiveTagFilters.Any(active => active.Id == t.Id); node.Children.Clear();
            return node;
        });
        _tagNodes = nodes;
        var roots = new List<TagTreeNode>();
        foreach (var tag in AvailableTags)
            if (tag.ParentId is long parent && nodes.TryGetValue(parent, out var node)) node.Children.Add(nodes[tag.Id]); else roots.Add(nodes[tag.Id]);
        return roots;
    }
    private Dictionary<long, TagTreeNode> _tagNodes = new();
    [RelayCommand] private Task BrowseEntityKindAsync(FilterChoiceOption? kind) =>
        kind is null ? Task.CompletedTask : NavigateScopeAsync(NavKind.Entity, kind);
    [ObservableProperty] private string _themePreference = "System";
    public string ThemePreferenceLabel => ThemePreference == "Dark" ? "深色 ▾" : ThemePreference == "Light" ? "浅色 ▾" : "系统 ▾";
    public bool IsSystemTheme => ThemePreference == "System";
    public bool IsLightTheme => ThemePreference == "Light";
    public bool IsDarkTheme => ThemePreference == "Dark";
    partial void OnThemePreferenceChanged(string value)
    {
        OnPropertyChanged(nameof(ThemePreferenceLabel)); OnPropertyChanged(nameof(IsSystemTheme));
        OnPropertyChanged(nameof(IsLightTheme)); OnPropertyChanged(nameof(IsDarkTheme));
    }

    private async Task LoadAppearanceAsync()
    {
        ThemePreference = await _settings!.GetStringAsync(SettingsService.ThemeModeKey) ?? "System";
        if (Application.Current is App app)
        {
            app.SetThemePreference(ThemePreference);
            await app.RememberThemePreferenceAsync(ThemePreference);
        }
        var sort = await _settings.GetJsonAsync<SortSettings>(SettingsService.BrowseSortKey);
        _settingListScope = true;
        try
        {
            if (sort is not null && sort.Sort != BrowseSort.Path)
            {
                SortOrder = sort.Sort;
                SortDescending = sort.Descending;
                SortFieldId = sort.Sort == BrowseSort.Field ? sort.FieldId : null;
            }
        }
        finally { _settingListScope = false; }
    }

    public async Task ClassifyWithTagAsync(long[] ids, long tagId)
    {
        if (_metadata is null || IsReadOnly || IsTrashView || ids.Length == 0) return;
        try
        {
            if (!await TryLeaveFieldEditAsync()) return;
            if (!await FlushPendingDetailSaveAsync()) return;
            var (report, added) = await _metadata.AddTagWithDeltaAsync(ids, tagId, _projectLifetime.Token);
            if (_undo is not null && added.Count > 0)
            {
                _undo.PushEntry(new SessionUndoEntry($"为 {added.Count} 项添加标签", TagDelta: new(tagId, added)));
                NotifyUndoStateChanged();
            }
            await LoadSelectedDetailAsync(SelectedItem);
            await ReloadFilterOptionsAsync();
            StatusText = report.FailedObjectIds.Count == 0
                ? $"已给 {added.Count} 条记录添加标签，另有 {report.CommittedCount - added.Count} 条已有此标签"
                : $"已给 {added.Count} 条记录添加标签，{report.FailedObjectIds.Count} 条未完成：{report.ErrorMessage}";
        }
        catch (Exception ex) { StatusText = $"标签归类失败：{FailureText.Describe(ex)}"; }
    }

    public async Task AddDroppedFavoritesAsync(long[] ids)
    {
        if (_collections is null || IsReadOnly || IsTrashView || ids.Length == 0) return;
        try
        {
            if (!await TryLeaveFieldEditAsync()) return;
            if (!await FlushPendingDetailSaveAsync()) return;
            var (id, added) = await _collections.AddFavoritesAsync(ids, _projectLifetime.Token);
            _favoriteCollectionId = id;
            if (_undo is not null && added.Count > 0)
            {
                _undo.PushEntry(new SessionUndoEntry($"收藏 {added.Count} 项",
                    CollectionDelta: new(id, added, []), IsMetadataEdit: false));
                NotifyUndoStateChanged();
            }
            if (IsFavoritesView) await LoadFilesAsync(SelectedItem?.ObjectId);
            else await ApplyFavoriteStatesAsync(Items, _projectLifetime.Token);
            StatusText = $"已加入收藏 {added.Count} 项，未更改 {ids.Length - added.Count} 项";
        }
        catch (Exception ex) { StatusText = $"加入收藏失败：{FailureText.Describe(ex)}"; }
    }
    public async Task AddIdsToCollectionAsync(long[] ids, long collectionId)
    {
        if (_collections is null || IsTrashView) return;
        try { await _collections.AddObjectsToCollectionAsync(collectionId, ids); await ReloadCollectionsAsync(); StatusText = $"已将 {ids.Length} 项加入集合"; }
        catch (Exception ex) { StatusText = $"加入集合失败：{FailureText.Describe(ex)}"; }
    }
    [RelayCommand]
    private async Task ChangeThemeAsync(string? mode)
    {
        ThemePreference = mode is "Light" or "Dark" ? mode : "System";
        if (Application.Current is App app)
        {
            app.SetThemePreference(ThemePreference);
            await app.RememberThemePreferenceAsync(ThemePreference);
        }
        if (_settings is not null)
            await _settings.SetStringAsync(SettingsService.ThemeModeKey, ThemePreference);
    }
}

public sealed record SortChoice(string Label, BrowseSort Value);
public sealed record SortSettings(BrowseSort Sort, bool Descending, long? FieldId = null);
public sealed partial class TagTreeNode(TagDto tag) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Name), nameof(Path))]
    private TagDto _tag = tag;
    public string Name => Tag.Name;
    public string Path => Tag.HierarchyPath;
    [ObservableProperty] private bool _active;
    [ObservableProperty] private bool _isExpanded = true;
    public ObservableCollection<TagTreeNode> Children { get; } = new();
}
