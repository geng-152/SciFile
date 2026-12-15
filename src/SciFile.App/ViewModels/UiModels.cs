using CommunityToolkit.Mvvm.ComponentModel;
using SciFile.Core.Domain;
using SciFile.Core.Scanning;

namespace SciFile.App.ViewModels;

/// <summary>左侧「监测目录」行：只暴露展示所需字段，真正路径与扫描参数仍在 Entry 中。</summary>
public sealed class ScanRootRow
{
    public ScanRootRow(ScanRootEntry entry, ScanRootDisplayInfo display, string? relativePath = null)
    {
        Entry = entry;
        DisplayName = display.DisplayName;
        ParentHint = display.ParentHint;
        IsDuplicateName = display.IsDuplicateName;
        DisplayPath = relativePath ?? entry.RootPath;
    }

    public ScanRootEntry Entry { get; }
    public long Id => Entry.Id;
    public string FullPath => Entry.RootPath;
    public string DisplayPath { get; }
    public string DisplayName { get; }
    public string ParentHint { get; }
    public bool HasParentHint => !string.IsNullOrEmpty(ParentHint);
    public bool IsDuplicateName { get; }
    public bool IncludeSubdirs => Entry.IncludeSubdirs;
    public bool IsEnabled => Entry.IsEnabled;
    public string ScopeHint => Entry.IncludeSubdirs ? "含子目录" : "仅当前层";
    public string PathToolTip => $"{DisplayPath}\n{ScopeHint}";

    public override string ToString() => FullPath;
}

/// <summary>中栏已生效筛选条件芯片。</summary>
public sealed record FilterChip(string Key, string Label, string RemoveToolTip);

/// <summary>已添加的自定义属性筛选条件：每条独立参与查询，彼此为 AND。</summary>
public sealed record AppliedFieldFilter(string FieldName, FieldFilterCriterion Criterion, string SummaryLabel);

/// <summary>属性筛选草稿里的可勾选选项（多选字段一次可勾多个，展开为多条 AND 条件）。</summary>
public sealed partial class ChoiceSelectionViewModel : ObservableObject
{
    public ChoiceSelectionViewModel(FieldChoiceDto choice)
    {
        Choice = choice;
    }

    public FieldChoiceDto Choice { get; }
    public string Label => Choice.Label;

    [ObservableProperty]
    private bool _isSelected;
}

/// <summary>右栏预览的显式状态，驱动占位、进度与操作入口。</summary>
public enum PreviewState
{
    Empty,
    Loading,
    Image,
    Table,
    Text,
    Unsupported,
    Missing,
    ReadFailed,
    Entity
}

/// <summary>表格可选列（随 settings 表持久化，无需数据库迁移）。</summary>
public sealed record TableColumnOptions(
    bool ShowSize = true,
    bool ShowStatus = true,
    bool ShowSummary = true,
    bool ShowCreatedTime = true,
    bool ShowModifiedTime = false);
