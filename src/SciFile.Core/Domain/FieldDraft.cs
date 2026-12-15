namespace SciFile.Core.Domain;

/// <summary>
/// 行内属性草稿的无 UI 形态：只承载已解析的输入文本、已选选项与对象引用目标，
/// 供写入参数与模板默认值两个工厂共用；本身不触发任何持久化。
/// </summary>
public sealed record FieldDraft(
    long FieldId,
    FieldDataType DataType,
    string ValueText = "",
    string UnitText = "",
    string RangeMinText = "",
    string RangeMaxText = "",
    long? SelectedChoiceId = null,
    IReadOnlyList<long>? MultiChoiceIds = null,
    IReadOnlyList<long>? ObjectRefTargetIds = null);
