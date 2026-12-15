namespace SciFile.App.Presentation;

/// <summary>
/// 标签条数汇总：父标签显示自身直挂记录加上全部子孙记录，与点击父标签筛选返回的记录数保持同一口径。
/// 纯函数，只依赖传入的 (标签 id, 父 id, 直挂条数)，不读库也不碰控件。
/// </summary>
public static class TagCountRollup
{
    /// <summary>
    /// 计算每个标签的汇总条数。重复 id 取第一次出现的值；父 id 不存在的标签按根处理；
    /// 父子成环时每个标签仍只把自身条数累加给每个祖先一次，不会无限循环。
    /// </summary>
    public static IReadOnlyDictionary<long, int> Compute(
        IEnumerable<(long TagId, long? ParentId, int DirectCount)> tags)
    {
        ArgumentNullException.ThrowIfNull(tags);

        var direct = new Dictionary<long, int>();
        var parentOf = new Dictionary<long, long?>();
        foreach ((long tagId, long? parentId, int directCount) in tags)
        {
            if (direct.ContainsKey(tagId))
            {
                continue;
            }

            direct[tagId] = Math.Max(0, directCount);
            parentOf[tagId] = parentId;
        }

        var totals = new Dictionary<long, int>(direct);
        foreach (long tagId in direct.Keys)
        {
            var visited = new HashSet<long> { tagId };
            long? cursor = parentOf[tagId];
            while (cursor is long ancestor && direct.ContainsKey(ancestor) && visited.Add(ancestor))
            {
                totals[ancestor] += direct[tagId];
                cursor = parentOf[ancestor];
            }
        }

        return totals;
    }
}
