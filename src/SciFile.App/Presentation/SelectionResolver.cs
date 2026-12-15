using SciFile.App.ViewModels;

namespace SciFile.App.Presentation;

/// <summary>批量操作目标解析：去重、过滤未落库记录、回退到单选，统一供回收站、批量编辑和关系使用。</summary>
internal static class SelectionResolver
{
    public static List<FileItemViewModel> TargetSelection(FileItemViewModel? single, IReadOnlyList<FileItemViewModel> multi)
    {
        ArgumentNullException.ThrowIfNull(multi);
        var list = multi.Where(x => x.IsPersistedRecord).DistinctBy(x => x.ObjectId).ToList();
        if (list.Count == 0 && single is { IsPersistedRecord: true } one)
        {
            list.Add(one);
        }
        return list;
    }


}
