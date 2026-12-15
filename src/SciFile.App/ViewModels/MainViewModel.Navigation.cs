using System.Collections.ObjectModel;
using System.Collections.Specialized;
using SciFile.App.Presentation;
using SciFile.Core.Domain;

namespace SciFile.App.ViewModels;

/// <summary>
/// 左栏统一导航树：骨架在构造期建好，标签走原地增量同步（节点实例复用），
/// 左栏一次只选一个范围，筛选面板仍可叠加条件。
/// </summary>
public sealed partial class MainViewModel
{
    public ObservableCollection<NavNode> NavigationItems { get; } = new();

    private readonly Dictionary<long, NavNode> _navTagNodes = new();
    private bool _navInitialized;
    private NavNode? _currentNavigationNode;

    private void InitializeNavigation()
    {
        if (_navInitialized)
        {
            return;
        }

        _navInitialized = true;
        foreach (NavNode node in NavigationTree.CreateSkeleton(EntityScopes))
        {
            NavigationItems.Add(node);
        }
        ActiveTagFilters.CollectionChanged += OnActiveTagFiltersForNavigationChanged;
        SyncTagNavigationNodes();
        SyncNavigationCurrents();
    }

    partial void OnActiveTagFiltersChanged(ObservableCollection<TagDto>? oldValue, ObservableCollection<TagDto> newValue)
    {
        if (!_navInitialized)
        {
            return;
        }

        if (oldValue is not null) oldValue.CollectionChanged -= OnActiveTagFiltersForNavigationChanged;
        newValue.CollectionChanged += OnActiveTagFiltersForNavigationChanged;
        RaiseScopeChanged();
    }

    private void OnActiveTagFiltersForNavigationChanged(object? sender, NotifyCollectionChangedEventArgs e) => RaiseScopeChanged();

    private NavNode? FindNavigationGroup(NavKind kind) => NavigationItems.FirstOrDefault(n => n.Kind == kind);

    /// <summary>AvailableTags 变化后由 Filters 侧调用；改名/增删都保持既有节点实例与展开态。</summary>
    public void SyncTagNavigationNodes()
    {
        if (!_navInitialized)
        {
            return;
        }

        if (FindNavigationGroup(NavKind.TagsGroup) is { } group)
        {
            NavigationTree.SyncTags(group.Children, AvailableTags, _navTagNodes);
        }
    }

    public void SetTagTreeExpansion(bool expanded)
    {
        if (FindNavigationGroup(NavKind.TagsGroup) is { } group)
            SetChildren(group.Children);

        void SetChildren(IEnumerable<NavNode> nodes)
        {
            foreach (NavNode node in nodes.Where(node => node.Children.Count > 0))
            {
                node.IsExpanded = expanded;
                SetChildren(node.Children);
            }
        }
    }


    private void SyncNavigationCurrents()
    {
        if (!_navInitialized)
        {
            return;
        }

        NavNode? tag = ActiveTagFilters.Count == 1 ? _navTagNodes.GetValueOrDefault(ActiveTagFilters[0].Id) : null;
        NavNode? current = SelectedRoot is not null || SelectedCollection is not null ? null :
            NavigationTree.ResolveCurrent(NavigationItems, IsTrashView, OnlyMissingView, IsFavoritesView,
                SelectedRecordStatusFilter?.Value is "archived", SelectedObjectKindFilter, tag);
        if (ReferenceEquals(_currentNavigationNode, current)) return;
        if (_currentNavigationNode is not null) _currentNavigationNode.IsCurrent = false;
        _currentNavigationNode = current;
        if (current is not null) current.IsCurrent = true;
    }

    public Task NavigateNavNodeAsync(NavNode node) => node.IsRow
        ? NavigateScopeAsync(node.Kind, node.Entity, node.Tag)
        : Task.CompletedTask;

    private Task NavigateScopeAsync(NavKind scope, FilterChoiceOption? entity = null, TagDto? tag = null)
    {
        if (scope == NavKind.AllRecords) return ShowAllFilesAsync();

        SetListScope(null, scope, entity);
        _settingListScope = true;
        try
        {
            // “仅已归档”随左栏范围退出。面板里的“包含已归档”仍可与普通范围组合。
            if (scope == NavKind.Archived)
                SelectedRecordStatusFilter = RecordStatusFilterOptions.First(o => o.Value is "archived");
            else if (SelectedRecordStatusFilter?.Value is "archived")
                SelectedRecordStatusFilter = RecordStatusFilterOptions[0];

            ActiveTagFilters.Clear();
            if (tag is not null)
            {
                ActiveTagFilters.Add(tag);
            }
            else
            {
                SearchQuery = string.Empty;
                if (HasAppliedFieldFilter) ClearFieldFilterCore();
            }
        }
        finally
        {
            _settingListScope = false;
        }

        RebuildActiveFilterChips();
        return LoadFilesAsync();
    }

}
