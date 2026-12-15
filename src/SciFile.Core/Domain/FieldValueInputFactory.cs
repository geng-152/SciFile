namespace SciFile.Core.Domain;

/// <summary>
/// 把一条属性草稿转换为单写队列使用的写入参数。
/// 空值代表“清空该属性”，文本解析失败时保留单位但不写入数值，行为与界面确认路径一致。
/// </summary>
public static class FieldValueInputFactory
{
    public static IReadOnlyList<FieldValueSaveInput> BuildAll(IEnumerable<FieldDraft> drafts)
        => drafts.Select(Build).ToList();

    public static FieldValueSaveInput Build(FieldDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);
        long fieldId = draft.FieldId;

        if (draft.DataType == FieldDataType.SingleSelect)
        {
            return new FieldValueSaveInput(fieldId, ChoiceId: draft.SelectedChoiceId is > 0 ? draft.SelectedChoiceId : null);
        }

        if (draft.DataType == FieldDataType.MultiSelect)
        {
            return new FieldValueSaveInput(fieldId, MultiChoiceIds: (draft.MultiChoiceIds ?? Array.Empty<long>()).ToList());
        }

        if (draft.DataType == FieldDataType.ObjectRef)
        {
            return new FieldValueSaveInput(fieldId, ObjectRefTargetIds: (draft.ObjectRefTargetIds ?? Array.Empty<long>()).ToArray());
        }

        string valueText = draft.ValueText ?? string.Empty;
        string unitText = draft.UnitText ?? string.Empty;

        if (draft.DataType == FieldDataType.NumberRange)
        {
            bool minOk = StrictNumericParser.TryParseDouble(draft.RangeMinText, out double minVal);
            bool maxOk = StrictNumericParser.TryParseDouble(draft.RangeMaxText, out double maxVal);
            string? unit = string.IsNullOrWhiteSpace(unitText) ? null : unitText.Trim();
            if (!minOk && !maxOk && unit is null)
            {
                return new FieldValueSaveInput(fieldId);
            }

            string rawText = (minOk, maxOk) switch
            {
                (true, true) => $"{draft.RangeMinText.Trim()} ~ {draft.RangeMaxText.Trim()}",
                (true, false) => draft.RangeMinText.Trim(),
                (false, true) => draft.RangeMaxText.Trim(),
                _ => string.Empty
            };
            return new FieldValueSaveInput(
                fieldId,
                RawText: string.IsNullOrEmpty(rawText) ? null : rawText,
                NumberValue: minOk ? minVal : null,
                NumberMaxValue: maxOk ? maxVal : null,
                UnitText: unit);
        }

        if (string.IsNullOrWhiteSpace(valueText) && string.IsNullOrWhiteSpace(unitText))
        {
            return new FieldValueSaveInput(fieldId);
        }

        if (draft.DataType is FieldDataType.Number or FieldDataType.NumberWithUnit)
        {
            bool hasNumber = StrictNumericParser.TryParseDouble(valueText, out double numberValue);
            return new FieldValueSaveInput(
                fieldId,
                RawText: hasNumber ? valueText.Trim() : null,
                NumberValue: hasNumber ? numberValue : null,
                UnitText: string.IsNullOrWhiteSpace(unitText) ? null : unitText.Trim());
        }

        if (draft.DataType == FieldDataType.Boolean)
        {
            return new FieldValueSaveInput(fieldId, TextValue: valueText.Trim(), BoolValue: ParseBoolean(valueText));
        }

        if (draft.DataType is FieldDataType.Date or FieldDataType.DateTime)
        {
            return new FieldValueSaveInput(fieldId, DateValue: valueText.Trim());
        }

        return new FieldValueSaveInput(fieldId, TextValue: valueText.Trim());
    }

    /// <summary>界面允许的中英文与 0/1 写法；其余输入一律视为未填写，不猜测用户意图。</summary>
    public static bool? ParseBoolean(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "1" or "true" or "是" or "yes" => true,
        "0" or "false" or "否" or "no" => false,
        _ => null
    };
}
