using SciFile.App.ViewModels;
using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

/// <summary>属性筛选草稿到条件的纯转换：多选字段的多个选项展开为多条「等于选项」条件，彼此 AND。</summary>
public static class AppliedFieldFilterFactory
{
    public static IReadOnlyList<AppliedFieldFilter> ExpandChoices(
        long fieldId,
        string fieldName,
        FieldDataType dataType,
        IReadOnlyList<FieldChoiceDto> choices)
    {
        ArgumentNullException.ThrowIfNull(choices);
        if (dataType != FieldDataType.MultiSelect || choices.Count == 0)
        {
            return [];
        }

        var filters = new List<AppliedFieldFilter>(choices.Count);
        foreach (FieldChoiceDto choice in choices)
        {
            filters.Add(new AppliedFieldFilter(
                fieldName,
                new FieldFilterCriterion(fieldId, FieldFilterOperator.EqualsChoice, ChoiceId: choice.Id),
                fieldName + " 为「" + choice.Label + "」"));
        }

        return filters;
    }
}
