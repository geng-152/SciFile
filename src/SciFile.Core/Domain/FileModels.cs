namespace SciFile.Core.Domain;

public enum ObjectKind
{
    File,
    Sample,
    Prep,
    Experiment,
    Project,
    Instrument,
    Characterization
}

public static class ObjectKindHelper
{
    public static string ToSql(ObjectKind kind) => kind switch
    {
        ObjectKind.File => "file",
        ObjectKind.Sample => "sample",
        ObjectKind.Prep => "prep",
        ObjectKind.Experiment => "experiment",
        ObjectKind.Project => "project",
        ObjectKind.Instrument => "instrument",
        ObjectKind.Characterization => "characterization",
        _ => "file"
    };

    public static ObjectKind Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "sample" => ObjectKind.Sample,
        "prep" => ObjectKind.Prep,
        "experiment" => ObjectKind.Experiment,
        "project" => ObjectKind.Project,
        "instrument" => ObjectKind.Instrument,
        "characterization" => ObjectKind.Characterization,
        _ => ObjectKind.File
    };

    public static string ToDisplayLabel(ObjectKind kind) => kind switch
    {
        ObjectKind.File => "文件",
        ObjectKind.Sample => "样品",
        ObjectKind.Prep => "制备",
        ObjectKind.Experiment => "测试",
        ObjectKind.Project => "项目",
        ObjectKind.Instrument => "仪器",
        ObjectKind.Characterization => "表征",
        _ => "文件"
    };

    public static IReadOnlyList<ObjectKind> VirtualEntityKinds { get; } =
    [
        ObjectKind.Sample,
        ObjectKind.Instrument,
        ObjectKind.Characterization,
        ObjectKind.Experiment,
        ObjectKind.Prep,
        ObjectKind.Project
    ];
}

public enum RecordStatus
{
    Active,
    Archived,
    Trashed
}

public enum FileAccessStatus
{
    Accessible,
    Changed,
    Missing,
    ReadFailed,
    Detached
}

public sealed record ScanRootEntry(
    long Id,
    string Guid,
    string EntryType,
    string RootPath,
    string RootPathKey,
    bool IncludeSubdirs,
    bool IsEnabled,
    long CreatedAt);

public sealed record IgnoreRuleEntry(
    long Id,
    string RuleType,
    string RuleKey,
    string? Note,
    bool IsEnabled,
    long CreatedAt);

public sealed record ScanRootRemovalPreview(
    long RootId,
    string RootPath,
    bool IncludeSubdirs,
    int ManagedFileCount,
    int FilesWithUserDataCount,
    int LinkCount,
    int CoveredByOtherRootsCount = 0);

public sealed record ScanRootRemovalResult(
    int DeletedRecordCount);

public enum FieldFilterOperator
{
    ContainsText,
    EqualsChoice,
    NumberRange,
    DateRange,
    EqualsBool,
    AttachedButEmpty,
    HasFieldAttached,
    IsMissing,
    UnitMissing,
    ReferencesObject
}

public sealed record FieldFilterCriterion(
    long FieldId,
    FieldFilterOperator Operator,
    string? TextValue = null,
    long? ChoiceId = null,
    double? NumberMin = null,
    double? NumberMax = null,
    string? UnitText = null,
    string? DateFrom = null,
    string? DateTo = null,
    bool? BoolValue = null,
    long? TargetObjectId = null);

public enum FileLinkFilterMode
{
    All,
    LinkedOnly,
    UnlinkedOnly
}

/// <summary>上下游衍生关系筛选：不分方向，source 或 target 命中即算已建立。</summary>
public enum DerivationFilterMode
{
    All,
    HasDerivation,
    NoDerivation
}

public enum BrowseSort { Name, ModifiedTime, Size, Extension, CreatedTime, Kind, Status, Summary, Path, Field }

public sealed record BrowseFilter(
    string? DirectoryKey = null,
    bool IncludeSubdirectories = true,
    RecordStatus RecordStatus = RecordStatus.Active,
    string? Extension = null,
    bool OnlyMissing = false,
    bool IncludeArchived = false,
    FileAccessStatus? FileStatus = null,
    IReadOnlyList<long>? TagIds = null,
    IReadOnlyList<FieldFilterCriterion>? FieldFilters = null,
    bool OnlyOrphanedFromFolders = false,
    ObjectKind? Kind = null,
    bool IncludeVirtualEntities = true,
    long? RelatedObjectId = null,
    long? CollectionId = null,
    bool IncludeChildTags = true,
    FileLinkFilterMode LinkFilter = FileLinkFilterMode.All,
    DerivationFilterMode DerivationFilter = DerivationFilterMode.All,
    BrowseSort Sort = BrowseSort.Name,
    bool SortDescending = false,
    long? SortFieldId = null);

public sealed record BrowseRow(
    long ObjectId,
    string Guid,
    string Name,
    string Extension,
    string DisplayPath,
    string PathKey,
    long SizeBytes,
    long MtimeUtc,
    FileAccessStatus FileStatus,
    RecordStatus RecordStatus,
    long Revision,
    string Summary = "",
    ObjectKind Kind = ObjectKind.File,
    string EntityCode = "",
    long? CreatedAt = null,
    long? ModifiedAt = null,
    bool IsIdentityChanged = false);

/// <summary>详细树的定位键。仅在缺少项目内相对路径时读取 DisplayPath 作为回退。</summary>
public readonly record struct BrowseTreeKey(long ObjectId, ObjectKind Kind, string? RelativePath, string? DisplayPath);

public sealed record EntitySummaryDto(
    long ObjectId,
    string Guid,
    ObjectKind Kind,
    string Title,
    string Code,
    string Summary,
    RecordStatus RecordStatus,
    long CreatedAt,
    long UpdatedAt);

public sealed record AffectedRelationsPreview(
    int FileLinkCount,
    int ReverseRefCount,
    int DerivationCount,
    int CollectionCount)
{
    public int TotalCount => FileLinkCount + ReverseRefCount + DerivationCount;
}

public sealed record BrowsePageResult(
    IReadOnlyList<BrowseRow> Rows,
    int TotalCount);

public sealed record RefreshSummary(
    int AddedCount,
    int UpdatedCount,
    int MissingCount,
    int SkippedTrashedCount,
    int ReadFailedCount,
    bool EnumerationCompleted,
    bool IsCancelled,
    int SkippedReparseCount = 0,
    int IgnoredCleanedCount = 0,
    int IgnoredKeptCount = 0,
    int SkippedNestedProjectsCount = 0,
    string? FailedDirectory = null,
    int FailedDirectoryCount = 0,
    string? FirstFailedFile = null);

public sealed record RelocationPreview(
    long MissingObjectId,
    string TargetDisplayPath,
    string TargetPathKey,
    bool TargetFileExistsOnDisk,
    long? OccupyingObjectId,
    RecordStatus? OccupyingRecordStatus,
    bool OccupyingIsEmptyShell,
    bool CanApply,
    string Message);

public enum ManualAddConflict
{
    None,
    AlreadyActive,
    OccupiedByTrashed
}
