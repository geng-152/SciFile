using System.Globalization;
using System.Text.RegularExpressions;

namespace SciFile.Core.Domain;

public enum FieldDataType
{
    Text,
    Number,
    NumberWithUnit,
    Date,
    DateTime,
    Boolean,
    SingleSelect,
    MultiSelect,
    Url,
    ObjectRef,
    NumberRange
}

public static class FieldDataTypeHelper
{
    public static string ToDisplayLabel(FieldDataType type) => type switch
    {
        FieldDataType.Text => "文本",
        FieldDataType.Number or FieldDataType.NumberWithUnit => "数值",
        FieldDataType.NumberRange => "数值范围",
        FieldDataType.Date or FieldDataType.DateTime => "日期",
        FieldDataType.Boolean => "是/否",
        FieldDataType.SingleSelect => "单选",
        FieldDataType.MultiSelect => "多选",
        FieldDataType.Url => "网址",
        FieldDataType.ObjectRef => "关联对象",
        _ => "文本"
    };
}

/// <summary>
/// 严格数值解析：允许正负号、小数点与科学计数法（e/E），拒绝任何非数字文本、NaN 或 Infinity。
/// </summary>
public static class StrictNumericParser
{
    private static readonly Regex CompletedNumberRegex = new(
        @"^[+-]?(?:\d+(?:\.\d*)?|\.\d+)(?:[eE][+-]?\d+)?$",
        RegexOptions.Compiled);

    private static readonly Regex IntermediateTypingRegex = new(
        @"^[+-]?(?:\d*(?:\.\d*)?)?(?:[eE][+-]?\d*)?$",
        RegexOptions.Compiled);

    public static bool TryParseDouble(string? raw, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        string trimmed = raw.Trim();
        if (!CompletedNumberRegex.IsMatch(trimmed))
        {
            return false;
        }

        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value) &&
               double.IsFinite(value);
    }

    public static bool IsValidTypingInput(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        string trimmed = raw.Trim();
        return IntermediateTypingRegex.IsMatch(trimmed);
    }
}

public sealed record FieldChoiceDto(
    long Id,
    string Guid,
    long FieldId,
    string Label,
    int SortOrder,
    bool IsDisabled);

public sealed record ObjectRefFieldConfig(
    bool AllowMultiple = true,
    IReadOnlyList<ObjectKind>? AllowedKinds = null);

public sealed record ObjectRefTargetDto(
    long ObjectId,
    string Guid,
    ObjectKind Kind,
    string DisplayName,
    string SubText,
    RecordStatus RecordStatus);

public sealed record ReverseReferenceView(
    long SourceObjectId,
    string SourceGuid,
    ObjectKind SourceKind,
    string SourceName,
    string SourceSubText,
    RecordStatus SourceRecordStatus,
    long FieldId,
    string FieldName);

public sealed record FieldDefinitionDto(
    long Id,
    string Guid,
    string Name,
    FieldDataType DataType,
    IReadOnlyList<FieldChoiceDto> Choices,
    string? FormatConfigJson = null);

public sealed record FieldValueDto(
    long FieldId,
    string FieldName,
    FieldDataType DataType,
    string? TextValue,
    string? RawText,
    double? NumberValue,
    string? UnitText,
    bool? BoolValue,
    string? DateValue,
    long? ChoiceId,
    IReadOnlyList<long> MultiChoiceIds,
    IReadOnlyList<ObjectRefTargetDto>? ObjectRefs = null,
    double? NumberMaxValue = null);

public sealed record FieldValueSaveInput(
    long FieldId,
    string? TextValue = null,
    string? RawText = null,
    double? NumberValue = null,
    string? UnitText = null,
    bool? BoolValue = null,
    string? DateValue = null,
    long? ChoiceId = null,
    IReadOnlyList<long>? MultiChoiceIds = null,
    IReadOnlyList<long>? ObjectRefTargetIds = null,
    double? NumberMaxValue = null);

public sealed record TagDto(
    long Id,
    string Guid,
    string Name,
    string ColorHex,
    long? ParentId = null,
    string HierarchyPath = "");

public sealed record CommentDto(
    long Id,
    string Guid,
    long ObjectId,
    string Content,
    long CreatedAt,
    long UpdatedAt);

public sealed record TemplateFieldDefaultDto(
    string? TextValue = null,
    string? RawText = null,
    double? NumberValue = null,
    double? NumberMaxValue = null,
    string? UnitText = null,
    bool? BoolValue = null,
    string? DateValue = null,
    long? ChoiceId = null,
    IReadOnlyList<long>? MultiChoiceIds = null);

public sealed record TemplateFieldSpec(
    long FieldId,
    TemplateFieldDefaultDto? DefaultValue = null,
    string? HintText = null);

public sealed record TemplateDto(
    long Id,
    string Guid,
    string Name,
    string Description,
    IReadOnlyList<long> FieldIds,
    IReadOnlyList<TemplateFieldSpec>? FieldSpecs = null);

public sealed record FileLinkView(
    long LinkId,
    string LinkGuid,
    long PeerObjectId,
    string PeerGuid,
    string PeerName,
    string PeerDisplayPath,
    long PeerRevision,
    long ReviewedPeerRevision,
    string Note)
{
    public bool HasUnreviewedChange => PeerRevision > ReviewedPeerRevision;
}

public sealed record ObjectDetailDto(
    long ObjectId,
    string Guid,
    string Summary,
    long UpdatedAt,
    IReadOnlyList<FieldValueDto> FieldValues,
    IReadOnlyList<TagDto> Tags,
    IReadOnlyList<CommentDto> Comments,
    IReadOnlyList<FileLinkView> Links,
    ObjectKind Kind = ObjectKind.File,
    string DisplayName = "",
    string EntityCode = "",
    IReadOnlyList<ReverseReferenceView>? ReverseReferences = null);

public enum BatchFieldEditMode
{
    Keep,
    Set,
    Clear
}

public sealed record BatchFieldInspection(
    long FieldId,
    string FieldName,
    FieldDataType DataType,
    bool HasMultipleValues,
    string CommonDisplayText,
    FieldValueDto? CommonValue,
    IReadOnlyList<FieldChoiceDto> Choices);

public sealed record BatchEditInspection(
    int TargetCount,
    bool SummaryHasMultipleValues,
    string CommonSummary,
    IReadOnlyList<BatchFieldInspection> Fields);

public sealed record BatchFieldEditItem(
    long FieldId,
    BatchFieldEditMode Mode,
    FieldValueSaveInput? Value = null);

public sealed record BatchCommitReport(
    int TotalTargets,
    int CommittedCount,
    IReadOnlyList<long> FailedObjectIds,
    string? ErrorMessage = null);

public sealed record FieldUsageStats(
    long FieldId,
    string Guid,
    string Name,
    FieldDataType DataType,
    bool IsDisabled,
    int ObjectCount,
    int TemplateCount,
    IReadOnlyList<FieldChoiceDto> Choices,
    string? FormatConfigJson = null);

public sealed record TagUsageStats(
    long TagId,
    string Guid,
    string Name,
    string ColorHex,
    int ObjectCount,
    long? ParentId = null,
    string HierarchyPath = "");
