using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using SciFile.App.Presentation;
using SciFile.Core.Domain;

namespace SciFile.App.ViewModels;

/// <summary>
/// 行内草稿编辑状态：常态展示紧凑摘要，点击后进入对应类型的编辑器。
/// 草稿只在本类型内部流转，绝不在输入过程中写入数据库；确认或离开时才提交。
/// </summary>
public sealed partial class EditableFieldViewModel
{
    [ObservableProperty]
    private bool _isEditing;

    /// <summary>紧凑行展示值；未填写时仍是“未填写（· 单位）”。</summary>
    [ObservableProperty]
    private string _displayText = string.Empty;

    /// <summary>未填写时使用淡色提示，与数字 0、布尔“否”区分。</summary>
    [ObservableProperty]
    private bool _isUnfilled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EditSelectedDate), nameof(EditBoolIndex))]
    private string _editValueText = string.Empty;

    [ObservableProperty]
    private string _editRangeMinText = string.Empty;

    [ObservableProperty]
    private string _editRangeMaxText = string.Empty;

    [ObservableProperty]
    private string _editUnitText = string.Empty;

    [ObservableProperty]
    private FieldChoiceOptionViewModel? _editSelectedChoice;

    /// <summary>多选常态只显示已选中的项目选项。</summary>
    public IReadOnlyList<string> DisplayChoices => Choices
        .Where(c => c.IsSelected && c.ChoiceId != 0)
        .Select(c => c.Label)
        .ToArray();

    public bool HasDisplayChoices => DisplayChoices.Count > 0;

    public DateTime? EditSelectedDate
    {
        get => DateTextParser.TryParse(EditValueText, out DateTime dt) ? dt : null;
        set => EditValueText = value is DateTime chosen ? DateTextParser.Format(chosen) : string.Empty;
    }

    public int EditBoolIndex
    {
        get => EditValueText?.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "是" or "yes" => 1,
            "0" or "false" or "否" or "no" => 2,
            _ => 0
        };
        set => EditValueText = value switch
        {
            1 => "true",
            2 => "false",
            _ => string.Empty
        };
    }

    /// <summary>编辑期间保留未提交内容（含尚未创建的选项），用于阻止切换与提示保存。</summary>
    public bool HasUncommittedDraft => IsEditing && DraftDiffersFromCommitted();

    private bool DraftDiffersFromCommitted()
    {
        if (!string.IsNullOrWhiteSpace(NewChoiceText)) return true;
        if (Choices.Any(c => c.ChoiceId == 0)) return true;
        if (!string.Equals(EditValueText, ValueText, StringComparison.Ordinal)) return true;
        if (!string.Equals(EditRangeMinText, RangeMinText, StringComparison.Ordinal)) return true;
        if (!string.Equals(EditRangeMaxText, RangeMaxText, StringComparison.Ordinal)) return true;
        if (!string.Equals(EditUnitText, UnitText, StringComparison.Ordinal)) return true;
        if (!ReferenceEquals(EditSelectedChoice, SelectedChoice)) return true;
        return Choices.Any(c => c.IsSelectedDraft != c.IsSelected);
    }

    /// <summary>进入编辑：把已提交值复制成草稿，原值快照仍保留在 ValueText/UnitText 等属性上。</summary>
    public void BeginDraft()
    {
        EditValueText = ValueText;
        EditRangeMinText = RangeMinText;
        EditRangeMaxText = RangeMaxText;
        EditUnitText = UnitText;
        foreach (FieldChoiceOptionViewModel choice in Choices)
        {
            choice.IsSelectedDraft = choice.IsSelected;
        }

        EditSelectedChoice = SelectedChoice;
        SetValidationError(string.Empty);
        OnPropertyChanged(nameof(EditSelectedDate));
        OnPropertyChanged(nameof(EditBoolIndex));
    }

    /// <summary>Esc 放弃本次修改：丢弃草稿选项并恢复已提交值，绝不写库。</summary>
    public void DiscardDraft()
    {
        for (int i = Choices.Count - 1; i >= 0; i--)
        {
            if (Choices[i].ChoiceId == 0)
            {
                Choices.RemoveAt(i);
            }
        }

        NewChoiceText = string.Empty;
        BeginDraft();
        RefreshDisplaySummary();
    }

    /// <summary>确认草稿：写入已提交字段（真正落库由调用方通过单写队列完成）。</summary>
    public void ApplyDraftToCommitted()
    {
        ValueText = EditValueText;
        RangeMinText = EditRangeMinText;
        RangeMaxText = EditRangeMaxText;
        UnitText = EditUnitText;
        SelectedChoice = EditSelectedChoice;
        foreach (FieldChoiceOptionViewModel choice in Choices)
        {
            choice.IsSelected = choice.IsSelectedDraft;
        }

        SetValidationError(string.Empty);
        RefreshDisplaySummary();
    }

    /// <summary>保存失败时就地提示，草稿保持可见。</summary>
    public void ShowError(string message) => SetValidationError(message);

    /// <summary>校验草稿；返回 false 时编辑器必须保持展开并显示原因。</summary>
    public bool ValidateDraft()
    {
        if (IsNumeric)
        {
            ValidateNumericDraft();
        }
        else if (IsNumberRange)
        {
            ValidateRangeDraft();
        }
        else if (IsDate)
        {
            ValidateDateDraft();
        }
        else
        {
            SetValidationError(string.Empty);
        }

        return !HasValidationError;
    }

    /// <summary>日期允许键盘自由输入多种写法，确认时统一成 yyyy-MM-dd；空值仍表示未填写。</summary>
    private void ValidateDateDraft()
    {
        string text = EditValueText?.Trim() ?? string.Empty;
        if (text.Length == 0)
        {
            SetValidationError(string.Empty);
            return;
        }

        if (!DateTextParser.TryParse(text, out DateTime parsed))
        {
            SetValidationError("请输入有效日期：如 2025-12-02、2025/12/2 或 2025年12月2日");
            return;
        }

        SetValidationError(string.Empty);
        string normalized = DateTextParser.Format(parsed);
        if (!string.Equals(EditValueText, normalized, StringComparison.Ordinal))
        {
            EditValueText = normalized;
        }
    }

    /// <summary>重新计算紧凑行摘要：区分未填写、0、否以及只有单位的值。</summary>
    public void RefreshDisplaySummary()
    {
        string unit = UnitText?.Trim() ?? string.Empty;
        string text;
        bool unfilled;

        if (IsMultiSelect)
        {
            IReadOnlyList<string> labels = DisplayChoices;
            unfilled = labels.Count == 0;
            text = unfilled ? string.Empty : string.Join("、", labels);
        }
        else if (IsSingleSelect)
        {
            string? label = SelectedChoice?.Label;
            unfilled = string.IsNullOrEmpty(label);
            text = label ?? string.Empty;
        }
        else if (IsBoolean)
        {
            unfilled = BoolState is null;
            text = BoolState switch { true => "是", false => "否", _ => string.Empty };
        }
        else if (IsNumberRange)
        {
            string min = RangeMinText?.Trim() ?? string.Empty;
            string max = RangeMaxText?.Trim() ?? string.Empty;
            string lower = min.Length > 0 ? min : string.Empty;
            string upper = max.Length > 0 ? max : string.Empty;
            unfilled = lower.Length == 0 && upper.Length == 0;
            text = (lower.Length, upper.Length) switch
            {
                ( > 0, > 0) => $"{lower} ～ {upper}",
                ( > 0, 0) => $"≥ {lower}",
                (0, > 0) => $"≤ {upper}",
                _ => string.Empty
            };
        }
        else if (IsNumeric)
        {
            text = ValueText?.Trim() ?? string.Empty;
            unfilled = text.Length == 0;
        }
        else if (IsObjectRef)
        {
            unfilled = ObjectRefs.Count == 0;
            text = unfilled ? string.Empty : ObjectRefDisplay;
        }
        else if (IsDate)
        {
            text = ValueText?.Trim() ?? string.Empty;
            unfilled = text.Length == 0;
        }
        else
        {
            text = ValueText?.Trim() ?? string.Empty;
            unfilled = text.Length == 0;
        }

        if (text.Length > 0 && !unfilled && unit.Length > 0 && (IsNumberRange || IsNumeric))
        {
            text = $"{text} {unit}";
        }

        if (unfilled)
        {
            text = unit.Length > 0 && (IsNumberRange || IsNumeric) ? $"未填写 · {unit}" : "未填写";
        }

        DisplayText = text;
        IsUnfilled = unfilled;
        OnPropertyChanged(nameof(DisplayChoices));
        OnPropertyChanged(nameof(HasDisplayChoices));
    }

    partial void OnEditValueTextChanged(string value)
    {
        if (IsNumeric)
        {
            ValidateNumericDraft();
        }
        else
        {
            SetValidationError(string.Empty);
        }

        DraftChangedCallback?.Invoke();
    }

    partial void OnEditRangeMinTextChanged(string value)
    {
        if (IsNumberRange)
        {
            ValidateRangeDraft();
        }

        DraftChangedCallback?.Invoke();
    }

    partial void OnEditRangeMaxTextChanged(string value)
    {
        if (IsNumberRange)
        {
            ValidateRangeDraft();
        }

        DraftChangedCallback?.Invoke();
    }

    partial void OnEditUnitTextChanged(string value)
    {
        UpdateSimilarUnitHint(value);
        DraftChangedCallback?.Invoke();
    }

    private void ValidateNumericDraft()
    {
        string trimmed = EditValueText?.Trim() ?? string.Empty;
        if (trimmed.Length == 0 || StrictNumericParser.TryParseDouble(trimmed, out _))
        {
            SetValidationError(string.Empty);
            return;
        }

        SetValidationError(StrictNumericParser.IsValidTypingInput(trimmed)
            ? "请输入完整数值"
            : "请输入数字或科学计数法");
    }

    private void ValidateRangeDraft()
    {
        string minStr = EditRangeMinText?.Trim() ?? string.Empty;
        string maxStr = EditRangeMaxText?.Trim() ?? string.Empty;
        if (minStr.Length == 0 && maxStr.Length == 0)
        {
            SetValidationError(string.Empty);
            return;
        }

        double? minVal = null;
        if (minStr.Length > 0)
        {
            if (!StrictNumericParser.TryParseDouble(minStr, out double lo))
            {
                SetValidationError(StrictNumericParser.IsValidTypingInput(minStr)
                    ? "下限数值未输入完整"
                    : "请输入有效下限");
                return;
            }

            minVal = lo;
        }

        double? maxVal = null;
        if (maxStr.Length > 0)
        {
            if (!StrictNumericParser.TryParseDouble(maxStr, out double hi))
            {
                SetValidationError(StrictNumericParser.IsValidTypingInput(maxStr)
                    ? "上限数值未输入完整"
                    : "请输入有效上限");
                return;
            }

            maxVal = hi;
        }

        if (minVal is double a && maxVal is double b && b < a)
        {
            SetValidationError("范围上限须大于或等于下限");
            return;
        }

        SetValidationError(string.Empty);
    }

    private void UpdateSimilarUnitHint(string unit)
    {
        if (!HasUnit || UnitSuggestionsProvider is null)
        {
            SetSimilarUnitHint(string.Empty);
            return;
        }

        IReadOnlyList<string> matches = Core.Services.MetadataService.FindSimilarUnits(unit, UnitSuggestionsProvider());
        SetSimilarUnitHint(matches.Count > 0 ? matches[0] : string.Empty);
    }

    /// <summary>把常态值或行草稿折叠成 Core 输入形态；只读，不触发保存。</summary>
    public FieldDraft ToDraft(bool useDraft = false)
    {
        FieldChoiceOptionViewModel? choice = useDraft ? EditSelectedChoice : SelectedChoice;
        IReadOnlyList<long>? multiChoiceIds = IsMultiSelect
            ? Choices.Where(c => c.ChoiceId != 0 && (useDraft ? c.IsSelectedDraft : c.IsSelected)).Select(c => c.ChoiceId).ToList()
            : null;

        return new FieldDraft(
            FieldId,
            DataType,
            ValueText: useDraft ? EditValueText : ValueText,
            UnitText: useDraft ? EditUnitText : UnitText,
            RangeMinText: useDraft ? EditRangeMinText : RangeMinText,
            RangeMaxText: useDraft ? EditRangeMaxText : RangeMaxText,
            SelectedChoiceId: choice?.ChoiceId,
            MultiChoiceIds: multiChoiceIds,
            ObjectRefTargetIds: IsObjectRef ? ObjectRefs.Select(r => r.ObjectId).ToList() : null);
    }
}
