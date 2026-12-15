using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SciFile.Core.Domain;
using SciFile.Core.Search;

namespace SciFile.App.ViewModels;

/// <summary>按需展开的筛选面板：字段/操作符驱动输入形态，草稿与应用结果分离。</summary>
public sealed partial class MainViewModel : ObservableObject
{
    [ObservableProperty]
    private bool _isFilterPanelOpen;

    [ObservableProperty]
    private ObservableCollection<FilterChoiceOption> _applicableFilterOperators = new();

    [ObservableProperty]
    private bool _showFilterTextInput;

    [ObservableProperty]
    private bool _showFilterChoiceInput;

    [ObservableProperty]
    private bool _showFilterMultiChoiceInput;

    [ObservableProperty]
    private bool _showFilterBoolInput;

    [ObservableProperty]
    private bool _showFilterRangeInput;

    [ObservableProperty]
    private bool _showFilterDateInput;

    [ObservableProperty]
    private bool _showFilterUnitInput;

    [ObservableProperty]
    private bool _showFilterNoValueInput;

    [ObservableProperty]
    private string _filterMinLabel = "最小值";

    [ObservableProperty]
    private string _filterMaxLabel = "最大值";

    [ObservableProperty]
    private string _filterValueLabel = "条件值";

    [ObservableProperty]
    private string _filterValidationMessage = string.Empty;

    [ObservableProperty]
    private bool _hasFilterValidationError;

    [ObservableProperty]
    private ObservableCollection<FilterChip> _activeFilterChips = new();

    [ObservableProperty]
    private ObservableCollection<FilterChip> _activePanelConditionChips = new();

    [ObservableProperty]
    private ObservableCollection<FilterChip> _activePanelTagChips = new();

    public bool HasActiveFilters => ActiveFilterChips.Count > 0;
    public bool HasPanelConditionChips => ActivePanelConditionChips.Count > 0;
    public bool HasPanelTagChips => ActivePanelTagChips.Count > 0;

    public IReadOnlyList<string> BoolFilterOptions { get; } = new[] { "是", "否" };

    public int ActiveFilterCount => ActiveFilterChips.Count;

    public string FilterButtonText => ActiveFilterCount > 0 ? $"筛选 · {ActiveFilterCount}" : "筛选";

    public bool HasAppliedFieldFilter => AppliedFieldFilters.Count > 0;

    /// <summary>面板内是否已有草稿输入；用于决定是否立刻显示错误。</summary>
    private bool HasFilterDraftInput =>
        !string.IsNullOrWhiteSpace(FilterFieldText) ||
        !string.IsNullOrWhiteSpace(FilterFieldMin) ||
        !string.IsNullOrWhiteSpace(FilterFieldMax) ||
        !string.IsNullOrWhiteSpace(FilterFieldUnit) ||
        FilterFieldDateFrom is not null ||
        FilterFieldDateTo is not null ||
        FilterChoiceDraft.Any(choice => choice.IsSelected);

    [RelayCommand]
    private void ToggleFilterPanel() => IsFilterPanelOpen = !IsFilterPanelOpen;

    [RelayCommand]
    private void ClearSearch() => SearchQuery = string.Empty;

    [RelayCommand]
    private void ClearFieldFilter()
    {
        ClearFieldFilterCore();
        _ = LoadFilesAsync();
    }

    [RelayCommand]
    private void RemoveFilterChip(FilterChip? chip)
    {
        if (chip is null)
        {
            return;
        }

        _settingListScope = true;
        try
        {
            switch (chip.Key)
            {
                case "record":
                    SelectedRecordStatusFilter = RecordStatusFilterOptions[1];
                    break;
                case "kind":
                    SelectedObjectKindFilter = ObjectKindFilterOptions[0];
                    break;
                case "file":
                    SelectedFileStatusFilter = FileStatusFilterOptions[0];
                    break;
                case "link":
                    SelectedLinkFilter = LinkFilterOptions[0];
                    break;
                case "extension":
                    SelectedExtensionFilter = "全部格式";
                    break;
                case "related":
                    FilterRelatedObjectId = null;
                    FilterRelatedObjectLabel = string.Empty;
                    OnPropertyChanged(nameof(HasRelatedObjectFilter));
                    break;
                case "derivation":
                    SelectedDerivationFilter = DerivationFilterOptions[0];
                    break;
                default:
                    if (chip.Key.StartsWith("field:", StringComparison.Ordinal) &&
                        int.TryParse(chip.Key[6..], out int filterIndex) &&
                        filterIndex >= 0 && filterIndex < AppliedFieldFilters.Count)
                    {
                        AppliedFieldFilters.RemoveAt(filterIndex);
                    }
                    else if (chip.Key.StartsWith("tag:", StringComparison.Ordinal) &&
                        long.TryParse(chip.Key[4..], out long tagId))
                    {
                        TagDto? tag = ActiveTagFilters.FirstOrDefault(t => t.Id == tagId);
                        if (tag is not null)
                        {
                            ActiveTagFilters.Remove(tag);
                        }
                    }

                    break;
            }
        }
        finally
        {
            _settingListScope = false;
        }

        RebuildActiveFilterChips();
        _ = LoadFilesAsync();
    }

    private void RefreshApplicableFilterOperators()
    {
        var options = new List<FilterChoiceOption>();
        if (SelectedFilterField is { } field)
        {
            foreach (FieldFilterOperator op in FieldFilterInputValidator.GetApplicableOperators(field.DataType))
            {
                FilterChoiceOption? option = FieldOperatorOptions.FirstOrDefault(o => o.Value is FieldFilterOperator value && value == op);
                if (option is not null)
                {
                    options.Add(option);
                }
            }
        }

        ApplicableFilterOperators = new ObservableCollection<FilterChoiceOption>(options);
        if (options.Count == 0)
        {
            SelectedFilterOperator = null;
        }
        else if (SelectedFilterOperator is null || !options.Any(o => Equals(o.Value, SelectedFilterOperator.Value)))
        {
            SelectedFilterOperator = options[0];
        }
        else
        {
            UpdateFilterInputVisibility();
        }

        UpdateFilterValidation();
        UpdatePendingFilterState();
    }

    private void UpdateFilterInputVisibility()
    {
        FieldDataType? dataType = SelectedFilterField?.DataType;
        FieldFilterOperator? op = SelectedFilterOperator?.Value is FieldFilterOperator value ? value : null;
        FieldFilterInputMode mode = dataType is { } type && op is { } o
            ? FieldFilterInputValidator.GetInputMode(type, o)
            : FieldFilterInputMode.None;

        bool multiChoice = mode == FieldFilterInputMode.Choice && dataType == FieldDataType.MultiSelect;
        ShowFilterTextInput = mode == FieldFilterInputMode.Text;
        ShowFilterChoiceInput = mode == FieldFilterInputMode.Choice && !multiChoice;
        ShowFilterMultiChoiceInput = multiChoice;
        ShowFilterBoolInput = mode == FieldFilterInputMode.Bool;
        ShowFilterRangeInput = mode == FieldFilterInputMode.NumberRange;
        ShowFilterDateInput = mode == FieldFilterInputMode.DateRange;
        ShowFilterUnitInput = mode == FieldFilterInputMode.NumberRange &&
                              dataType is FieldDataType.NumberWithUnit or FieldDataType.NumberRange;
        ShowFilterNoValueInput = mode == FieldFilterInputMode.None;
        FilterMinLabel = mode == FieldFilterInputMode.DateRange ? "起始日期" : "最小值";
        FilterMaxLabel = mode == FieldFilterInputMode.DateRange ? "结束日期" : "最大值";
        FilterValueLabel = mode switch
        {
            FieldFilterInputMode.Text => "包含文本",
            FieldFilterInputMode.Choice => "目标选项",
            FieldFilterInputMode.Bool => "选择是或否",
            FieldFilterInputMode.NumberRange => "数值范围",
            FieldFilterInputMode.DateRange => "日期范围",
            _ => "条件值"
        };
    }

    private FieldFilterValidationResult BuildFieldFilterDraft()
    {
        if (SelectedFilterField is not { } field || SelectedFilterOperator?.Value is not FieldFilterOperator op)
        {
            return new FieldFilterValidationResult(false, "请先选择属性和筛选条件", null, null);
        }

        bool isDateRange = op == FieldFilterOperator.DateRange;
        return FieldFilterInputValidator.Validate(
            field.Id,
            field.Name,
            field.DataType,
            op,
            FilterFieldText,
            SelectedFilterChoice?.Id,
            SelectedFilterChoice?.Label,
            isDateRange ? FilterFieldDateFrom?.ToString(DateOnlyFormat, CultureInfo.InvariantCulture) : FilterFieldMin,
            isDateRange ? FilterFieldDateTo?.ToString(DateOnlyFormat, CultureInfo.InvariantCulture) : FilterFieldMax,
            FilterFieldUnit);
    }

    private const string DateOnlyFormat = "yyyy-MM-dd";

    private void UpdateFilterValidation()
    {
        if (SelectedFilterField is null)
        {
            FilterValidationMessage = string.Empty;
            HasFilterValidationError = false;
            return;
        }

        FieldFilterValidationResult result = BuildFieldFilterDraft();
        bool show = _filterApplyAttempted || HasFilterDraftInput;
        FilterValidationMessage = show && !result.IsValid ? result.ErrorMessage ?? "筛选条件不完整" : string.Empty;
        HasFilterValidationError = !string.IsNullOrEmpty(FilterValidationMessage);
    }

    private void UpdatePendingFilterState()
    {
        IsFieldFilterActive = AppliedFieldFilters.Count > 0;
        OnPropertyChanged(nameof(HasAppliedFieldFilter));
    }

    private void SetAvailableAppliedFieldFilters(IEnumerable<AppliedFieldFilter> filters)
    {
        var fieldsById = GlobalFields.ToDictionary(field => field.Id);
        var available = filters.Where(filter => fieldsById.TryGetValue(filter.Criterion.FieldId, out var field) &&
            (filter.Criterion.ChoiceId is not long choiceId || field.Choices.Any(choice => choice.Id == choiceId))).ToArray();
        if (!AppliedFieldFilters.SequenceEqual(available))
        {
            AppliedFieldFilters.Clear();
            foreach (AppliedFieldFilter filter in available) AppliedFieldFilters.Add(filter);
        }
        UpdatePendingFilterState();
    }

    private void ApplyFieldFilterCore()
    {
        _filterApplyAttempted = true;
        IReadOnlyList<AppliedFieldFilter> candidates = BuildDraftFieldFilters(out string? error);
        if (candidates.Count == 0)
        {
            FilterValidationMessage = error ?? "筛选条件不完整";
            HasFilterValidationError = true;
            UpdatePendingFilterState();
            return;
        }

        int added = 0;
        foreach (AppliedFieldFilter candidate in candidates)
        {
            if (AppliedFieldFilters.Any(existing => Equals(existing.Criterion, candidate.Criterion)))
            {
                continue;
            }

            AppliedFieldFilters.Add(candidate);
            added++;
        }

        if (added == 0)
        {
            FilterValidationMessage = "该筛选条件已经添加过了";
            HasFilterValidationError = true;
            UpdatePendingFilterState();
            return;
        }

        ClearFieldFilterDraft();
        FilterValidationMessage = string.Empty;
        HasFilterValidationError = false;
        RebuildActiveFilterChips();
        UpdatePendingFilterState();
        _ = LoadFilesAsync();
    }

    /// <summary>草稿转条件：多选字段一次勾多个选项时展开为多条「等于选项」条件，彼此 AND。</summary>
    private IReadOnlyList<AppliedFieldFilter> BuildDraftFieldFilters(out string? error)
    {
        error = null;
        if (SelectedFilterField is not { } field || SelectedFilterOperator?.Value is not FieldFilterOperator op)
        {
            error = "请先选择属性和筛选条件";
            return [];
        }

        var filters = new List<AppliedFieldFilter>();
        if (op == FieldFilterOperator.EqualsChoice && field.DataType == FieldDataType.MultiSelect)
        {
            List<ChoiceSelectionViewModel> selected = FilterChoiceDraft.Where(choice => choice.IsSelected).ToList();
            if (selected.Count == 0)
            {
                error = "请至少勾选一个选项";
                return [];
            }

            IReadOnlyList<AppliedFieldFilter> expanded = Presentation.AppliedFieldFilterFactory.ExpandChoices(
                field.Id, field.Name, field.DataType, selected.Select(choice => choice.Choice).ToList());
            if (expanded.Count == 0)
            {
                error = "所选选项无效";
            }

            return expanded;
        }

        FieldFilterValidationResult single = BuildFieldFilterDraft();
        if (!single.IsValid || single.Criterion is null)
        {
            error = single.ErrorMessage;
            return [];
        }

        filters.Add(new AppliedFieldFilter(field.Name, single.Criterion, single.SummaryLabel ?? field.Name));
        return filters;
    }

    private void ClearFieldFilterDraft()
    {
        FilterFieldText = string.Empty;
        FilterFieldMin = string.Empty;
        FilterFieldMax = string.Empty;
        FilterFieldUnit = string.Empty;
        FilterFieldDateFrom = null;
        FilterFieldDateTo = null;
        SelectedFilterChoice = SelectedFilterField?.Choices.FirstOrDefault();
        foreach (ChoiceSelectionViewModel choice in FilterChoiceDraft)
        {
            choice.IsSelected = false;
        }
    }

    [RelayCommand]
    private void RemoveAppliedFieldFilter(AppliedFieldFilter? filter)
    {
        if (filter is null || !AppliedFieldFilters.Remove(filter))
        {
            return;
        }

        RebuildActiveFilterChips();
        UpdatePendingFilterState();
        _ = LoadFilesAsync();
    }

    private void ClearFieldFilterCore()
    {
        AppliedFieldFilters.Clear();
        _filterApplyAttempted = false;
        IsFieldFilterActive = false;
        ClearFieldFilterDraft();
        FilterValidationMessage = string.Empty;
        HasFilterValidationError = false;
        UpdatePendingFilterState();
        RebuildActiveFilterChips();
    }

    private void RebuildActiveFilterChips()
    {
        Presentation.ActiveFilterChipSet built = Presentation.FilterChipPartition.Build(
            IsTrashView,
            OnlyMissingView,
            SelectedRecordStatusFilter?.Value as string,
            SelectedObjectKindFilter?.Value as ObjectKind?,
            SelectedObjectKindFilter?.Label,
            SelectedFileStatusFilter?.Value,
            SelectedFileStatusFilter?.Label,
            SelectedLinkFilter?.Value as FileLinkFilterMode?,
            SelectedLinkFilter?.Label,
            SelectedExtensionFilter,
            ActiveTagFilters,
            FilterRelatedObjectId,
            FilterRelatedObjectLabel,
            AppliedFieldFilters,
            SelectedDerivationFilter?.Value as DerivationFilterMode?,
            SelectedDerivationFilter?.Label);

        ActiveFilterChips = new ObservableCollection<FilterChip>(built.All);
        ActivePanelConditionChips = new ObservableCollection<FilterChip>(built.PanelConditions);
        ActivePanelTagChips = new ObservableCollection<FilterChip>(built.PanelTags);
        OnPropertyChanged(nameof(TagTree));
        NotifyFilterSummaryChanged();
    }

    private void NotifyFilterSummaryChanged()
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        OnPropertyChanged(nameof(HasPanelConditionChips));
        OnPropertyChanged(nameof(HasPanelTagChips));
        OnPropertyChanged(nameof(ActiveFilterCount));
        OnPropertyChanged(nameof(FilterButtonText));
        RaiseEmptyStateChanged();
    }

    partial void OnSelectedFilterOperatorChanged(FilterChoiceOption? value)
    {
        _filterApplyAttempted = false;
        UpdateFilterInputVisibility();
        UpdateFilterValidation();
        UpdatePendingFilterState();
    }

    partial void OnFilterFieldTextChanged(string value)
    {
        UpdateFilterValidation();
        UpdatePendingFilterState();
    }

    partial void OnFilterFieldMinChanged(string value)
    {
        UpdateFilterValidation();
        UpdatePendingFilterState();
    }

    partial void OnFilterFieldMaxChanged(string value)
    {
        UpdateFilterValidation();
        UpdatePendingFilterState();
    }

    partial void OnFilterFieldUnitChanged(string value)
    {
        UpdateFilterValidation();
        UpdatePendingFilterState();
    }

    partial void OnFilterFieldDateFromChanged(DateTime? value)
    {
        UpdateFilterValidation();
        UpdatePendingFilterState();
    }

    partial void OnFilterFieldDateToChanged(DateTime? value)
    {
        UpdateFilterValidation();
        UpdatePendingFilterState();
    }

    partial void OnSelectedFilterChoiceChanged(FieldChoiceDto? value)
    {
        UpdateFilterValidation();
        UpdatePendingFilterState();
    }
}
