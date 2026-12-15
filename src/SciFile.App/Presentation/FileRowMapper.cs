using SciFile.App.ViewModels;
using SciFile.Core.Domain;
using SciFile.Core.Search;

namespace SciFile.App.Presentation;

/// <summary>行数据到列表项的纯映射。</summary>
internal static class FileRowMapper
{
    public static string FormatStatusLabel(FileAccessStatus status, bool isIdentityChanged = false) =>
        isIdentityChanged && status is FileAccessStatus.Changed or FileAccessStatus.Accessible
            ? "疑似替换"
            : status switch
            {
                FileAccessStatus.Changed => "已变更",
                FileAccessStatus.Missing => "未找到",
                FileAccessStatus.ReadFailed => "读取失败",
                _ => "可访问"
            };

    public static FileItemViewModel MapSearchHit(SearchHit hit, RecordStatus recordStatus) => new()
    {
        ObjectId = hit.ObjectId,
        Guid = hit.Guid,
        Kind = hit.Kind,
        EntityCode = hit.EntityCode,
        Name = hit.Name,
        Extension = hit.Extension,
        DisplayPath = hit.DisplayPath,
        Summary = hit.Summary,
        SizeBytes = hit.SizeBytes,
        Revision = hit.Revision,
        IsIdentityChanged = hit.IsIdentityChanged,
        FileStatus = hit.FileStatus,
        RecordStatus = recordStatus,
        StatusLabel = hit.Kind == ObjectKind.File
            ? FormatStatusLabel(hit.FileStatus, hit.IsIdentityChanged)
            : ObjectKindHelper.ToDisplayLabel(hit.Kind),
        SizeLabel = $"{Math.Max(1, hit.SizeBytes / 1024):N0} KB",
        IsPhysicalFile = hit.Kind == ObjectKind.File,
        IsMockItem = false
    };

    public static FileItemViewModel MapBrowseRow(BrowseRow row)
    {
        string statusText = row.Kind == ObjectKind.File
            ? FormatStatusLabel(row.FileStatus, row.IsIdentityChanged)
            : ObjectKindHelper.ToDisplayLabel(row.Kind);
        if (row.RecordStatus == RecordStatus.Archived)
        {
            statusText += " · 已归档";
        }
        return new FileItemViewModel
        {
            ObjectId = row.ObjectId,
            Guid = row.Guid,
            Kind = row.Kind,
            EntityCode = row.EntityCode,
            Name = row.Name,
            Extension = row.Extension,
            DisplayPath = row.DisplayPath,
            SizeBytes = row.SizeBytes,
            Revision = row.Revision,
            IsIdentityChanged = row.IsIdentityChanged,
            Summary = row.Summary,
            StatusLabel = statusText,
            SizeLabel = row.Kind == ObjectKind.File ? $"{Math.Max(1, row.SizeBytes / 1024):N0} KB" : ObjectKindHelper.ToDisplayLabel(row.Kind),
            IsPhysicalFile = row.Kind == ObjectKind.File,
            IsMockItem = false,
            FileStatus = row.FileStatus,
            RecordStatus = row.RecordStatus,
            CreatedAt = LocalTime(row.CreatedAt),
            ModifiedAt = LocalTime(row.ModifiedAt)
        };
    }

    private static DateTime? LocalTime(long? value) => value is long seconds
        ? DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime : null;

    public static List<FileItemViewModel> MapBrowseRows(IReadOnlyList<BrowseRow> rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        return rows.Select(row => MapBrowseRow(row)).ToList();
    }
}
