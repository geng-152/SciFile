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

public sealed partial class MainViewModel : ObservableObject, IDetailEditingHost, IPreviewHost
{
    private FileLifecycleService? _lifecycle;
    private DirectoryScanner? _scanner;
    private SearchService? _searchService;
    private WorkspaceWatcherService? _watcher;
    private MetadataService? _metadata;
    private EntityService? _entities;
    private FileLinkService? _fileLinks;
    private DerivationService? _derivations;
    private CollectionService? _collections;
    private SessionUndoService? _undo;
    private CaptionSummaryService? _captionSummary;
    private RelocationCandidateService? _relocationCandidates;
    private CoverService? _covers;
    private SettingsService? _settings;
    private EditingSessionTracker? _editingSessions;
    private readonly ThumbnailCacheService? _thumbCache;
    private readonly DetailEditingSession _detailEditing;
    private readonly PreviewWorkflow _previewWorkflow;

    private CancellationTokenSource? _previewCts;
    private CancellationTokenSource? _refreshCts;
    private int _detailLoadVersion;
    private bool _settingListScope;
    private FileItemViewModel? _activeDetailItem;
    private bool _suppressEntityCreatedReload;
    private readonly Dictionary<string, string> _commentDrafts = new(StringComparer.Ordinal);

    private readonly CancellationTokenSource _projectLifetime = new();
    private int _projectImports;
    private sealed class ProjectImportLease(MainViewModel owner) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref owner._projectImports);
    }
    private IDisposable TrackProjectImport() { Interlocked.Increment(ref _projectImports); return new ProjectImportLease(this); }
    /// <summary>当前项目是否正被核对、扫描或导入占用。</summary>
    public bool IsProjectBusy => IsChecking || IsRefreshing || _projectImports > 0;
    public void StopProjectWork()
    {
        StopBackgroundTimers(); StopGraph();
        _projectLifetime.Cancel(); _refreshCts?.Cancel(); _previewCts?.Cancel(); _selectionCts?.Cancel(); _detailCts?.Cancel();
        foreach (RecordPaneState pane in RecordPanes) pane.CancelRequest();
    }
    private List<ExternalAppConfig> _externalApps = new();
    private List<long>? _configuredTableFieldIds;
    /// <summary>当前选中记录的详情与预览加载任务；启动首屏门控用它判断右栏是否已就绪。</summary>
    private Task? _selectionFrameTask;

    public event Action<IReadOnlyList<FieldDefinitionDto>>? TableColumnsChanged;

    public MainViewModel()
    {
        _detailEditing = new DetailEditingSession(this);
        _previewWorkflow = new PreviewWorkflow(this);
        InitializeNavigation();
    }

    public MainViewModel(ThumbnailCacheService thumbCache, string backupDir)
    {
        _thumbCache = thumbCache;
        _detailEditing = new DetailEditingSession(this);
        _previewWorkflow = new PreviewWorkflow(this);
        InitializeNavigation();
    }

    public void BindServices(
        FileLifecycleService lifecycle,
        DirectoryScanner scanner,
        SearchService searchService,
        WorkspaceWatcherService watcher,
        MetadataService metadata,
        EntityService entityService,
        FileLinkService fileLinks,
        DerivationService derivationService,
        CollectionService collectionService,
        SessionUndoService undoService,
        CaptionSummaryService captionSummaryService,
        RelocationCandidateService relocationCandidateService,
        CoverService coverService,
        SettingsService settingsService)
    {
        _lifecycle = lifecycle;
        _scanner = scanner;
        _searchService = searchService;
        _watcher = watcher;
        _metadata = metadata;
        if (_entities is not null)
        {
            _entities.EntityCreated -= OnEntityCreated;
        }
        _entities = entityService;
        _entities.EntityCreated += OnEntityCreated;
        _fileLinks = fileLinks;
        _derivations = derivationService;
        _collections = collectionService;
        _undo = undoService;
        _captionSummary = captionSummaryService;
        _relocationCandidates = relocationCandidateService;
        _covers = coverService;
        _settings = settingsService;

        _watcher.DirectoryChanged += OnWatcherDirectoryChangedAsync;
        _watcher.OverflowRescanRequested += OnWatcherOverflowRescanAsync;
        _watcher.RootReconnected += OnWatcherRootReconnectedAsync;
        _watcher.ContinuityLost += () =>
        {
            _editingSessions?.Clear();
            Application.Current?.Dispatcher.BeginInvoke(NotifyEditingSessionChanged);
        };
        _watcher.WatcherOverflowed += dir =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
                StatusText = $"监测事件过多，正在重新核对 {dir}");
        _watcher.WatcherUnavailable += dir =>
            Application.Current?.Dispatcher.BeginInvoke(() =>
                MonitorWarning = StorageGuard?.Interrupted == true ? SciFile.Core.Projects.ProjectStorageGuard.Message :
                    $"无法继续监测 {dir}，将自动尝试重连。可点击「刷新」核对文件。");
    }

    private void OnEntityCreated(object? sender, EntitySummaryDto created)
    {
        if (_suppressEntityCreatedReload)
        {
            return;
        }

        Dispatcher? dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            return;
        }

        dispatcher.BeginInvoke(new Action(() => _ = RefreshAfterExternalEntityCreatedAsync(created)));
    }

    private async Task RefreshAfterExternalEntityCreatedAsync(EntitySummaryDto created)
    {
        await ReloadFilterOptionsAsync();
        await LoadFilesAsync(SelectedItem?.ObjectId);
        StatusText = $"已新建{ObjectKindHelper.ToDisplayLabel(created.Kind)}：{created.Title}";
    }

    [ObservableProperty]
    private ObservableCollection<FileItemViewModel> _items = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScanRoots))]
    private ObservableCollection<ScanRootRow> _scanRoots = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAllFilesScope), nameof(IsFavoritesScope))]
    private ScanRootRow? _selectedRoot;

    [ObservableProperty]
    private ObservableCollection<CollectionDto> _userCollections = new();

    [ObservableProperty]
    private CollectionDto? _selectedCollection;

    [ObservableProperty]
    private bool _isFavoritesView;

    private long? _favoriteCollectionId;

    private FileItemViewModel? _selectedItem;
    private int _selectionRequest;
    public FileItemViewModel? SelectedItem
    {
        get => _selectedItem;
        set
        {
            int request = ++_selectionRequest;
            if (ReferenceEquals(_selectedItem, value)) return;
            if (HasCellDraft || HasPendingDetailSave || IsFieldEditActive)
            {
                _ = SelectAfterSaveAsync(value, request);
                return;
            }
            SetSelection(value);
        }
    }

    private async Task SelectAfterSaveAsync(FileItemViewModel? value, int request)
    {
        if (await TryLeaveDetailAsync() && request == _selectionRequest && !_projectLifetime.IsCancellationRequested)
            SetSelection(value);
    }

    private void SetSelection(FileItemViewModel? value)
    {
        _selectedItem = value;
        OnSelectedItemChanged(value);
        OnPropertyChanged(nameof(SelectedItem));
        OnPropertyChanged(nameof(IsSelectedDetailReady));
    }

    public bool IsSelectedDetailReady => _activeDetailItem is not null && ReferenceEquals(_activeDetailItem, SelectedItem);

    public List<FileItemViewModel> SelectedItems { get; } = new();
    public event Action<FileItemViewModel>? FileNavigationRequested;

    [ObservableProperty]
    private bool _isGridView;

    [ObservableProperty]
    private bool _isTrashView;

    [ObservableProperty]
    private bool _onlyMissingView;

    [ObservableProperty]
    private bool _hasMoreItems;

    [ObservableProperty]
    private bool _hasPreviousItems;
    private const int PageSize = 200;

    [ObservableProperty]
    private bool _isRefreshing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchQuery))]
    private string _searchQuery = string.Empty;

    [ObservableProperty]
    private BitmapSource? _previewImage;

    [ObservableProperty]
    private string _previewText = string.Empty;

    [ObservableProperty]
    private bool _hasTextPreview;

    [ObservableProperty]
    private System.Data.DataView? _previewTable;

    [ObservableProperty]
    private bool _hasTablePreview;

    [ObservableProperty]
    private bool _isSummaryEditMode;

    public bool IsSummaryRenderMode => !IsSummaryEditMode;

    partial void OnIsSummaryEditModeChanged(bool value) => OnPropertyChanged(nameof(IsSummaryRenderMode));

    public Action<string> InternalGuidLinkHandler => guid => _ = NavigateToGuidAsync(guid);

    [ObservableProperty]
    private string _previewMessage = "选择文件以查看科研图、PDF 或文本预览";

    [ObservableProperty]
    private string _backupMirrorDirLabel = "还没选择备份位置";

    [ObservableProperty]
    private string _statusText = "就绪";

    /// <summary>归档项目以只读方式打开；界面禁用编辑，写队列也拒绝一切写入。</summary>
    [ObservableProperty]
    private bool _isReadOnly;

    public bool IsEditable => !IsReadOnly;

    partial void OnIsReadOnlyChanged(bool value)
    {
        OnPropertyChanged(nameof(IsEditable));
        RaiseEmptyStateChanged();
        OnPropertyChanged(nameof(IsArchivedProject));
        NotifyEditingSessionChanged();
    }

    /// <summary>当前选中的文件记录被标记为“同路径身份变化，疑似被替换”。</summary>
    [ObservableProperty]
    private bool _isReplacementCandidate;

    // Stage 3: 元数据、模板、标签、批注与双向链接
    [ObservableProperty]
    private string _detailSummary = string.Empty;

    [ObservableProperty]
    private string _detailSaveStateLabel = string.Empty;

    partial void OnDetailSummaryChanged(string value)
    {
        OnPropertyChanged(nameof(HasDetailSummary));
        ScheduleDetailAutoSave(immediate: false);
    }

    [ObservableProperty]
    private ObservableCollection<EditableFieldViewModel> _fieldEditors = new();

    [ObservableProperty]
    private ObservableCollection<TagDto> _objectTags = new();

    [ObservableProperty]
    private ObservableCollection<CommentDto> _objectComments = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRelations))]
    private ObservableCollection<FileLinkView> _objectLinks = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRelations))]
    private ObservableCollection<ReverseReferenceView> _reverseReferences = new();

    public bool HasReverseReferences => ReverseReferences.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRelations))]
    private ObservableCollection<DerivationEdgeView> _upstreamDerivations = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRelations))]
    private ObservableCollection<DerivationEdgeView> _downstreamDerivations = new();

    public bool HasUpstreamDerivations => UpstreamDerivations.Count > 0;
    public bool HasDownstreamDerivations => DownstreamDerivations.Count > 0;
    public bool HasRelations => HasObjectLinks || HasReverseReferences || HasUpstreamDerivations || HasDownstreamDerivations;

    [ObservableProperty]
    private long? _filterRelatedObjectId;

    [ObservableProperty]
    private string _filterRelatedObjectLabel = string.Empty;

    public bool HasRelatedObjectFilter => FilterRelatedObjectId is not null;

    [ObservableProperty]
    private ObservableCollection<TemplateDto> _templates = new();

    [ObservableProperty]
    private TemplateDto? _selectedTemplate;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FieldSuggestions), nameof(HasFieldInput), nameof(ShowNewFieldType))]
    private string _fieldInput = string.Empty;

    [ObservableProperty]
    private FieldDataType _newFieldType = FieldDataType.Text;

    private readonly HashSet<long> _newFieldIds = [];

    [ObservableProperty]
    private ObservableCollection<CollectionDto> _objectCollections = new();

    public bool HasObjectCollections => ObjectCollections.Count > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TagSuggestions), nameof(HasTagInput), nameof(ShowNewTagAction))]
    private string _tagInput = string.Empty;

    private readonly HashSet<long> _newTagIds = [];

    public bool HasFieldInput => !string.IsNullOrWhiteSpace(FieldInput);
    public bool HasTagInput => !string.IsNullOrWhiteSpace(TagInput);

    public bool ShowNewTagAction
    {
        get
        {
            string name = TagInput.Trim();
            return name.Length > 0 && !AvailableTags.Any(tag => IsExactTagMatch(tag, name));
        }
    }

    private static bool IsExactTagMatch(TagDto tag, string name) =>
        string.Equals(tag.Name, name, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(NormalizeTagPath(tag.HierarchyPath), NormalizeTagPath(name), StringComparison.OrdinalIgnoreCase);

    private static string NormalizeTagPath(string path) => string.Join('/', path.Split('/').Select(segment => segment.Trim()));

    public bool ShowNewFieldType
    {
        get
        {
            string name = FieldInput.Trim();
            return name.Length > 0 && !GlobalFields.Any(definition =>
                string.Equals(definition.Name, name, StringComparison.OrdinalIgnoreCase));
        }
    }

    public IReadOnlyList<FieldDefinitionDto> FieldSuggestions
    {
        get
        {
            string query = FieldInput.Trim();
            return GlobalFields
                .Where(definition => query.Length == 0 || definition.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(definition => string.Equals(definition.Name, query, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(definition => definition.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
    }

    public IReadOnlyList<TagDto> TagSuggestions
    {
        get
        {
            string query = NormalizeTagPath(TagInput.Trim());
            return AvailableTags
                .Where(tag => query.Length == 0 || NormalizeTagPath(tag.HierarchyPath).Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(tag => IsExactTagMatch(tag, query))
                .ThenByDescending(tag => tag.Name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        }
    }

    [ObservableProperty]
    private string _newCommentText = string.Empty;

    partial void OnNewCommentTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasCommentDraft));
        if (SelectedItem is not { IsPersistedRecord: true, Guid.Length: > 0 } item)
        {
            return;
        }

        if (value.Length == 0)
        {
            _commentDrafts.Remove(item.Guid);
        }
        else
        {
            _commentDrafts[item.Guid] = value;
        }
    }

    [ObservableProperty]
    private string _newTemplateName = string.Empty;

    public IReadOnlyList<FieldDataType> AvailableFieldTypes { get; } = new[]
    {
        FieldDataType.Text,
        FieldDataType.NumberWithUnit,
        FieldDataType.Date,
        FieldDataType.Boolean,
        FieldDataType.SingleSelect,
        FieldDataType.MultiSelect,
        FieldDataType.NumberRange
    };

    public IReadOnlyList<FilterChoiceOption> ObjectKindFilterOptions { get; } =
    [
        new FilterChoiceOption("全部", null),
        .. ObjectKindHelper.VirtualEntityKinds.Where(kind => kind != ObjectKind.Project).Prepend(ObjectKind.File)
            .Select(kind => new FilterChoiceOption(ObjectKindHelper.ToDisplayLabel(kind), kind))
    ];

    [ObservableProperty]
    private FilterChoiceOption? _selectedObjectKindFilter;

    [ObservableProperty]
    private ObservableCollection<string> _unitSuggestions = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FieldSuggestions), nameof(ShowNewFieldType))]
    private ObservableCollection<FieldDefinitionDto> _globalFields = new();

    // 常用筛选：扩展名 / 记录状态（含归档）/ 文件访问状态 / 多标签叠加 / 自定义属性条件
    [ObservableProperty]
    private ObservableCollection<string> _availableExtensions = new(new[] { "全部格式" });

    [ObservableProperty]
    private string _selectedExtensionFilter = "全部格式";

    public IReadOnlyList<FilterChoiceOption> RecordStatusFilterOptions { get; } = new[]
    {
        new FilterChoiceOption("仅未归档", "active"),
        new FilterChoiceOption("包含已归档", "active_and_archived"),
        new FilterChoiceOption("仅已归档", "archived")
    };

    [ObservableProperty]
    private FilterChoiceOption? _selectedRecordStatusFilter;

    public IReadOnlyList<FilterChoiceOption> FileStatusFilterOptions { get; } = new[]
    {
        new FilterChoiceOption("全部文件状态", null),
        new FilterChoiceOption("可访问", FileAccessStatus.Accessible),
        new FilterChoiceOption("已变更", FileAccessStatus.Changed),
        new FilterChoiceOption("未找到", FileAccessStatus.Missing),
        new FilterChoiceOption("读取失败", FileAccessStatus.ReadFailed)
    };

    [ObservableProperty]
    private FilterChoiceOption? _selectedFileStatusFilter;

    public IReadOnlyList<FilterChoiceOption> LinkFilterOptions { get; } = new[]
    {
        new FilterChoiceOption("全部", FileLinkFilterMode.All),
        new FilterChoiceOption("有普通关联", FileLinkFilterMode.LinkedOnly),
        new FilterChoiceOption("无普通关联", FileLinkFilterMode.UnlinkedOnly)
    };

    [ObservableProperty]
    private FilterChoiceOption? _selectedLinkFilter;

    public IReadOnlyList<FilterChoiceOption> DerivationFilterOptions { get; } = new[]
    {
        new FilterChoiceOption("全部", DerivationFilterMode.All),
        new FilterChoiceOption("有来源或产出", DerivationFilterMode.HasDerivation),
        new FilterChoiceOption("既无来源也无产出", DerivationFilterMode.NoDerivation)
    };

    [ObservableProperty]
    private FilterChoiceOption? _selectedDerivationFilter;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TagSuggestions), nameof(ShowNewTagAction))]
    private ObservableCollection<TagDto> _availableTags = new();

    public bool HasAvailableTags => AvailableTags.Count > 0;

    [ObservableProperty]
    private TagDto? _selectedTagToAdd;

    [ObservableProperty]
    private ObservableCollection<TagDto> _activeTagFilters = new();

    [ObservableProperty]
    private FieldDefinitionDto? _selectedFilterField;

    public IReadOnlyList<FilterChoiceOption> FieldOperatorOptions { get; } = new[]
    {
        new FilterChoiceOption("包含文本", FieldFilterOperator.ContainsText),
        new FilterChoiceOption("等于", FieldFilterOperator.EqualsChoice),
        new FilterChoiceOption("数值范围", FieldFilterOperator.NumberRange),
        new FilterChoiceOption("日期范围", FieldFilterOperator.DateRange),
        new FilterChoiceOption("是或否", FieldFilterOperator.EqualsBool),
        new FilterChoiceOption("已添加但未填写", FieldFilterOperator.AttachedButEmpty),
        new FilterChoiceOption("已添加此属性", FieldFilterOperator.HasFieldAttached),
        new FilterChoiceOption("未填写（含未添加）", FieldFilterOperator.IsMissing, "包括尚未添加此属性的记录"),
        new FilterChoiceOption("未填写单位", FieldFilterOperator.UnitMissing)
    };

    [ObservableProperty]
    private FilterChoiceOption? _selectedFilterOperator;

    [ObservableProperty]
    private string _filterFieldText = string.Empty;

    [ObservableProperty]
    private string _filterFieldMin = string.Empty;

    [ObservableProperty]
    private string _filterFieldMax = string.Empty;

    [ObservableProperty]
    private string _filterFieldUnit = string.Empty;

    [ObservableProperty]
    private FieldChoiceDto? _selectedFilterChoice;

    [ObservableProperty]
    private ObservableCollection<ChoiceSelectionViewModel> _filterChoiceDraft = new();

    [ObservableProperty]
    private DateTime? _filterFieldDateFrom;

    [ObservableProperty]
    private DateTime? _filterFieldDateTo;

    [ObservableProperty]
    private bool _isFieldFilterActive;

    internal FileLifecycleService? LifecycleService => _lifecycle;
    internal DirectoryScanner? Scanner => _scanner;
    internal MetadataService? MetadataService => _metadata;
    internal EntityService? EntityService => _entities;
    internal RelocationCandidateService? RelocationCandidateService => _relocationCandidates;
    internal SettingsService? SettingsService => _settings;

    public bool CanUndoSession => _undo?.CanUndo == true;
    public string UndoButtonText => _undo?.PeekDescription is string desc ? $"撤销：{desc}" : "撤销";

    private void NotifyUndoStateChanged()
    {
        OnPropertyChanged(nameof(CanUndoSession));
        OnPropertyChanged(nameof(UndoButtonText));
    }
    public IReadOnlyList<ExternalAppConfig> ExternalApps => _externalApps;
    public IReadOnlyList<long> ActiveTableFieldIds => ResolveActiveTableFields().Select(f => f.Id).ToArray();

    /// <summary>启动期重建动态表格列用：主窗口在首帧准备完成后才构造，列结构要能直接取到。</summary>
    public IReadOnlyList<FieldDefinitionDto> ActiveTableFields => ResolveActiveTableFields();

    public async Task InitializeAsync()
    {
        await PrepareStartupAsync();
        await CompleteStartupAsync();
    }

    /// <summary>
    /// 首帧必须就绪的部分：外观与主题、影响三栏形态的设置、监测目录与第一页记录，
    /// 以及首条记录的详情与预览。显示主窗口之前调用，窗口只出现一次且出现即为最终画面。
    /// </summary>
    public async Task PrepareStartupAsync()
    {
        if (_lifecycle is null)
        {
            return;
        }

        SelectedObjectKindFilter ??= ObjectKindFilterOptions[0];
        SelectedRecordStatusFilter ??= RecordStatusFilterOptions[0];
        SelectedFileStatusFilter ??= FileStatusFilterOptions[0];
        SelectedLinkFilter ??= LinkFilterOptions[0];
        SelectedDerivationFilter ??= DerivationFilterOptions[0];
        SelectedFilterOperator ??= FieldOperatorOptions[0];

        if (_settings is not null)
        {
            await LoadAppearanceAsync();
            _configuredTableFieldIds = await _settings.GetJsonAsync<List<long>>(SettingsService.TableColumnFieldIdsKey);
            TableColumnOptions = await _settings.GetJsonAsync<TableColumnOptions>(SettingsService.TableOptionalColumnsKey)
                ?? new TableColumnOptions();
        }

        await ReloadGlobalFieldsAndUnitsAsync();
        await ReloadRootsAndFilesAsync();
        await ReloadCollectionsAsync();
        await ReloadTemplatesAsync();
        await ReloadFilterOptionsAsync();
        RebuildActiveFilterChips();
        TableColumnsChanged?.Invoke(ResolveActiveTableFields());
        ResetNavigationHistory();
    }

    /// <summary>
    /// 首帧之后补齐的部分：外部应用与自动备份。窗口已可见，这些设置只影响后续操作。
    /// </summary>
    public async Task CompleteStartupAsync()
    {
        if (_lifecycle is null || _settings is null)
        {
            return;
        }

        _externalApps = await _settings.GetJsonAsync<List<ExternalAppConfig>>(SettingsService.ExternalAppsKey)
            ?? new List<ExternalAppConfig>();
    }


    private void OnSelectedItemChanged(FileItemViewModel? value)
    {
        _activeDetailItem = null;
        NewCommentText = value is { IsPersistedRecord: true } && _commentDrafts.TryGetValue(value.Guid, out string? draft)
            ? draft
            : string.Empty;
        FieldInput = string.Empty;
        TagInput = string.Empty;
        _newFieldIds.Clear();
        _newTagIds.Clear();
        IsSummaryEditMode = false;
        StartSelectionLoad(value);
        NotifySelectionChanged();
    }

    partial void OnSelectedRootChanged(ScanRootRow? value)
    {
        RaiseScopeChanged();
        if (_lifecycle is null || _settingListScope)
        {
            return;
        }

        if (value is not null)
        {
            IsTrashView = false;
            OnlyMissingView = false;
            IsFavoritesView = false;
            if (SelectedCollection is not null || SelectedObjectKindFilter?.Value is ObjectKind kind && kind != ObjectKind.File)
            {
                _settingListScope = true;
                try
                {
                    SelectedCollection = null;
                    if (SelectedObjectKindFilter?.Value is ObjectKind k && k != ObjectKind.File)
                    {
                        SelectedObjectKindFilter = ObjectKindFilterOptions[0];
                    }
                }
                finally { _settingListScope = false; }
            }
        }
        _ = LoadFilesAsync();
    }

    partial void OnSelectedCollectionChanged(CollectionDto? value)
    {
        RaiseScopeChanged();
        if (_lifecycle is null || _settingListScope)
        {
            return;
        }

        if (value is not null)
        {
            _settingListScope = true;
            try
            {
                SelectedRoot = null;
                IsTrashView = false;
                OnlyMissingView = false;
                IsFavoritesView = value.Kind == CollectionKind.Favorite;
            }
            finally
            {
                _settingListScope = false;
            }
        }
        _ = LoadFilesAsync();
    }

    partial void OnSelectedObjectKindFilterChanged(FilterChoiceOption? value)
    {
        RebuildActiveFilterChips();
        RaiseScopeChanged();
        if (_lifecycle is null || _settingListScope)
        {
            return;
        }

        if (value?.Value is ObjectKind k && k != ObjectKind.File)
        {
            _settingListScope = true;
            try
            {
                SelectedRoot = null;
                OnlyMissingView = false;
            }
            finally
            {
                _settingListScope = false;
            }
        }
        _ = LoadFilesAsync();
    }

    partial void OnSearchQueryChanged(string value)
    {
        RaiseEmptyStateChanged();
        if (_searchService is null || _settingListScope)
        {
            return;
        }

        _ = LoadFilesAsync(debounce: true, preserveOnTooShort: true);
    }

    partial void OnSelectedExtensionFilterChanged(string value)
    {
        RebuildActiveFilterChips();
        if (_lifecycle is not null && !_settingListScope)
        {
            _ = LoadFilesAsync();
        }
    }

    partial void OnSelectedRecordStatusFilterChanged(FilterChoiceOption? value)
    {
        RaiseScopeChanged();
        RebuildActiveFilterChips();
        if (_lifecycle is not null && !_settingListScope)
        {
            _ = LoadFilesAsync();
        }
    }

    partial void OnSelectedFileStatusFilterChanged(FilterChoiceOption? value)
    {
        RebuildActiveFilterChips();
        if (_lifecycle is not null && !_settingListScope)
        {
            _ = LoadFilesAsync();
        }
    }

    partial void OnSelectedLinkFilterChanged(FilterChoiceOption? value)
    {
        RebuildActiveFilterChips();
        if (_lifecycle is not null && !_settingListScope)
        {
            _ = LoadFilesAsync();
        }
    }

    partial void OnSelectedFilterFieldChanged(FieldDefinitionDto? value)
    {
        SelectedFilterChoice = value?.Choices.FirstOrDefault();
        FilterChoiceDraft = new ObservableCollection<ChoiceSelectionViewModel>(
            (value?.Choices ?? []).Select(choice => new ChoiceSelectionViewModel(choice)));
        _filterApplyAttempted = false;
        RefreshApplicableFilterOperators();
    }

    partial void OnSelectedDerivationFilterChanged(FilterChoiceOption? value)
    {
        RebuildActiveFilterChips();
        if (_lifecycle is not null && !_settingListScope)
        {
            _ = LoadFilesAsync();
        }
    }
}
