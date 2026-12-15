using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SciFile.App.Presentation;
using SciFile.App.Workflows;
using SciFile.App.Services;
using SciFile.Core.Domain;
using SciFile.Core.Scanning;
using SciFile.Core.Search;
using SciFile.Core.Services;


namespace SciFile.App.ViewModels;

public sealed partial class MainViewModel
{
    private static List<FieldValueSaveInput> BuildFieldValueSaveInputsForDraft(
        IEnumerable<EditableFieldViewModel> editors, EditableFieldViewModel draftEditor)
        => editors.Select(editor => FieldValueInputFactory.Build(editor.ToDraft(ReferenceEquals(editor, draftEditor)))).ToList();

    private EditableFieldViewModel CreateEditableFieldEditor(
        long fieldId,
        string fieldName,
        FieldDataType dataType,
        string valueText,
        string unitText,
        IReadOnlyList<FieldChoiceDto>? choices = null,
        long? selectedChoiceId = null,
        IReadOnlyList<long>? multiChoiceIds = null,
        string? formatConfigJson = null,
        IReadOnlyList<ObjectRefTargetDto>? objectRefs = null,
        string rangeMinText = "",
        string rangeMaxText = "")
    {
        string resolvedUnit = unitText;
        if (string.IsNullOrEmpty(resolvedUnit) &&
            string.IsNullOrEmpty(valueText) &&
            string.IsNullOrEmpty(rangeMinText) &&
            string.IsNullOrEmpty(rangeMaxText) &&
            dataType is FieldDataType.NumberWithUnit or FieldDataType.NumberRange)
        {
            resolvedUnit = MetadataService.ParseDefaultUnit(formatConfigJson) ?? string.Empty;
        }

        var editor = new EditableFieldViewModel
        {
            FieldId = fieldId,
            IsNewlyCreated = _newFieldIds.Contains(fieldId),
            FieldName = fieldName,
            DataType = dataType,
            FormatConfigJson = formatConfigJson,
            UnitSuggestionsProvider = () => UnitSuggestions,
            DraftChangedCallback = NotifyFieldDraftChanged,
            ValueText = valueText,
            RangeMinText = rangeMinText,
            RangeMaxText = rangeMaxText,
            UnitText = resolvedUnit
        };

        if (objectRefs is { Count: > 0 })
        {
            editor.ReplaceObjectRefs(objectRefs);
        }

        if (choices is not null)
        {
            foreach (FieldChoiceDto c in choices)
            {
                var opt = new FieldChoiceOptionViewModel
                {
                    ChoiceId = c.Id,
                    Label = c.Label,
                    IsSelected = multiChoiceIds?.Contains(c.Id) == true
                };
                editor.Choices.Add(opt);
                if (selectedChoiceId == c.Id)
                {
                    editor.SelectedChoice = opt;
                }
            }
        }

        editor.RefreshDisplaySummary();
        return editor;
    }

    [RelayCommand]
    private async Task DetachFieldFromSelectedAsync(EditableFieldViewModel? editor)
    {
        if (_metadata is not { } metadata || IsReadOnly || editor is null || SelectedItem is not { IsPersistedRecord: true } item)
        {
            return;
        }

        if (!_activeFieldCommit.IsCompleted) await _activeFieldCommit;
        if (ReferenceEquals(_activeFieldEditor, editor))
        {
            EndFieldEdit(editor, cancel: true, announce: false);
        }

        if (!await FlushPendingDetailSaveAsync()) return;
        if (!ReferenceEquals(SelectedItem, item)) return;
        bool cancelCreation = _newFieldIds.Contains(editor.FieldId);
        MetadataChange? change = null;
        var editors = FieldEditors;
        int index = editors.IndexOf(editor);
        if (index < 0) return;
        editors.RemoveAt(index);
        try
        {
            if (cancelCreation) await metadata.CancelCreatedFieldAsync(item.ObjectId, editor.FieldId);
            else await metadata.DetachFieldFromObjectAsync(item.ObjectId, editor.FieldId, onCommitted: c => change = c);
        }
        catch (Exception ex)
        {
            editors.Insert(Math.Min(index, editors.Count), editor);
            StatusText = $"移除属性失败：{FailureText.Describe(ex)}";
            return;
        }
        if (_undo is not null && change is not null)
        {
            _undo.Record($"从“{item.Name}”移除属性 {editor.FieldName}", change);
            NotifyUndoStateChanged();
        }
        item.FieldCells[editor.FieldId] = string.Empty;
        if (cancelCreation)
        {
            _newFieldIds.Remove(editor.FieldId);
            await ReloadGlobalFieldsAndUnitsAsync();
            await RefreshDeletedMetadataFiltersAsync();
        }
        StatusText = cancelCreation ? $"已撤销新建属性：{editor.FieldName}" : $"已从“{item.Name}”移除属性：{editor.FieldName}";
    }

    [RelayCommand]
    private async Task AddFieldAsync(FieldDefinitionDto? field)
    {
        if (_metadata is not { } metadata || IsReadOnly || SelectedItem is not { IsPersistedRecord: true } item)
        {
            return;
        }

        string input = FieldInput;
        string name = input.Trim();
        if (field is null)
        {
            if (name.Length == 0)
            {
                return;
            }

            var matches = GlobalFields.Where(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matches.Length > 1)
            {
                StatusText = "有多个同名属性，请从列表中选择要使用的属性。";
                return;
            }
            field = matches.SingleOrDefault();
        }

        if (field is not null && FieldEditors.Any(editor => editor.FieldId == field.Id))
        {
            FieldInput = string.Empty;
            StatusText = $"这条记录已添加此属性：{field.Name}";
            return;
        }

        bool creating = field is null;
        FieldDataType type = field?.DataType ?? NewFieldType;
        if (!await TryLeaveFieldEditAsync() || !ReferenceEquals(SelectedItem, item)) return;
        if (!await FlushPendingDetailSaveAsync()) return;
        if (!ReferenceEquals(SelectedItem, item)) return;

        long fieldId;
        if (creating)
        {
            fieldId = await metadata.CreateAndAttachFieldDefinitionAsync(item.ObjectId, name, type);
        }
        else
        {
            fieldId = field!.Id;
            await metadata.AttachFieldToObjectAsync(item.ObjectId, fieldId);
        }
        if (ReferenceEquals(SelectedItem, item))
        {
            if (creating) _newFieldIds.Add(fieldId);
            var editor = FieldEditors.FirstOrDefault(editor => editor.FieldId == fieldId);
            if (editor is null)
            {
                editor = CreateEditableFieldEditor(fieldId, field?.Name ?? name, type, string.Empty, string.Empty,
                    field?.Choices, formatConfigJson: field?.FormatConfigJson);
                FieldEditors.Add(editor);
                _detailEditing.Attached(editor);
            }
            if (FieldInput == input)
            {
                FieldInput = string.Empty;
            }
            if (creating) await BeginFieldEditAsync(editor);
        }

        if (creating) await ReloadGlobalFieldsAndUnitsAsync();
        StatusText = $"已添加属性：{field?.Name ?? name}";
    }

    [RelayCommand]
    private async Task AddChoiceToFieldAsync(EditableFieldViewModel? editor)
    {
        if (_metadata is null || editor is null || string.IsNullOrWhiteSpace(editor.NewChoiceText))
        {
            return;
        }

        if (!ReferenceEquals(_activeFieldEditor, editor) && !await BeginFieldEditAsync(editor))
        {
            return;
        }

        // 行内新选项先作为草稿保留：确认属性时才创建项目公共选项，Esc 不会留下新选项。
        string label = editor.NewChoiceText.Trim();
        FieldChoiceOptionViewModel? opt = editor.Choices.FirstOrDefault(c =>
            string.Equals(c.Label, label, StringComparison.OrdinalIgnoreCase));
        if (opt is null)
        {
            opt = new FieldChoiceOptionViewModel { ChoiceId = 0, Label = label };
            editor.Choices.Add(opt);
        }

        opt.IsSelectedDraft = true;
        if (editor.IsSingleSelect)
        {
            editor.EditSelectedChoice = opt;
        }

        editor.NewChoiceText = string.Empty;
        NotifyFieldDraftChanged();
        StatusText = $"新选项「{label}」将在确认属性时创建";
    }

    [RelayCommand]
    private async Task AddTagAsync(TagDto? tag)
    {
        if (_metadata is not { } metadata || IsReadOnly || SelectedItem is not { IsPersistedRecord: true } item)
        {
            return;
        }

        string input = TagInput;
        string name = input.Trim();
        if (tag is null)
        {
            if (name.Length == 0)
            {
                return;
            }

            var matches = AvailableTags.Where(t => IsExactTagMatch(t, name)).ToArray();
            if (matches.Length > 1)
            {
                StatusText = "有多个同名标签，请根据上级标签从列表中选择。";
                return;
            }
            tag = matches.SingleOrDefault();
        }

        if (tag is not null && ObjectTags.Any(existing => existing.Id == tag.Id))
        {
            TagInput = string.Empty;
            StatusText = $"当前记录已有标签：{tag.HierarchyPath}";
            return;
        }

        if (!await FlushPendingDetailSaveAsync()) return;
        MetadataChange? change = null;
        try
        {
            if (tag is null)
            {
                var createdIds = await metadata.AddTagTrackingCreationAsync(item.ObjectId, name, onCommitted: c => change = c);
                if (ReferenceEquals(SelectedItem, item)) _newTagIds.UnionWith(createdIds);
            }
            else
            {
                await metadata.AddTagByIdToObjectAsync(item.ObjectId, tag.Id, onCommitted: c => change = c);
            }
        }
        catch (Exception ex)
        {
            StatusText = $"添加标签失败：{FailureText.Describe(ex)}";
            return;
        }
        string label = tag?.HierarchyPath ?? name;
        if (_undo is not null && change is not null)
        {
            _undo.Record($"添加标签 {label}", change);
            NotifyUndoStateChanged();
        }
        ObjectDetailDto? detail = await metadata.GetObjectDetailAsync(item.ObjectId);
        if (ReferenceEquals(SelectedItem, item) && detail is not null)
        {
            ObjectTags = new ObservableCollection<TagDto>(detail.Tags);
            if (TagInput == input)
            {
                TagInput = string.Empty;
            }
        }
        await ReloadFilterOptionsAsync();
        StatusText = $"已添加标签：{label}";
    }

    public async Task CancelNewTagAsync(TagDto? tag = null)
    {
        FileItemViewModel? item = SelectedItem;
        if (AddTagCommand.ExecutionTask is { IsCompleted: false } saving) await saving;
        if (!ReferenceEquals(SelectedItem, item)) return;

        tag ??= ObjectTags.Where(candidate => _newTagIds.Contains(candidate.Id)).MaxBy(candidate => candidate.Id);
        if (tag is not null && _newTagIds.Contains(tag.Id) && RemoveTagCommand.CanExecute(tag))
            await RemoveTagCommand.ExecuteAsync(tag);
    }

    [RelayCommand]
    private async Task RemoveTagAsync(TagDto? tag)
    {
        if (_metadata is not { } metadata || IsReadOnly || tag is null || SelectedItem is not { IsPersistedRecord: true } item)
        {
            return;
        }

        if (AddTagCommand.ExecutionTask is { IsCompleted: false } saving) await saving;
        if (!ReferenceEquals(SelectedItem, item)) return;
        bool cancelCreation = _newTagIds.Contains(tag.Id);
        if (!await FlushPendingDetailSaveAsync()) return;
        MetadataChange? change = null;
        try
        {
            if (cancelCreation) await metadata.CancelCreatedTagAsync(item.ObjectId, tag.Id, _newTagIds);
            else await metadata.RemoveTagFromObjectAsync(item.ObjectId, tag.Id, onCommitted: c => change = c);
        }
        catch (Exception ex)
        {
            StatusText = $"移除标签失败：{FailureText.Describe(ex)}";
            return;
        }
        if (_undo is not null && change is not null)
        {
            _undo.Record($"移除标签 {tag.Name}", change);
            NotifyUndoStateChanged();
        }

        if (ReferenceEquals(SelectedItem, item))
        {
            _newTagIds.Remove(tag.Id);
            var linked = ObjectTags.SingleOrDefault(existing => existing.Id == tag.Id);
            if (linked is not null) ObjectTags.Remove(linked);
        }
        await ReloadFilterOptionsAsync();
        if (cancelCreation) await RefreshDeletedMetadataFiltersAsync();
        StatusText = cancelCreation ? $"已撤销新建标签：{tag.Name}" : $"已从“{item.Name}”移除标签：{tag.Name}";
    }
    [RelayCommand]
    private async Task AddCommentAsync()
    {
        if (_metadata is null || SelectedItem is not { IsPersistedRecord: true } item || string.IsNullOrWhiteSpace(NewCommentText))
        {
            return;
        }

        string comment = NewCommentText;
        if (!await FlushPendingDetailSaveAsync()) return;
        await _metadata.AddCommentAsync(item.ObjectId, comment);
        if (_commentDrafts.TryGetValue(item.Guid, out string? draft) && draft == comment)
        {
            _commentDrafts.Remove(item.Guid);
        }
        if (SelectedItem?.Guid == item.Guid && NewCommentText == comment)
        {
            NewCommentText = string.Empty;
        }
        await LoadSelectedDetailAsync(item);
        StatusText = $"已添加批注：{item.Name}";
    }

    [RelayCommand]
    private async Task SaveAsTemplateAsync()
    {
        if (_metadata is null || string.IsNullOrWhiteSpace(NewTemplateName))
        {
            return;
        }

        List<long> fieldIds = FieldEditors.Select(f => f.FieldId).ToList();
        if (fieldIds.Count == 0)
        {
            StatusText = "当前没有可保存的自定义属性";
            return;
        }

        long id = await _metadata.SaveAsTemplateAsync(NewTemplateName, fieldIds);
        NewTemplateName = string.Empty;
        await ReloadTemplatesAsync(id);
        StatusText = "已保存为属性模板";
    }

    public async Task SaveFieldsAsTemplateAsync(string templateName, IReadOnlyList<EditableFieldViewModel> selectedEditors, bool includeCurrentValues = false, bool includeUnits = true)
    {
        if (_metadata is null || string.IsNullOrWhiteSpace(templateName) || selectedEditors.Count == 0)
        {
            return;
        }

        // 数值/范围只记单位，不记数字与上下限；这条规则放在纯函数里，由 App 测试直接覆盖。
        IReadOnlyList<TemplateFieldSpec> specs = TemplateSpecBuilder.Build(
            selectedEditors.Select(e => new TemplateFieldInput(
                e.FieldId,
                e.DataType,
                e.HasUnit,
                e.UnitText,
                includeCurrentValues ? e.ToDraft() : null)),
            includeCurrentValues,
            includeUnits);

        long id = await _metadata.SaveAsTemplateAsync(templateName.Trim(), specs);
        await ReloadTemplatesAsync(id);
        StatusText = $"已保存模板「{templateName.Trim()}」";
    }

    [RelayCommand]
    private async Task ApplyTemplateAsync()
    {
        if (_metadata is null || SelectedTemplate is null || SelectedItem is not { IsPersistedRecord: true } item)
        {
            return;
        }

        if (!await FlushPendingDetailSaveAsync()) return;
        await _metadata.ApplyTemplateToObjectAsync(SelectedTemplate.Id, item.ObjectId);
        await LoadSelectedDetailAsync(item);

        IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>> formatted =
            await _metadata.GetFormattedFieldValuesForObjectsAsync([item.ObjectId], SelectedTemplate.FieldIds);
        if (formatted.TryGetValue(item.ObjectId, out var map))
        {
            foreach ((long fid, string val) in map)
            {
                item.FieldCells[fid] = val;
            }
        }

        StatusText = $"已套用属性模板：{SelectedTemplate.Name}";
    }


}
