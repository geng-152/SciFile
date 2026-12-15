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
    [RelayCommand]
    private void ToggleSummaryEditMode() => IsSummaryEditMode = !IsSummaryEditMode;

    public async Task NavigateToGuidAsync(string guid)
    {
        if (_entities is null)
        {
            return;
        }

        (long ObjectId, string DisplayName)? resolved = await _entities.ResolveObjectByGuidAsync(guid);
        if (resolved is null)
        {
            StatusText = $"找不到引用的记录，请检查它是否已被移除。";
            return;
        }

        await NavigateToObjectByIdAsync(resolved.Value.ObjectId, guid, resolved.Value.DisplayName);
    }

    public Task UndoSessionEditForUiAsync() => UndoSessionEditAsync();

    [RelayCommand]
    private async Task UndoSessionEditAsync()
    {
        if (_undo is null || !_undo.CanUndo)
        {
            return;
        }

        try
        {
            if (!await FlushPendingDetailSaveAsync()) return;
            string? desc = await _undo.UndoAsync();
            NotifyUndoStateChanged();
            if (desc is not null)
            {
                await ReloadCollectionsAsync();
                await ReloadFilterOptionsAsync();
                await LoadFilesAsync(SelectedItem?.ObjectId);
                await LoadTableFieldCellsAsync(Items.ToList());
                await LoadSelectedDetailAsync(SelectedItem);
            }
            StatusText = desc is null ? "没有可撤销的操作" : $"已撤销：{desc}";
        }
        catch (Exception ex)
        {
            NotifyUndoStateChanged();
            StatusText = $"撤销失败：{FailureText.Describe(ex)}";
        }
    }

    [RelayCommand]
    private async Task RetrySelectedPreviewAsync()
    {
        if (_scanner is null || SelectedItem is not { IsPhysicalFile: true, IsPersistedRecord: true } item)
        {
            return;
        }

        try
        {
            RefreshSummary summary = await _scanner.RefreshSingleFilesAsync(
                [item.DisplayPath], highPriority: true, clearChangedStatus: true);
            await LoadFilesAsync(item.ObjectId);
            await LoadSelectedPreviewAsync(SelectedItem);
            await LoadSelectedDetailAsync(SelectedItem);
            StatusText = summary.ReadFailedCount > 0 || summary.MissingCount > 0
                ? $"重试读取仍失败：{item.Name}"
                : $"已重新读取文件状态与预览：{item.Name}";
        }
        catch (Exception ex)
        {
            StatusText = $"重试读取失败：{FailureText.Describe(ex)}";
        }
    }

    [RelayCommand]
    private Task CopyConditionSummaryPlainAsync() => CopyConditionSummaryAsync(markdown: false);

    [RelayCommand]
    private Task CopyConditionSummaryMarkdownAsync() => CopyConditionSummaryAsync(markdown: true);

    private async Task CopyConditionSummaryAsync(bool markdown)
    {
        if (_captionSummary is null || SelectedItem is not { IsPersistedRecord: true } item)
        {
            return;
        }

        try
        {
            (string plain, string md) = await _captionSummary.GenerateConditionSummaryAsync(item.ObjectId);
            StatusText = ClipboardText.Desktop.Copy(markdown ? md : plain,
                markdown ? $"已复制实验条件和来源：{item.Name}" : $"已复制纯文本测试条件摘要：{item.Name}");
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            StatusText = $"未能生成实验条件摘要：{FailureText.Describe(error)}";
        }
    }

    public IReadOnlyList<long> GetTargetSelectionIds() => GetTargetSelection().Select(t => t.ObjectId).ToArray();


}
