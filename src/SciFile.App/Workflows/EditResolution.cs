using SciFile.App.Dialogs;
using SciFile.Core.Domain;
using SciFile.Core.Services;

namespace SciFile.App.Workflows;

internal static class EditResolution
{
    internal static async Task<MetadataChange> SaveAsync(MetadataService metadata, ObjectMetadataSnapshot basis,
        string? note, IReadOnlyList<FieldValueSaveInput> values, bool interactive = true)
    {
        while (true)
        {
            try { return await metadata.SaveEditAsync(basis, note, values); }
            catch (MetadataConflictException conflict) when (interactive)
            {
                if (conflict.SummaryChanged) note = ResolveNote(conflict, note!);
                var fields = values.ToList();
                foreach (long id in conflict.FieldIds)
                {
                    var field = (await metadata.GetFieldDefinitionsAsync(includeDisabled: true)).Single(f => f.Id == id);
                    int index = fields.FindIndex(f => f.FieldId == id);
                    var saved = conflict.Current.Field(id);
                    var draft = fields[index];
                    var dialog = new EditConflictDialog($"属性「{field.Name}」", Display(saved, field),
                        Display(draft, field), field.DataType == FieldDataType.Text);
                    if (dialog.ShowDialog() != true) throw;
                    if (dialog.Choice == EditChoice.Saved) fields.RemoveAt(index);
                    if (dialog.Choice == EditChoice.Merge)
                        fields[index] = MetadataService.ParseCellInput(field, dialog.Merged);
                }
                values = fields;
                basis = conflict.Current;
                // The next transaction checks the version shown in the dialog again.
            }
        }
    }

    internal static string ResolveNote(MetadataConflictException conflict, string draft)
    {
        var dialog = new EditConflictDialog("笔记", conflict.Current.Summary, draft, true);
        if (dialog.ShowDialog() != true) throw conflict;
        return dialog.Choice switch
        {
            EditChoice.Saved => conflict.Current.Summary,
            EditChoice.Draft => draft,
            _ => dialog.Merged
        };
    }

    private static string Display(FieldValueSaveInput? value, FieldDefinitionDto field)
    {
        if (value is null) return "（未添加此属性）";
        string Choice(long id) => field.Choices.FirstOrDefault(c => c.Id == id)?.Label ?? $"#{id}";
        if (value.MultiChoiceIds is { Count: > 0 } ids) return string.Join("、", ids.Select(Choice));
        if (value.ChoiceId is long id) return Choice(id);
        if (value.ObjectRefTargetIds is { Count: > 0 } refs) return string.Join("、", refs.Select(r => $"#{r}"));
        string text = value.RawText ?? value.TextValue ?? value.DateValue ?? value.BoolValue?.ToString() ??
            (value.NumberMaxValue is double max ? $"{value.NumberValue} ～ {max}" : value.NumberValue?.ToString()) ?? "";
        return value.UnitText is null ? text : $"{text} {value.UnitText}";
    }
}
