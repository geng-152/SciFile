using System.Globalization;
using SciFile.Core.Domain;

namespace SciFile.Core.Search;

public enum FieldFilterInputMode
{
    None,
    Text,
    Choice,
    Bool,
    NumberRange,
    DateRange
}

public sealed record FieldFilterValidationResult(
    bool IsValid,
    string? ErrorMessage,
    FieldFilterCriterion? Criterion,
    string? SummaryLabel);

/// <summary>
/// 纯校验与摘要辅助：把主窗口自定义字段筛选的原始输入转换为 <see cref="FieldFilterCriterion"/>，
/// 供 UI 在应用筛选前给出错误提示与可读摘要。本类型不访问数据库，也不依赖 WPF。
/// </summary>
public static class FieldFilterInputValidator
{
    private const string FallbackFieldName = "属性";
    private const string DateFormat = "yyyy-MM-dd";

    private static readonly FieldFilterOperator[] TextOperators =
    [
        FieldFilterOperator.ContainsText,
        FieldFilterOperator.AttachedButEmpty,
        FieldFilterOperator.HasFieldAttached,
        FieldFilterOperator.IsMissing,
        FieldFilterOperator.UnitMissing
    ];

    private static readonly FieldFilterOperator[] NumberOperators =
    [
        FieldFilterOperator.NumberRange,
        FieldFilterOperator.AttachedButEmpty,
        FieldFilterOperator.HasFieldAttached,
        FieldFilterOperator.IsMissing,
        FieldFilterOperator.UnitMissing
    ];

    private static readonly FieldFilterOperator[] DateOperators =
    [
        FieldFilterOperator.DateRange,
        FieldFilterOperator.AttachedButEmpty,
        FieldFilterOperator.HasFieldAttached,
        FieldFilterOperator.IsMissing
    ];

    private static readonly FieldFilterOperator[] BooleanOperators =
    [
        FieldFilterOperator.EqualsBool,
        FieldFilterOperator.HasFieldAttached,
        FieldFilterOperator.IsMissing
    ];

    private static readonly FieldFilterOperator[] ChoiceOperators =
    [
        FieldFilterOperator.EqualsChoice,
        FieldFilterOperator.HasFieldAttached,
        FieldFilterOperator.IsMissing
    ];

    private static readonly FieldFilterOperator[] ReferenceOperators =
    [
        FieldFilterOperator.HasFieldAttached,
        FieldFilterOperator.IsMissing
    ];

    private static readonly FieldFilterOperator[] BasicOperators =
    [
        FieldFilterOperator.HasFieldAttached,
        FieldFilterOperator.IsMissing
    ];

    public static IReadOnlyList<FieldFilterOperator> GetApplicableOperators(FieldDataType dataType) => dataType switch
    {
        FieldDataType.Text or FieldDataType.Url => TextOperators,
        FieldDataType.Number or FieldDataType.NumberWithUnit or FieldDataType.NumberRange => NumberOperators,
        FieldDataType.Date => DateOperators,
        FieldDataType.Boolean => BooleanOperators,
        FieldDataType.SingleSelect or FieldDataType.MultiSelect => ChoiceOperators,
        FieldDataType.ObjectRef => ReferenceOperators,
        _ => BasicOperators
    };

    public static FieldFilterInputMode GetInputMode(FieldDataType dataType, FieldFilterOperator op) => op switch
    {
        FieldFilterOperator.ContainsText => FieldFilterInputMode.Text,
        FieldFilterOperator.EqualsChoice => FieldFilterInputMode.Choice,
        FieldFilterOperator.EqualsBool => FieldFilterInputMode.Bool,
        FieldFilterOperator.NumberRange => FieldFilterInputMode.NumberRange,
        FieldFilterOperator.DateRange => FieldFilterInputMode.DateRange,
        _ => FieldFilterInputMode.None
    };

    public static FieldFilterValidationResult Validate(
        long fieldId,
        string fieldName,
        FieldDataType dataType,
        FieldFilterOperator op,
        string? text,
        long? choiceId,
        string? choiceLabel,
        string? min,
        string? max,
        string? unit)
    {
        string name = string.IsNullOrWhiteSpace(fieldName) ? FallbackFieldName : fieldName.Trim();

        return op switch
        {
            FieldFilterOperator.ContainsText => ValidateText(fieldId, name, text),
            FieldFilterOperator.EqualsChoice => ValidateChoice(fieldId, name, choiceId, choiceLabel),
            FieldFilterOperator.EqualsBool => ValidateBool(fieldId, name, text),
            FieldFilterOperator.NumberRange => ValidateNumberRange(fieldId, name, dataType, min, max, unit),
            FieldFilterOperator.DateRange => ValidateDateRange(fieldId, name, min, max),
            _ => Valid(
                new FieldFilterCriterion(fieldId, op),
                $"{name} {DescribeValueFreeOperator(op)}")
        };
    }

    private static FieldFilterValidationResult ValidateText(long fieldId, string name, string? text)
    {
        string trimmed = text?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
        {
            return Fail("请输入要包含的文本");
        }

        return Valid(
            new FieldFilterCriterion(fieldId, FieldFilterOperator.ContainsText, TextValue: trimmed),
            $"{name} 包含「{trimmed}」");
    }

    private static FieldFilterValidationResult ValidateChoice(long fieldId, string name, long? choiceId, string? choiceLabel)
    {
        if (choiceId is not long id || id <= 0)
        {
            return Fail("请选择一个选项");
        }

        string? label = string.IsNullOrWhiteSpace(choiceLabel) ? null : choiceLabel.Trim();
        return Valid(
            new FieldFilterCriterion(fieldId, FieldFilterOperator.EqualsChoice, ChoiceId: id),
            $"{name} 为「{label ?? $"#{id}"}」");
    }

    private static FieldFilterValidationResult ValidateBool(long fieldId, string name, string? text)
    {
        bool? parsed = (text?.Trim().ToLowerInvariant()) switch
        {
            "是" or "true" or "1" => true,
            "否" or "false" or "0" => false,
            _ => null
        };

        if (parsed is not bool value)
        {
            return Fail("请选择「是」或「否」");
        }

        return Valid(
            new FieldFilterCriterion(fieldId, FieldFilterOperator.EqualsBool, BoolValue: value),
            $"{name} 为「{(value ? "是" : "否")}」");
    }

    private static FieldFilterValidationResult ValidateNumberRange(
        long fieldId,
        string name,
        FieldDataType dataType,
        string? min,
        string? max,
        string? unit)
    {
        string minText = min?.Trim() ?? string.Empty;
        string maxText = max?.Trim() ?? string.Empty;
        if (minText.Length == 0 && maxText.Length == 0)
        {
            return Fail("请至少填写最小值或最大值");
        }

        double? minValue = null;
        if (minText.Length > 0)
        {
            if (!TryParseNumber(minText, out double parsedMin))
            {
                return Fail("最小值必须是数字");
            }

            minValue = parsedMin;
        }

        double? maxValue = null;
        if (maxText.Length > 0)
        {
            if (!TryParseNumber(maxText, out double parsedMax))
            {
                return Fail("最大值必须是数字");
            }

            maxValue = parsedMax;
        }

        if (minValue is double lower && maxValue is double upper && lower > upper)
        {
            return Fail("最大值须大于或等于最小值");
        }

        string? unitText = null;
        if (dataType is FieldDataType.NumberWithUnit or FieldDataType.NumberRange)
        {
            string trimmedUnit = unit?.Trim() ?? string.Empty;
            unitText = trimmedUnit.Length == 0 ? null : trimmedUnit;
        }

        string unitSuffix = unitText is null ? string.Empty : $" {unitText}";
        string summary;
        if (minValue is double minBound && maxValue is double maxBound)
        {
            summary = $"{name} {FormatNumber(minBound)} ~ {FormatNumber(maxBound)}{unitSuffix}";
        }
        else if (minValue is double onlyMin)
        {
            summary = $"{name} ≥ {FormatNumber(onlyMin)}{unitSuffix}";
        }
        else
        {
            summary = $"{name} ≤ {FormatNumber(maxValue!.Value)}{unitSuffix}";
        }

        return Valid(
            new FieldFilterCriterion(
                fieldId,
                FieldFilterOperator.NumberRange,
                NumberMin: minValue,
                NumberMax: maxValue,
                UnitText: unitText),
            summary);
    }

    private static FieldFilterValidationResult ValidateDateRange(long fieldId, string name, string? min, string? max)
    {
        string fromText = min?.Trim() ?? string.Empty;
        string toText = max?.Trim() ?? string.Empty;
        if (fromText.Length == 0 && toText.Length == 0)
        {
            return Fail("请至少填写起始日期或结束日期");
        }

        DateTime? from = null;
        if (fromText.Length > 0)
        {
            if (!TryParseDate(fromText, out DateTime parsedFrom))
            {
                return Fail("请按年、月、日填写日期，例如 2026-03-15");
            }

            from = parsedFrom.Date;
        }

        DateTime? to = null;
        if (toText.Length > 0)
        {
            if (!TryParseDate(toText, out DateTime parsedTo))
            {
                return Fail("请按年、月、日填写日期，例如 2026-03-15");
            }

            to = parsedTo.Date;
        }

        if (from is DateTime fromDate && to is DateTime toDate && fromDate > toDate)
        {
            return Fail("结束日期须晚于或等于起始日期");
        }

        string? dateFrom = from?.ToString(DateFormat, CultureInfo.InvariantCulture);
        string? dateTo = to?.ToString(DateFormat, CultureInfo.InvariantCulture);

        string summary;
        if (dateFrom is not null && dateTo is not null)
        {
            summary = $"{name} {dateFrom} ~ {dateTo}";
        }
        else if (dateFrom is not null)
        {
            summary = $"{name} ≥ {dateFrom}";
        }
        else
        {
            summary = $"{name} ≤ {dateTo}";
        }

        return Valid(
            new FieldFilterCriterion(
                fieldId,
                FieldFilterOperator.DateRange,
                DateFrom: dateFrom,
                DateTo: dateTo),
            summary);
    }

    private static bool TryParseNumber(string raw, out double value)
        => StrictNumericParser.TryParseDouble(raw, out value);

    private static bool TryParseDate(string raw, out DateTime value)
    {
        return DateTime.TryParseExact(raw, DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out value)
            || DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    private static string FormatNumber(double value) => value.ToString("G", CultureInfo.InvariantCulture);

    private static string DescribeValueFreeOperator(FieldFilterOperator op) => op switch
    {
        FieldFilterOperator.AttachedButEmpty => "已添加但未填写",
        FieldFilterOperator.HasFieldAttached => "已添加此属性",
        FieldFilterOperator.IsMissing => "未填写（含未添加）",
        FieldFilterOperator.UnitMissing => "未填写单位",
        FieldFilterOperator.ReferencesObject => "引用指定记录",
        _ => "已设置筛选条件"
    };

    private static FieldFilterValidationResult Valid(FieldFilterCriterion criterion, string summary) =>
        new(true, null, criterion, summary);

    private static FieldFilterValidationResult Fail(string message) =>
        new(false, message, null, null);
}
