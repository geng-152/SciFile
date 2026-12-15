using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

/// <summary>列表与状态栏文案：纯字符串拼接，保证不同视图下的计数口径一致。</summary>
internal static class StatusTextBuilder
{
    public static string Browse(int total, int loaded) =>
        $"共 {total:N0} 条" + (loaded < total ? $" · 已加载 {loaded:N0} 条" : string.Empty);

    public static string Search(int loaded, bool hasMore) => hasMore
        ? $"搜索结果 · 已加载 {loaded:N0} 条"
        : $"搜索结果 {loaded:N0} 条";

    public static string ReplacementResult(int selected, int resolved)
    {
        string saved = resolved > 0 ? $"已为 {resolved} 个文件保留原记录。" : "";
        return selected == resolved ? saved : $"{saved}{selected - resolved} 个文件未确认，请刷新后重新核对。";
    }

    public static string ScanFailure(RefreshSummary summary)
    {
        if (summary.IsCancelled) return "";
        var issues = new List<string>();
        if (!summary.EnumerationCompleted)
            issues.Add($"{Math.Max(1, summary.FailedDirectoryCount)} 个文件夹未能完整读取，已保留原记录。请检查权限后重试。{summary.FailedDirectory}");
        if (summary.ReadFailedCount > 0)
            issues.Add($"{summary.ReadFailedCount} 个文件读取失败，其他文件仍可使用。请解除占用或检查权限后刷新。{summary.FirstFailedFile}");
        return string.Join("  ", issues);
    }

    public static string Refresh(RefreshSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        if (summary.IsCancelled)
            return $"已取消刷新。已保留 {summary.AddedCount} 条新增记录和 {summary.UpdatedCount} 条更新。";
        var changes = new List<string>();
        if (summary.MissingCount > 0) changes.Add($"{summary.MissingCount} 个文件未找到");
        if (summary.ReadFailedCount > 0) changes.Add($"{summary.ReadFailedCount} 个文件读取失败");
        if (summary.AddedCount > 0) changes.Add($"新增 {summary.AddedCount} 条");
        if (summary.UpdatedCount > 0) changes.Add($"更新 {summary.UpdatedCount} 条");
        if (summary.SkippedTrashedCount > 0) changes.Add($"跳过回收站中的 {summary.SkippedTrashedCount} 条记录");
        if (summary.SkippedReparseCount > 0) changes.Add($"跳过 {summary.SkippedReparseCount} 个指向其他位置的链接");
        if (summary.SkippedNestedProjectsCount > 0) changes.Add($"跳过 {summary.SkippedNestedProjectsCount} 个其他项目");
        string ignored = IgnoredSegment(summary.IgnoredCleanedCount, summary.IgnoredKeptCount);
        if (ignored.Length > 0) changes.Add(ignored);
        string result = summary.EnumerationCompleted ? "刷新完成" : "部分文件夹无法读取，请检查后重试";
        if (changes.Count == 0) return summary.EnumerationCompleted ? "刷新完成，未发现变化。" : result + "。";
        return result + "。" + string.Join("，", changes) + "。";
    }

    public static string IgnoredSegment(int cleaned, int kept) => (cleaned, kept) switch
    {
        (> 0, > 0) => $"按忽略规则移除 {cleaned} 条空白记录，保留 {kept} 条有整理信息的记录",
        (> 0, _) => $"按忽略规则移除 {cleaned} 条空白记录",
        (_, > 0) => $"保留 {kept} 条符合忽略规则但已有整理信息的记录",
        _ => string.Empty
    };

    public static EmptyListText EmptyList(NavKind? scope, bool searching, IEnumerable<string> filters, bool editable)
    {
        bool filtered = filters.Any(key => key != "record");
        if (searching) return new("没有找到相关记录", filtered ? "试试其他关键词，或减少筛选条件。" : "换个关键词试试，或清除搜索词。", filtered);
        if (filtered)
            return new("没有符合条件的记录", "试着移除一个筛选条件，或点击「全部记录」。", true);
        return scope switch
        {
            NavKind.Trash => new("记录回收站是空的", "移入回收站的记录会显示在这里，原文件留在原处。"),
            NavKind.Favorites => new("还没有收藏", editable ? "点击记录旁的星标即可收藏。" : ""),
            NavKind.Missing => new("没有缺失的文件记录", ""),
            NavKind.Archived => new("还没有归档记录", "归档的记录会显示在这里。"),
            _ => new("这里还没有记录", editable ? "把文件拖到这里，或选择「文件 → 复制文件到项目」。" : "")
        };
    }
}

public sealed record EmptyListText(string Title, string Hint, bool ShowClearFilters = false);
