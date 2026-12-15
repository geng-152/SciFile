namespace SciFile.Core.Domain;

/// <summary>
/// 模板默认值只保存已提交的展示值；数值与单位不进入默认值，保持模板留空、填写时再录入的既有语义。
/// 是否保留该语义需单独评审，本类只负责把它固定成可测试的规则。
/// </summary>
public static class TemplateDefaultFactory
{
    public static TemplateFieldDefaultDto? Build(FieldDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);

        if (draft.DataType == FieldDataType.SingleSelect)
        {
            return draft.SelectedChoiceId is long choiceId ? new TemplateFieldDefaultDto(ChoiceId: choiceId) : null;
        }

        if (draft.DataType == FieldDataType.MultiSelect)
        {
            long[] ids = (draft.MultiChoiceIds ?? Array.Empty<long>()).ToArray();
            return ids.Length == 0 ? null : new TemplateFieldDefaultDto(MultiChoiceIds: ids);
        }

        if (draft.DataType == FieldDataType.Boolean)
        {
            bool? parsed = FieldValueInputFactory.ParseBoolean(draft.ValueText);
            return parsed is bool value ? new TemplateFieldDefaultDto(BoolValue: value) : null;
        }

        if (draft.DataType is FieldDataType.Date or FieldDataType.DateTime)
        {
            return string.IsNullOrWhiteSpace(draft.ValueText) ? null : new TemplateFieldDefaultDto(DateValue: draft.ValueText.Trim());
        }

        return string.IsNullOrWhiteSpace(draft.ValueText) ? null : new TemplateFieldDefaultDto(TextValue: draft.ValueText.Trim());
    }
}
