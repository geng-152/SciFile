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
    private EditableFieldViewModel? _activeFieldEditor;
    private Task<bool> _activeFieldCommit = Task.FromResult(true);

    /// <summary>当前展开的行编辑器；同时最多一个。</summary>
    public EditableFieldViewModel? ActiveFieldEditor => _activeFieldEditor;

    public bool IsFieldEditActive => _activeFieldEditor is not null;

    /// <summary>存在尚未确认的行草稿；切换文件、项目、页签或关闭窗口前必须先处理。</summary>
    public bool HasUncommittedFieldDraft => _activeFieldEditor is { } editor && (editor.IsNewlyCreated || editor.HasUncommittedDraft);

    /// <summary>进入某条属性的编辑态；切换行前先保存上一行，失败则不打开新行。</summary>
    public async Task<bool> BeginFieldEditAsync(EditableFieldViewModel editor)
    {
        if (IsReadOnly)
        {
            StatusText = "项目已归档，当前只能查看；取消归档后才能编辑。";
            return false;
        }

        if (ReferenceEquals(_activeFieldEditor, editor))
        {
            return true;
        }

        if (!await TryLeaveFieldEditAsync())
        {
            return false;
        }

        editor.BeginDraft();
        editor.IsEditing = true;
        _activeFieldEditor = editor;
        DetailSaveStateLabel = string.Empty;
        RaiseFieldEditStateChanged();
        return true;
    }

    /// <summary>
    /// 校验并保存当前编辑行：先校验草稿，再通过单写队列写入；只有写入成功才收起编辑器。
    /// 返回 false 表示必须保留编辑器（校验失败或保存失败）。
    /// </summary>
    public Task<bool> CommitActiveFieldEditAsync()
    {
        // 失焦与点击可能同时触发提交；串行化，避免同一行写两次。
        if (!_activeFieldCommit.IsCompleted)
        {
            return _activeFieldCommit;
        }

        _activeFieldCommit = TryCommitActiveFieldAsync();
        return _activeFieldCommit;
    }

    private async Task<bool> TryCommitActiveFieldAsync()
    {
        try { return await CommitActiveFieldEditCoreAsync(); }
        catch (Exception ex)
        {
            _activeFieldEditor?.ShowError("保存失败，输入已保留");
            DetailSaveFailed = true;
            StatusText = $"属性未保存。{FailureText.Describe(ex)}";
            return false;
        }
    }

    private async Task<bool> CommitActiveFieldEditCoreAsync()
    {
        EditableFieldViewModel? editor = _activeFieldEditor;
        if (editor is null)
        {
            return true;
        }

        if (_metadata is null || _activeDetailItem is not { IsPersistedRecord: true } item)
        {
            StatusText = "记录尚未准备好，输入已保留。";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(editor.NewChoiceText))
        {
            await AddChoiceToFieldAsync(editor);
        }

        if (!editor.ValidateDraft())
        {
            DetailSaveStateLabel = string.Empty;
            OnPropertyChanged(nameof(HasUncommittedFieldDraft));
            return false;
        }

        await _detailEditing.WaitForInFlightAsync();
        if (!ReferenceEquals(editor, _activeFieldEditor) || !ReferenceEquals(item, _activeDetailItem)) return false;
        await EnsureDraftChoicesAsync(editor);
        List<FieldValueSaveInput> inputs = BuildFieldValueSaveInputsForDraft(FieldEditors, editor);
        var snapshot = _detailEditing.Capture(item, inputs);
        bool saved = await _detailEditing.CommitAsync(snapshot);
        if (!saved)
        {
            editor.ShowError("保存失败，输入已保留");
            OnPropertyChanged(nameof(HasUncommittedFieldDraft));
            return false;
        }

        var latest = BuildFieldValueSaveInputsForDraft(FieldEditors, editor);
        if (!MetadataService.SameValue(inputs.SingleOrDefault(f => f.FieldId == editor.FieldId),
            latest.SingleOrDefault(f => f.FieldId == editor.FieldId)))
        {
            StatusText = "保存期间输入有变化，请确认最新内容。";
            return false;
        }
        editor.ApplyDraftToCommitted();
        EndFieldEdit(editor, cancel: false, announce: false);
        if (_detailEditing.ReloadResolvedField) await LoadSelectedDetailAsync(item);
        return true;
    }

    /// <summary>Esc 撤销本次新建，或恢复已有属性的值。</summary>
    public async Task CancelFieldEditAsync(EditableFieldViewModel? editor = null)
    {
        editor ??= _activeFieldEditor;
        if (editor is null)
        {
            return;
        }

        if (editor.IsNewlyCreated)
        {
            if (DetachFieldFromSelectedCommand.CanExecute(editor))
                await DetachFieldFromSelectedCommand.ExecuteAsync(editor);
            return;
        }

        if (!ReferenceEquals(editor, _activeFieldEditor)) return;
        EndFieldEdit(editor, cancel: true, announce: true);
        StatusText = $"已取消修改：{editor.FieldName}";
    }

    /// <summary>离开路径（切换文件/项目/页签、关闭窗口）共用：返回 false 时不要继续导航。</summary>
    public async Task<bool> TryLeaveFieldEditAsync()
    {
        if (!_activeFieldCommit.IsCompleted)
        {
            return await _activeFieldCommit;
        }

        if (_activeFieldEditor is null)
        {
            return true;
        }

        return await CommitActiveFieldEditAsync();
    }

    private void EndFieldEdit(EditableFieldViewModel editor, bool cancel, bool announce)
    {
        if (cancel)
        {
            editor.DiscardDraft();
        }

        editor.IsEditing = false;
        TraceFieldEditEnd($"end:{(cancel ? "cancel" : "commit")}:{editor.FieldName}");
        if (ReferenceEquals(_activeFieldEditor, editor))
        {
            _activeFieldEditor = null;
        }

        RaiseFieldEditStateChanged();
        if (announce)
        {
            DetailSaveStateLabel = string.Empty;
        }
    }

    /// <summary>DEBUG 跟踪：定位"编辑被谁收起"，不影响发布行为。</summary>
    [System.Diagnostics.Conditional("DEBUG")]
    private static void TraceFieldEditEnd(string message) => Console.WriteLine($"ui-trace: field-edit {message}");

    private void RaiseFieldEditStateChanged()
    {
        OnPropertyChanged(nameof(ActiveFieldEditor));
        OnPropertyChanged(nameof(IsFieldEditActive));
        OnPropertyChanged(nameof(HasUncommittedFieldDraft));
        OnPropertyChanged(nameof(HasPendingDetailSave));
    }

    /// <summary>确认时才把行内新增的选项写入项目公共选项；Esc 不会调用这里。</summary>
    private async Task EnsureDraftChoicesAsync(EditableFieldViewModel editor)
    {
        if (_metadata is null)
        {
            return;
        }

        FieldChoiceOptionViewModel[] pending = editor.Choices.Where(choice => choice.ChoiceId == 0).ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        foreach (FieldChoiceOptionViewModel draft in pending)
        {
            FieldChoiceOptionViewModel? existing = editor.Choices.FirstOrDefault(choice =>
                choice.ChoiceId != 0 && string.Equals(choice.Label, draft.Label, StringComparison.OrdinalIgnoreCase));
            if (existing is not null)
            {
                existing.IsSelectedDraft |= draft.IsSelectedDraft;
                editor.Choices.Remove(draft);
                if (ReferenceEquals(editor.EditSelectedChoice, draft))
                {
                    editor.EditSelectedChoice = existing;
                }
                continue;
            }

            draft.ChoiceId = await _metadata.AddFieldChoiceAsync(editor.FieldId, draft.Label);
        }

        await ReloadGlobalFieldsAndUnitsAsync();
    }

    private void NotifyFieldDraftChanged()
    {
        if (_activeFieldEditor is null || _activeDetailItem is not { IsPersistedRecord: true })
        {
            return;
        }

        OnPropertyChanged(nameof(HasUncommittedFieldDraft));
        OnPropertyChanged(nameof(HasPendingDetailSave));
    }

}
