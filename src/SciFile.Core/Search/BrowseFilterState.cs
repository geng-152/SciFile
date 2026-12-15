using SciFile.Core.Domain;

namespace SciFile.Core.Search;

/// <summary>记录状态筛选范围：ActiveAndArchived 表示同时包含已归档记录。</summary>
public enum RecordStatusScope
{
    Active,
    Trashed,
    Archived,
    ActiveAndArchived
}

/// <summary>
/// 浏览筛选的界面输入快照：全部为已解析值，视图之间的优先级由 BrowseFilterFactory 统一裁决，
/// 便于在没有 UI 的情况下覆盖回收站、收藏与集合等互斥规则。
/// </summary>
public sealed record BrowseFilterState(
    RecordStatusScope RecordStatusScope = RecordStatusScope.Active,
    string? DirectoryKey = null,
    bool IncludeSubdirectories = true,
    FileAccessStatus? FileStatus = null,
    string? Extension = null,
    long[]? TagIds = null,
    List<FieldFilterCriterion>? FieldFilters = null,
    bool OnlyMissing = false,
    bool OnlyOrphanedFromFolders = false,
    ObjectKind? Kind = null,
    long? RelatedObjectId = null,
    long? CollectionId = null,
    FileLinkFilterMode LinkFilter = FileLinkFilterMode.All,
    DerivationFilterMode DerivationFilter = DerivationFilterMode.All,
    BrowseSort Sort = BrowseSort.Name,
    bool SortDescending = false,
    long? SortFieldId = null);
