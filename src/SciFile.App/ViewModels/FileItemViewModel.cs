using System.Windows;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using SciFile.App.Presentation;
using SciFile.Core.Domain;

namespace SciFile.App.ViewModels;

public sealed partial class FileItemViewModel : ObservableObject
{
    public long ObjectId { get; init; }
    public string Guid { get; init; } = string.Empty;
    public ObjectKind Kind { get; init; } = ObjectKind.File;
    public string EntityCode { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Extension { get; init; } = string.Empty;
    public string DisplayPath { get; init; } = string.Empty;
    [ObservableProperty]
    private string _statusLabel = "可访问";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SubLabel), nameof(DetailsSizeLabel))]
    private string _sizeLabel = string.Empty;

    public bool IsPhysicalFile { get; init; }
    public bool CanOpenPhysicalFile => IsPhysicalFile && FileStatus != FileAccessStatus.Missing;
    public bool HasReadFailure => IsPhysicalFile && FileStatus == FileAccessStatus.ReadFailed;
    public bool IsMockItem { get; init; }
    public bool IsVirtualEntity => Kind != ObjectKind.File;
    public bool IsPersistedRecord => !IsMockItem && !IsDetailsBranch;
    internal DetailsBranch? DetailsBranch { get; init; }
    public bool IsDetailsBranch => DetailsBranch is not null;
    public bool IsDetailsGroup => DetailsBranch is { Parent: null };
    public int? DetailsGroupCount => IsDetailsGroup ? DetailsBranch!.GroupCount : null;
    public bool IsDetailsRecord => !IsDetailsBranch;
    public string DetailsSizeLabel => IsVirtualEntity ? EntityCode : SizeLabel;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DetailsIndent))]
    private int _detailsDepth;
    public Thickness DetailsIndent => new(DetailsDepth * DetailsColumnLayout.Indent, 0, 0, 0);
    [ObservableProperty]
    private bool _isDetailsExpanded;
    public DateTime? CreatedAt { get; init; }
    public DateTime? ModifiedAt { get; init; }
    public string TypeBadge => IsVirtualEntity ? $"[{ObjectKindHelper.ToDisplayLabel(Kind)}]" : Extension;
    public string TypeLabel => IsDetailsBranch ? string.Empty : IsVirtualEntity
        ? ObjectKindHelper.ToDisplayLabel(Kind)
        : string.IsNullOrWhiteSpace(Extension) ? "文件" : Extension.TrimStart('.').ToUpperInvariant();
    public string TypeGlyph => IsVirtualEntity
        ? "\uE8B7"
        : Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".webp" or ".tif" or ".tiff" or ".svg"
            ? "\uE91B"
            : "\uE8A5";
    public string SubLabel => IsDetailsBranch ? string.Empty : IsVirtualEntity
        ? (string.IsNullOrEmpty(EntityCode) ? ObjectKindHelper.ToDisplayLabel(Kind) : $"{ObjectKindHelper.ToDisplayLabel(Kind)} · {EntityCode}")
        : SizeLabel;
    public long SizeBytes { get; set; }
    public long Revision { get; set; } = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenPhysicalFile), nameof(HasReadFailure), nameof(HasProblemStatus), nameof(ProblemStatusLabel), nameof(StatusHint))]
    private FileAccessStatus _fileStatus = FileAccessStatus.Accessible;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProblemStatus), nameof(ProblemStatusLabel), nameof(StatusHint))]
    private bool _isIdentityChanged;

    public string? StatusHint =>
        IsIdentityChanged && FileStatus is FileAccessStatus.Accessible or FileAccessStatus.Changed ? $"文件可能已被替换（版本 {Revision}）。请确认是否保留原记录。" :
        FileStatus == FileAccessStatus.Changed ? $"文件已修改（版本 {Revision}）。查看后可标记为已查看。" : null;

    public RecordStatus RecordStatus { get; init; } = RecordStatus.Active;

    /// <summary>已归档记录：右栏菜单据此在"归档"与"取消归档"之间切换。</summary>
    public bool IsArchived => RecordStatus == RecordStatus.Archived;
    public bool HasProblemStatus => IsPhysicalFile && (IsIdentityChanged || FileStatus is FileAccessStatus.Changed or FileAccessStatus.Missing or FileAccessStatus.ReadFailed);
    public string ProblemStatusLabel => IsIdentityChanged && FileStatus is FileAccessStatus.Accessible or FileAccessStatus.Changed
        ? "疑似替换"
        : FileStatus switch
        {
            FileAccessStatus.Changed => "已变更",
            FileAccessStatus.Missing => "未找到",
            FileAccessStatus.ReadFailed => "读取失败",
            _ => string.Empty
        };
    public string ListDisplayName => Name;
    internal IReadOnlyDictionary<long, FieldValueDto>? CellValues { get; set; }
    public FieldCellMap FieldCells { get; } = new();

    [ObservableProperty]
    private string _summary = string.Empty;

    [ObservableProperty]
    private BitmapSource? _thumbnail;
    internal bool HasNoThumbnailSource { get; set; }

    /// <summary>是否已加入系统收藏夹：网格/表格星标据此在空心与实心之间切换。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FavoriteGlyph))]
    private bool _isFavorite;

    /// <summary>当前记录是否有手工封面：没有时不显示「删除手工封面」。</summary>
    [ObservableProperty]
    private bool _hasManualCover;

    /// <summary>Segoe Fluent Icons 收藏星标：空心 / 实心。</summary>
    public string FavoriteGlyph => IsFavorite ? "\uE735" : "\uE734";
}
