using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SciFile.App.Presentation;
using SciFile.Core.Domain;
using SciFile.Core.Scanning;
using SciFile.Core.Search;
using SciFile.Core.Services;

namespace SciFile.App.ViewModels;

/// <summary>
/// 主窗口改版引入的 UI 状态：范围标题、目录行、选择摘要、结果数、表格列与预览/筛选状态。
/// 业务服务与写库逻辑仍留在 MainViewModel.cs，本文件只做展示层状态与纯 UI 命令。
/// </summary>
public sealed partial class MainViewModel : ObservableObject
{
    private bool _filterApplyAttempted;

    /// <summary>已添加的自定义属性条件：每条独立参与查询，彼此为 AND。</summary>
    public ObservableCollection<AppliedFieldFilter> AppliedFieldFilters { get; } = new();

    [ObservableProperty]
    private string _resultSummary = string.Empty;

    [ObservableProperty]
    private bool _isListEmpty;

    [ObservableProperty]
    private bool _isListLoading;

    partial void OnResultSummaryChanged(string value)
    {
        OnPropertyChanged(nameof(CountStatus));
        OnPropertyChanged(nameof(ScopeOverview));
    }

    partial void OnItemsChanged(ObservableCollection<FileItemViewModel> value)
    {
        ActiveRecordPane.Items = value;
        OnPropertyChanged(nameof(TableRows));
        OnPropertyChanged(nameof(CountStatus));
        OnPropertyChanged(nameof(ScopeOverview));
    }

    partial void OnIsGridViewChanged(bool value)
    {
        var pane = ActiveRecordPane;
        if (pane.IsGridView == value) return;
        pane.IsGridView = value;
        if (CurrentProject is not null && pane.Navigation is not null)
            _ = LoadFilesAsync(SelectedItem?.ObjectId, pane: pane);
    }

    [ObservableProperty]
    private TableColumnOptions _tableColumnOptions = new();

    // ---------------------------------------------------------------------
    // 范围（左栏导航 + 中栏标题 + 搜索范围芯片）
    // ---------------------------------------------------------------------

    public bool IsAllFilesScope => _currentNavigationNode?.Kind == NavKind.AllRecords;

    public bool IsFavoritesScope => IsFavoritesView;

    public bool HasDetailSummary => !string.IsNullOrWhiteSpace(DetailSummary);

    public bool HasObjectComments => ObjectComments.Count > 0;

    public bool HasObjectLinks => ObjectLinks.Count > 0;

    public bool HasCommentDraft => !string.IsNullOrWhiteSpace(NewCommentText);

    public bool HasScanRoots => ScanRoots.Count > 0;

    public bool HasSearchQuery => !string.IsNullOrWhiteSpace(SearchQuery);

    public string ScopeTitle => SelectedRoot?.DisplayName ?? SelectedCollection?.Name ??
        _currentNavigationNode?.Label ?? "全部记录";

    public string ScopeKindLabel => SelectedRoot is not null
        ? "当前目录"
        : SelectedCollection is not null
            ? "集合 / 工作区"
            : _currentNavigationNode?.Kind == NavKind.Tag ? "标签" : ScopeTitle;

    public string? ScopePath => SelectedRoot is { } root
        ? $"{ProjectRelativePath(root.FullPath)} · {root.ScopeHint}"
        : SelectedCollection?.HierarchyPath;

    internal string ProjectRelativePath(string? path) => ProjectPathDisplay.Format(path, CurrentProject?.RootPath);

    public string RefreshScopeLabel => IsRefreshing
        ? "刷新中…"
        : SelectedRoot is null ? "重新检查项目文件夹和子文件夹" : "重新检查当前文件夹";

    public EmptyListText EmptyState => StatusTextBuilder.EmptyList(_currentNavigationNode?.Kind, HasSearchQuery,
        ActiveFilterChips.Select(chip => chip.Key), IsEditable);
    public string EmptyStateHint => EmptyState.Hint;
    public bool ShowClearFilters => EmptyState.ShowClearFilters;

    private void RaiseScopeChanged()
    {
        SyncNavigationCurrents();
        OnPropertyChanged(nameof(Breadcrumb));
        OnPropertyChanged(nameof(ScopeTitle));
        OnPropertyChanged(nameof(ScopeKindLabel));
        OnPropertyChanged(nameof(ScopePath));
        OnPropertyChanged(nameof(IsAllFilesScope));
        OnPropertyChanged(nameof(IsFavoritesScope));
        OnPropertyChanged(nameof(ShowClearFilters));
        OnPropertyChanged(nameof(EmptyState));
        OnPropertyChanged(nameof(EmptyStateHint));
        OnPropertyChanged(nameof(HasScanRoots));
        OnPropertyChanged(nameof(RefreshScopeLabel));
    }

    partial void OnIsRefreshingChanged(bool value) { OnPropertyChanged(nameof(RefreshScopeLabel)); OnPropertyChanged(nameof(BackgroundStatus)); }

    private void RaiseEmptyStateChanged()
    {
        OnPropertyChanged(nameof(ShowClearFilters));
        OnPropertyChanged(nameof(EmptyState));
        OnPropertyChanged(nameof(EmptyStateHint));
        OnPropertyChanged(nameof(HasSearchQuery));
    }

    partial void OnIsTrashViewChanged(bool value) { RaiseScopeChanged(); NotifySelectionChanged(); }
    partial void OnOnlyMissingViewChanged(bool value) => RaiseScopeChanged();
    partial void OnIsFavoritesViewChanged(bool value) => RaiseScopeChanged();

    // ---------------------------------------------------------------------
    // 监测目录行
    // ---------------------------------------------------------------------

    private void ApplyScanRoots(IReadOnlyList<ScanRootEntry> allRoots, long? keepRootId)
    {
        List<ScanRootEntry> roots = allRoots.Where(r => r.EntryType == "dir").ToList();
        IReadOnlyList<ScanRootDisplayInfo> display = ScanRootDisplayResolver.Resolve(roots.Select(r => r.RootPath));
        var rows = new List<ScanRootRow>(roots.Count);
        for (int i = 0; i < roots.Count; i++)
        {
            var displayInfo = display[i] with { ParentHint = ProjectRelativePath(display[i].ParentHint) };
            rows.Add(new ScanRootRow(roots[i], displayInfo, ProjectRelativePath(roots[i].RootPath)));
        }

        _settingListScope = true;
        try
        {
            ScanRoots = new ObservableCollection<ScanRootRow>(rows);
            SelectedRoot = keepRootId is long id ? rows.FirstOrDefault(r => r.Id == id) : null;
        }
        finally
        {
            _settingListScope = false;
        }

        RaiseScopeChanged();
    }

    // ---------------------------------------------------------------------
    // 选择摘要
    // ---------------------------------------------------------------------

    private IReadOnlyList<FileItemViewModel> ActiveSelection => IsGlobalGraphOpen ? [] :
        SelectedItems.Count > 0 ? SelectedItems : SelectedItem is { } item ? [item] : [];

    public int SelectedCount => ActiveSelection.Count;

    public SelectionContext SelectionContext => SciFile.Core.Domain.SelectionContext.Create(
        ActiveSelection.DistinctBy(i => i.ObjectId).Select(i => new SelectionEntry(i.Kind, i.FileStatus, i.SizeBytes)), IsTrashView);
    public bool HasMultipleSelection => SelectionContext.IsMultiple;
    public bool HasSingleSelection => SelectionContext.IsSingle && !IsTrashView;
    public bool HasSingleTrashSelection => SelectionContext.IsSingle && IsTrashView;
    public bool HasNoSelection => SelectionContext.Count == 0;
    public bool HasDualSelection => SelectionContext.Count == 2 && !IsTrashView;
    public string AggregateSelectionLabel => $"已选 {SelectionContext.Count} 项：文件 {SelectionContext.FileCount} 个 · 其他记录 {SelectionContext.EntityCount} 条 · 共 {SelectionContext.TotalBytes / 1024d:N1} KB";
    public string ScopeOverview => $"已加载的记录中，有 {Items.Count(i => i.FileStatus == FileAccessStatus.Missing)} 个文件未找到 · 已变更 {Items.Count(i => i.FileStatus == FileAccessStatus.Changed)} 条";
    public string FocusPreviewText => IsGlobalGraphOpen || SelectedItem is null ? "" : $"{SelectedItem.Name}\n{ProjectRelativePath(SelectedItem.DisplayPath)}\n{SelectedItem.Summary}";

    public string SelectionSummary => SelectedCount > 0 ? $"已选 {SelectedCount} 项" : "未选择";

    public string SelectionDetailLabel => IsGlobalGraphOpen || SelectedItem is null ? string.Empty : $"详情显示「{SelectedItem.Name}」";

    public int SelectedReplacementCount => IsTrashView
        ? 0
        : ActiveSelection.Where(i => i.IsPhysicalFile && i.IsIdentityChanged).Select(i => i.ObjectId).Distinct().Count();
    public bool HasSelectedReplacements => SelectedReplacementCount > 0;
    public string KeepSelectedReplacementsLabel => $"全部保留原记录 ({SelectedReplacementCount})";

    /// <summary>由主窗口在选择同步完成后调用；SelectedItems 是普通 List，无法自行通知。</summary>
    public void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(SelectionContext));
        OnPropertyChanged(nameof(HasSingleSelection));
        OnPropertyChanged(nameof(HasNoSelection));
        OnPropertyChanged(nameof(HasSingleTrashSelection));
        OnPropertyChanged(nameof(HasDualSelection));
        OnPropertyChanged(nameof(AggregateSelectionLabel));
        OnPropertyChanged(nameof(ScopeOverview));
        OnPropertyChanged(nameof(FocusPreviewText));
        OnPropertyChanged(nameof(CountStatus));
        OnPropertyChanged(nameof(SelectedCount));
        OnPropertyChanged(nameof(HasMultipleSelection));
        OnPropertyChanged(nameof(SelectionSummary));
        OnPropertyChanged(nameof(SelectionDetailLabel));
        OnPropertyChanged(nameof(SelectedReplacementCount));
        OnPropertyChanged(nameof(HasSelectedReplacements));
        OnPropertyChanged(nameof(KeepSelectedReplacementsLabel));
        NotifyEditingSessionChanged();
        _ = RefreshMultiPendingDownstreamsAsync();
    }

    // ---------------------------------------------------------------------
    // 表格列
    // ---------------------------------------------------------------------

    public async Task SaveTableColumnOptionsAsync(TableColumnOptions options)
    {
        TableColumnOptions = options;
        if (_settings is not null)
        {
            await _settings.SetJsonAsync(SettingsService.TableOptionalColumnsKey, options);
        }

        TableColumnsChanged?.Invoke(ResolveActiveTableFields());
    }

    [RelayCommand]
    private void ShowGridView() => IsGridView = true;

    [RelayCommand]
    private void ShowTableView() => IsGridView = false;
}
