using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

/// <summary>模板默认值所需的字段事实：只描述保存要用的数据，不依赖 ViewModel 或控件。</summary>
public readonly record struct TemplateFieldInput(
    long FieldId,
    FieldDataType DataType,
    bool HasUnit,
    string? UnitText,
    FieldDraft? ValueDraft = null);

/// <summary>
/// 「存为新模板」的默认值规则：数值与范围属性永远只记单位，数字、范围上下限和原始文本永不进入模板；
/// 其它类型仅在勾选「保存非数值属性的当前值为默认值」时保存当前值。
/// </summary>
public static class TemplateSpecBuilder
{
    public static IReadOnlyList<TemplateFieldSpec> Build(
        IEnumerable<TemplateFieldInput> fields,
        bool includeCurrentValues,
        bool includeUnits)
    {
        ArgumentNullException.ThrowIfNull(fields);

        var specs = new List<TemplateFieldSpec>();
        var seen = new HashSet<long>();
        foreach (TemplateFieldInput field in fields)
        {
            if (!seen.Add(field.FieldId))
            {
                continue;
            }

            TemplateFieldDefaultDto? defaultValue = null;
            if (IsNumericField(field.DataType))
            {
                if (includeUnits && field.HasUnit && !string.IsNullOrWhiteSpace(field.UnitText))
                {
                    defaultValue = new TemplateFieldDefaultDto(UnitText: field.UnitText.Trim());
                }
            }
            else if (includeCurrentValues && field.ValueDraft is { } draft)
            {
                defaultValue = TemplateDefaultFactory.Build(draft);
            }

            specs.Add(new TemplateFieldSpec(field.FieldId, defaultValue));
        }

        return specs;
    }

    private static bool IsNumericField(FieldDataType type) =>
        type is FieldDataType.Number or FieldDataType.NumberWithUnit or FieldDataType.NumberRange;
}
