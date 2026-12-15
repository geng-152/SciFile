using SciFile.App.ViewModels;
using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

internal sealed record ActiveFilterChipSet(
    IReadOnlyList<FilterChip> All,
    IReadOnlyList<FilterChip> PanelConditions,
    IReadOnlyList<FilterChip> PanelTags);

/// <summary>筛选芯片构建与面板内外分组纯函数。</summary>
internal static class FilterChipPartition
{
    public static ActiveFilterChipSet Build(
        bool isTrashView,
        bool onlyMissingView,
        string? recordStatusMode,
        ObjectKind? objectKind,
        string? objectKindLabel,
        object? fileStatusValue,
        string? fileStatusLabel,
        FileLinkFilterMode? linkMode,
        string? linkLabel,
        string? extensionFilter,
        IEnumerable<TagDto> activeTags,
        long? relatedObjectId,
        string? relatedObjectLabel,
        IReadOnlyList<AppliedFieldFilter> appliedFieldFilters,
        DerivationFilterMode? derivationMode,
        string? derivationLabel)
    {
        var all = new List<FilterChip>();
        var conditions = new List<FilterChip>();
        var tags = new List<FilterChip>();

        void AddCondition(FilterChip chip)
        {
            all.Add(chip);
            conditions.Add(chip);
        }

        if (!isTrashView && !onlyMissingView && recordStatusMode is string mode && mode != "active_and_archived")
        {
            AddCondition(new FilterChip(
                "record",
                mode == "archived" ? "记录 · 仅已归档" : "记录 · 仅未归档",
                "移除后同时显示已归档和未归档的记录"));
        }

        if (objectKind is not null && !string.IsNullOrWhiteSpace(objectKindLabel))
        {
            AddCondition(new FilterChip("kind", $"类型 · {objectKindLabel}", "移除记录类型筛选"));
        }

        if (!isTrashView && !onlyMissingView && fileStatusValue is not null && !string.IsNullOrWhiteSpace(fileStatusLabel))
        {
            AddCondition(new FilterChip("file", $"文件 · {fileStatusLabel}", "移除文件状态筛选"));
        }

        if (linkMode is FileLinkFilterMode lm && lm != FileLinkFilterMode.All && !string.IsNullOrWhiteSpace(linkLabel))
        {
            AddCondition(new FilterChip("link", $"关联 · {linkLabel}", "移除普通关联筛选"));
        }

        if (!string.IsNullOrWhiteSpace(extensionFilter) && extensionFilter != "全部格式")
        {
            AddCondition(new FilterChip("extension", $"格式 · {extensionFilter.TrimStart('.')}", "移除格式筛选"));
        }

        foreach (TagDto tag in activeTags)
        {
            var chip = new FilterChip($"tag:{tag.Id}", $"标签 · {tag.HierarchyPath}", "移除该标签筛选");
            all.Add(chip);
            tags.Add(chip);
        }

        if (relatedObjectId is not null && !string.IsNullOrWhiteSpace(relatedObjectLabel))
        {
            AddCondition(new FilterChip("related", $"关联 · {relatedObjectLabel}", "移除关联记录筛选"));
        }

        for (int i = 0; i < appliedFieldFilters.Count; i++)
        {
            AddCondition(new FilterChip($"field:{i}", $"属性 · {appliedFieldFilters[i].SummaryLabel}", "移除该属性条件"));
        }

        if (derivationMode is DerivationFilterMode dm && dm != DerivationFilterMode.All && !string.IsNullOrWhiteSpace(derivationLabel))
        {
            AddCondition(new FilterChip("derivation", $"来源与产出 · {derivationLabel}", "移除来源与产出筛选"));
        }

        return new ActiveFilterChipSet(all, conditions, tags);
    }
}
