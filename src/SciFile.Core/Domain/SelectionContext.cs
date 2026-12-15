namespace SciFile.Core.Domain;

public enum SelectionContextKind { None, SingleFile, SingleEntity, Dual, MultiFiles, MultiMixed, TrashView }
public sealed record SelectionEntry(ObjectKind Kind, FileAccessStatus FileStatus, long SizeBytes);

public sealed record SelectionContext(SelectionContextKind Mode, int Count, int FileCount, int EntityCount, int ChangedCount, int MissingCount, long TotalBytes)
{
    public bool IsSingle => Count == 1;
    public bool IsMultiple => Count >= 2;
    public static SelectionContext Create(IEnumerable<SelectionEntry> selection, bool isTrash)
    {
        var rows = selection.ToArray();
        int files = rows.Count(r => r.Kind == ObjectKind.File);
        var mode = isTrash ? SelectionContextKind.TrashView : rows.Length switch
        {
            0 => SelectionContextKind.None,
            1 => files == 1 ? SelectionContextKind.SingleFile : SelectionContextKind.SingleEntity,
            2 => SelectionContextKind.Dual,
            _ => files == rows.Length ? SelectionContextKind.MultiFiles : SelectionContextKind.MultiMixed
        };
        return new(mode, rows.Length, files, rows.Length - files,
            rows.Count(r => r.Kind == ObjectKind.File && r.FileStatus == FileAccessStatus.Changed),
            rows.Count(r => r.Kind == ObjectKind.File && r.FileStatus == FileAccessStatus.Missing),
            rows.Where(r => r.Kind == ObjectKind.File).Sum(r => Math.Max(0, r.SizeBytes)));
    }
}
