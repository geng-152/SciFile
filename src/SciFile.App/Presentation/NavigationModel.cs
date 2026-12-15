using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using SciFile.App.ViewModels;
using SciFile.Core.Domain;

namespace SciFile.App.Presentation;

public enum NavKind
{
    AllRecords,
    Favorites,
    TagsGroup,
    Tag,
    EmptyTags,
    EntitiesGroup,
    Entity,
    MaintenanceGroup,
    Missing,
    Archived,
    Trash,
}

/// <summary>Tags retain their node identity across updates so the tree can preserve expansion and selection.</summary>
public sealed partial class NavNode : ObservableObject
{
    public required NavKind Kind { get; init; }

    [ObservableProperty]
    private string _label = string.Empty;

    [ObservableProperty]
    private string? _toolTip;

    public TagDto? Tag { get; set; }
    public FilterChoiceOption? Entity { get; init; }
    public ObservableCollection<NavNode> Children { get; } = new();

    [ObservableProperty]
    private bool _isExpanded = true;

    [ObservableProperty]
    private bool _isCurrent;

    public bool IsSection => Kind is NavKind.TagsGroup or NavKind.EntitiesGroup or NavKind.MaintenanceGroup;
    public bool IsEmptyTags => Kind == NavKind.EmptyTags;
    public bool IsRow => !IsSection && !IsEmptyTags;

    public override string ToString() => $"{Kind}:{Label}";
}

public static class NavigationTree
{
    /// <summary>筛选面板可以组合条件，左栏和列表标题始终共用一个范围。</summary>
    public static NavNode? ResolveCurrent(IReadOnlyList<NavNode> roots, bool trash, bool missing,
        bool favorites, bool archived, FilterChoiceOption? entity, NavNode? tag)
    {
        NavNode Root(NavKind kind) => roots.First(node => node.Kind == kind);
        NavNode Maintenance(NavKind kind) => Root(NavKind.MaintenanceGroup).Children.First(node => node.Kind == kind);

        if (trash) return Maintenance(NavKind.Trash);
        if (missing) return Maintenance(NavKind.Missing);
        if (favorites) return Root(NavKind.Favorites);
        if (archived) return Maintenance(NavKind.Archived);
        if (entity?.Value is ObjectKind)
            return Root(NavKind.EntitiesGroup).Children.FirstOrDefault(node => node.Entity == entity);
        return tag ?? Root(NavKind.AllRecords);
    }

    public static List<NavNode> CreateSkeleton(IReadOnlyList<FilterChoiceOption> entityOptions)
    {
        var tags = new NavNode { Kind = NavKind.TagsGroup };
        tags.Children.Add(CreateEmptyTags());

        var entities = new NavNode { Kind = NavKind.EntitiesGroup };
        foreach (FilterChoiceOption option in entityOptions)
        {
            string label = option.Label;
            entities.Children.Add(new NavNode { Kind = NavKind.Entity, Label = label, Entity = option, ToolTip = $"仅浏览{label}记录" });
        }

        var maintenance = new NavNode { Kind = NavKind.MaintenanceGroup };
        maintenance.Children.Add(new NavNode { Kind = NavKind.Missing, Label = "找不到的文件", ToolTip = "在原位置找不到文件，笔记和标签仍保留。" });
        maintenance.Children.Add(new NavNode { Kind = NavKind.Archived, Label = "已归档", ToolTip = "已归档、尚未删除的记录" });
        maintenance.Children.Add(new NavNode { Kind = NavKind.Trash, Label = "记录回收站", ToolTip = "可还原这里的记录。原文件没有移动。" });

        return
        [
            new NavNode { Kind = NavKind.AllRecords, Label = "全部记录", ToolTip = "查看文件、样品、测试等记录，清除搜索词和筛选条件" },
            new NavNode { Kind = NavKind.Favorites, Label = "收藏", ToolTip = "已加入收藏夹的记录" },
            tags,
            entities,
            maintenance,
        ];
    }

    private static NavNode CreateEmptyTags() => new() { Kind = NavKind.EmptyTags, Label = "暂无标签" };

    /// <summary>按标签集合原地同步“标签”子节点：cache 复用节点以保住展开态，改名同步 Label。</summary>
    public static void SyncTags(ObservableCollection<NavNode> group, IReadOnlyList<TagDto> tags, Dictionary<long, NavNode> cache)
    {
        var byId = new Dictionary<long, NavNode>();
        foreach (TagDto tag in tags)
        {
            if (!cache.TryGetValue(tag.Id, out NavNode? node))
            {
                node = new NavNode { Kind = NavKind.Tag, Tag = tag };
                cache[tag.Id] = node;
            }
            else
            {
                node.Tag = tag;
            }
            node.Label = tag.Name;
            node.ToolTip = tag.HierarchyPath;
            byId[tag.Id] = node;
        }

        foreach (long staleId in cache.Keys.Where(id => !byId.ContainsKey(id)).ToList())
        {
            cache.Remove(staleId);
        }

        var childIdsByParent = new Dictionary<long, List<long>>();
        var rootIds = new List<long>();
        foreach (TagDto tag in tags)
        {
            if (tag.ParentId is long parentId && byId.ContainsKey(parentId))
            {
                if (!childIdsByParent.TryGetValue(parentId, out List<long>? children))
                {
                    children = [];
                    childIdsByParent[parentId] = children;
                }
                children.Add(tag.Id);
            }
            else
            {
                rootIds.Add(tag.Id);
            }
        }

        if (rootIds.Count == 0)
        {
            var empty = group.FirstOrDefault(node => node.IsEmptyTags) ?? CreateEmptyTags();
            ReplaceChildren(group, [empty]);
        }
        else
        {
            ReplaceChildren(group, rootIds.Select(id => byId[id]));
        }
        foreach ((long parentId, List<long> childIds) in childIdsByParent)
        {
            ReplaceChildren(byId[parentId].Children, childIds.Select(id => byId[id]));
        }

        // 变成叶子的旧父节点要清掉残留 Children，否则展开箭头不会消失。
        foreach ((long id, NavNode node) in byId)
        {
            if (!childIdsByParent.ContainsKey(id) && node.Children.Count > 0)
            {
                node.Children.Clear();
            }
        }
    }

    private static void ReplaceChildren(ObservableCollection<NavNode> target, IEnumerable<NavNode> desired)
    {
        List<NavNode> list = desired.ToList();
        for (int i = 0; i < list.Count; i++)
        {
            int existing = target.IndexOf(list[i]);
            if (existing < 0)
            {
                target.Insert(i, list[i]);
            }
            else if (existing != i)
            {
                target.Move(existing, i);
            }
        }
        for (int i = target.Count - 1; i >= 0; i--)
        {
            if (!list.Contains(target[i])) target.RemoveAt(i);
        }
    }
}

/// <summary>
/// 导航区滚轮的纯计算：外层容器是唯一滚动面，TreeView 内部（已禁用的）滚动面会吞掉
/// 冒泡滚轮事件，因此在 NavTree 的隧道阶段直接把增量换算成外层纵向偏移。
/// </summary>
public static class NavigationWheelScroller
{
    /// <summary>返回滚动后的纵向偏移；范围为 [0, scrollableHeight]；无剩余空间可滚时返回 null（不接管事件）。</summary>
    public static double? NextVerticalOffset(double currentOffset, int delta, double scrollableHeight)
    {
        if (scrollableHeight <= 0)
        {
            return null;
        }

        double next = Math.Clamp(currentOffset - delta, 0, scrollableHeight);
        return next == currentOffset ? null : next;
    }
}
