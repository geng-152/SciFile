using SciFile.Core.Domain;

namespace SciFile.Core.Search;

/// <summary>
/// 把界面筛选快照转换为查询条件。回收站固定为 Trashed；归档模式只改变记录状态与 IncludeArchived；
/// 指定类型时不再包含虚拟实体，未指定类型时包含。
/// </summary>
public static class BrowseFilterFactory
{
    public static BrowseFilter Create(BrowseFilterState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        RecordStatus recordStatus = state.RecordStatusScope switch
        {
            RecordStatusScope.Trashed => RecordStatus.Trashed,
            RecordStatusScope.Archived => RecordStatus.Archived,
            _ => RecordStatus.Active
        };

        return new BrowseFilter(
            DirectoryKey: state.DirectoryKey,
            IncludeSubdirectories: state.IncludeSubdirectories,
            RecordStatus: recordStatus,
            Extension: state.Extension,
            OnlyMissing: state.OnlyMissing,
            IncludeArchived: state.RecordStatusScope == RecordStatusScope.ActiveAndArchived,
            FileStatus: state.FileStatus,
            TagIds: state.TagIds,
            FieldFilters: state.FieldFilters,
            OnlyOrphanedFromFolders: state.OnlyOrphanedFromFolders,
            Kind: state.Kind,
            IncludeVirtualEntities: state.Kind is null,
            RelatedObjectId: state.RelatedObjectId,
            CollectionId: state.CollectionId,
            LinkFilter: state.LinkFilter,
            DerivationFilter: state.DerivationFilter,
            Sort: state.Sort,
            SortDescending: state.SortDescending,
            SortFieldId: state.SortFieldId);
    }
}
