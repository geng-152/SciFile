using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SciFile.App.Presentation;
using SciFile.Core.Domain;

namespace SciFile.App.ViewModels;

public sealed partial class EditableFieldViewModel : ObservableObject
{
    public long FieldId { get; init; }
    public bool IsNewlyCreated { get; init; }
    public string FieldName { get; init; } = string.Empty;
    public FieldDataType DataType { get; init; }
    public string? FormatConfigJson { get; init; }
    public bool HasUnit => DataType is FieldDataType.NumberWithUnit or FieldDataType.NumberRange;
    public bool IsNumeric => DataType is FieldDataType.Number or FieldDataType.NumberWithUnit;
    public bool IsNumberRange => DataType == FieldDataType.NumberRange;
    public bool IsDate => DataType is FieldDataType.Date or FieldDataType.DateTime;
    public bool IsBoolean => DataType == FieldDataType.Boolean;
    public bool IsSingleSelect => DataType == FieldDataType.SingleSelect;
    public bool IsMultiSelect => DataType == FieldDataType.MultiSelect;
    public bool IsObjectRef => DataType == FieldDataType.ObjectRef;
    public bool IsTextInput => !IsNumeric && !IsNumberRange && !IsDate && !IsBoolean && !IsSingleSelect && !IsMultiSelect && !IsObjectRef;
    public Func<IEnumerable<string>>? UnitSuggestionsProvider { get; init; }

    /// <summary>草稿变化回调：只更新状态提示，不触发自动保存。</summary>
    public Action? DraftChangedCallback { get; init; }

    public ObservableCollection<ObjectRefTargetDto> ObjectRefs { get; } = new();

    public string ObjectRefDisplay => ObjectRefs.Count == 0
        ? "未选择"
        : string.Join("; ", ObjectRefs.Select(r =>
            r.RecordStatus == RecordStatus.Trashed ? $"{r.DisplayName}(已移入回收站)" : r.DisplayName));

    public void ReplaceObjectRefs(IEnumerable<ObjectRefTargetDto> targets)
    {
        ObjectRefs.Clear();
        foreach (ObjectRefTargetDto item in targets)
        {
            ObjectRefs.Add(item);
        }
        OnPropertyChanged(nameof(ObjectRefDisplay));
    }

    [ObservableProperty]
    private string _valueText = string.Empty;

    [ObservableProperty]
    private string _rangeMinText = string.Empty;

    [ObservableProperty]
    private string _rangeMaxText = string.Empty;

    [ObservableProperty]
    private string _unitText = string.Empty;

    [ObservableProperty]
    private string _similarUnitHint = string.Empty;

    [ObservableProperty]
    private string _validationError = string.Empty;

    public bool HasSimilarUnitHint => !string.IsNullOrEmpty(SimilarUnitHint);
    public bool HasValidationError => !string.IsNullOrEmpty(ValidationError);

    public DateTime? SelectedDate
    {
        get => DateTextParser.TryParse(ValueText, out DateTime dt) ? dt : null;
        set
        {
            string next = value is DateTime chosen ? DateTextParser.Format(chosen) : string.Empty;
            if (ValueText != next)
            {
                ValueText = next;
                OnPropertyChanged(nameof(SelectedDate));
            }
        }
    }

    public bool? BoolState
    {
        get => ValueText?.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "是" or "yes" => true,
            "0" or "false" or "否" or "no" => false,
            _ => null
        };
        set
        {
            string next = value switch
            {
                true => "true",
                false => "false",
                _ => string.Empty
            };
            if (ValueText != next)
            {
                ValueText = next;
                OnPropertyChanged(nameof(BoolState));
                OnPropertyChanged(nameof(BoolLabel));
            }
        }
    }

    public string BoolLabel => BoolState switch
    {
        true => "是",
        false => "否",
        _ => "未设置"
    };

    public IReadOnlyList<string> BooleanLabels { get; } = ["未填写", "是", "否"];
    public int BooleanIndex
    {
        get => BoolState is true ? 1 : BoolState is false ? 2 : 0;
        set { if (value is >= 0 and <= 2) BoolState = value == 0 ? null : value == 1; }
    }

    partial void OnValidationErrorChanged(string value) => OnPropertyChanged(nameof(HasValidationError));

    partial void OnValueTextChanged(string value)
    {
        if (IsDate)
        {
            OnPropertyChanged(nameof(SelectedDate));
        }
        else if (IsBoolean)
        {
            OnPropertyChanged(nameof(BoolState));
            OnPropertyChanged(nameof(BoolLabel));
            OnPropertyChanged(nameof(BooleanIndex));
        }
    }

    partial void OnRangeMinTextChanged(string value) { }

    partial void OnRangeMaxTextChanged(string value) { }

    private void SetValidationError(string err)
    {
        if (ValidationError != err)
        {
            ValidationError = err;
        }
    }

    partial void OnUnitTextChanged(string value) => UpdateSimilarUnitHint(value);

    private void SetSimilarUnitHint(string hint)
    {
        if (SimilarUnitHint != hint)
        {
            SimilarUnitHint = hint;
            OnPropertyChanged(nameof(HasSimilarUnitHint));
        }
    }

    [RelayCommand]
    private void AdoptSimilarUnit()
    {
        if (string.IsNullOrEmpty(SimilarUnitHint))
        {
            return;
        }

        // 只改行草稿；单位随属性一起确认，Esc 时不会留下已写入的旧单位。
        EditUnitText = SimilarUnitHint;
    }

    [ObservableProperty]
    private FieldChoiceOptionViewModel? _selectedChoice;

    [ObservableProperty]
    private string _newChoiceText = string.Empty;

    public ObservableCollection<FieldChoiceOptionViewModel> Choices { get; } = new();
}
