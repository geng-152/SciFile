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
    public async Task<bool> SaveCellAsync(FileItemViewModel row, ObjectMetadataSnapshot basis,
        FieldDefinitionDto? field, string rawText)
    {
        if (_metadata is null || !row.IsPersistedRecord || row.Guid != basis.Guid) return false;
        try
        {
            var change = await EditResolution.SaveAsync(_metadata, basis, field is null ? rawText : null,
                field is null ? [] : [MetadataService.ParseCellInput(field, rawText,
                    basis.PreviousFieldValues.FirstOrDefault(value => value.FieldId == field.Id)?.UnitText)]);
            if (_undo is not null && change.Changed)
            {
                _undo.Record($"编辑“{row.Name}”{field?.Name ?? "笔记"}", change);
                NotifyUndoStateChanged();
            }
            row.Summary = change.After.Summary;
            try
            {
                await LoadTableFieldCellsAsync([row]);
                if (SelectedItem?.ObjectId == row.ObjectId && !HasPendingDetailSave)
                    await LoadSelectedDetailAsync(row);
                if (field is not null) await ReloadGlobalFieldsAndUnitsAsync();
            }
            catch (Exception refreshError)
            {
                StatusText = $"表格已保存，刷新失败。{FailureText.Describe(refreshError)}";
                return true;
            }
            StatusText = $"已保存“{row.Name}”的{field?.Name ?? "笔记"}";
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"单元格未保存：{FailureText.Describe(ex)}";
            return false;
        }
    }

    public async Task<(BatchEditInspection? Preview, IReadOnlyDictionary<long, ObjectMetadataSnapshot> Bases)>
        InspectBatchEditAsync(IReadOnlyList<long> targetIds)
    {
        if (_metadata is null || targetIds.Count == 0) return (null, new Dictionary<long, ObjectMetadataSnapshot>());
        if (!await FlushPendingDetailSaveAsync()) throw new InvalidOperationException("当前记录尚未保存。");
        var bases = await _metadata.ReadEditBasesAsync(targetIds);
        return (await _metadata.InspectBatchFieldsAsync(targetIds), bases);
    }

    public async Task<BatchCommitReport?> ApplyBatchEditAsync(
        IReadOnlyList<long> targetIds,
        bool updateSummary,
        string? summaryText,
        IReadOnlyList<BatchFieldEditItem> fieldEdits, IReadOnlyDictionary<long, ObjectMetadataSnapshot> bases)
    {
        if (_metadata is null || targetIds.Count == 0)
        {
            return null;
        }

        if (!await FlushPendingDetailSaveAsync()) return null;
        List<MetadataChange>? changes = _undo is not null && targetIds.Count <= SessionUndoService.MaxBatchSize ? [] : null;
        BatchCommitReport report = await _metadata.BatchEditObjectsAsync(targetIds, updateSummary, summaryText, fieldEdits,
            expected: bases, onCommitted: changes is null ? null : changes.AddRange);
        if (_undo is not null)
        {
            _undo.RecordBatch(report, changes, targetIds, updateSummary, fieldEdits);
            NotifyUndoStateChanged();
        }

        var committed = targetIds.Except(report.FailedObjectIds).ToHashSet();
        var updatedRows = Items.Where(row => committed.Contains(row.ObjectId)).ToArray();
        if (updateSummary)
        {
            foreach (FileItemViewModel row in updatedRows)
            {
                row.Summary = summaryText ?? string.Empty;
            }
        }

        if (SelectedItem is { } item && committed.Contains(item.ObjectId))
        {
            await LoadSelectedDetailAsync(item);
        }
        await LoadTableFieldCellsAsync(updatedRows);
        await ReloadGlobalFieldsAndUnitsAsync();

        StatusText = report.FailedObjectIds.Count == 0
            ? $"已修改 {report.CommittedCount} 条记录"
            : $"未能全部修改。已保存 {report.CommittedCount}/{report.TotalTargets} 条，未完成 {report.FailedObjectIds.Count} 条。{report.ErrorMessage}";
        return report;
    }

    public async Task SaveTableColumnFieldIdsAsync(IReadOnlyList<long> fieldIds)
    {
        _configuredTableFieldIds = fieldIds.Distinct().ToList();
        if (_settings is not null)
        {
            await _settings.SetJsonAsync(SettingsService.TableColumnFieldIdsKey, _configuredTableFieldIds);
        }

        IReadOnlyList<FieldDefinitionDto> active = ResolveActiveTableFields();
        TableColumnsChanged?.Invoke(active);
        foreach (var pane in RecordPanes.Where(p => !p.IsGridView))
            await LoadTableFieldCellsAsync(pane.Items.ToList(), pane);
        StatusText = $"表格中已显示 {active.Count} 个自定义属性列";
    }
}
