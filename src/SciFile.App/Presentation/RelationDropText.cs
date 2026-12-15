using System.IO;
using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

/// <summary>拖放建立关系时的浮标文案与名称截断纯函数。</summary>
internal static class RelationDropText
{
    public const int DefaultMaxNameLength = 20;

    public static string TruncateDisplayName(string? name, int maxLength = DefaultMaxNameLength)
    {
        string trimmed = string.IsNullOrWhiteSpace(name) ? "未命名" : name.Trim();
        if (maxLength < 4) maxLength = 4;
        if (trimmed.Length <= maxLength) return trimmed;

        string ext = Path.GetExtension(trimmed);
        if (!string.IsNullOrEmpty(ext) && ext.Length is >= 2 and <= 8)
        {
            int stemBudget = maxLength - 1 - ext.Length;
            if (stemBudget >= 4)
            {
                return string.Concat(trimmed.AsSpan(0, stemBudget), "…", ext);
            }
        }

        return string.Concat(trimmed.AsSpan(0, maxLength - 1), "…");
    }

    public static string FormatDragCue(RelationDropKind kind, IReadOnlyList<string> draggedNames, string targetName)
    {
        string draggedPart = draggedNames.Count == 1
            ? TruncateDisplayName(draggedNames[0])
            : $"{draggedNames.Count} 项";
        string targetPart = TruncateDisplayName(targetName);

        return kind switch
        {
            RelationDropKind.SourceToTarget => $"{draggedPart} → {targetPart}",
            RelationDropKind.TargetToSource => $"{targetPart} → {draggedPart}",
            _ => $"{draggedPart} ↔ {targetPart}（Ctrl/Shift 设方向）"
        };
    }
}
