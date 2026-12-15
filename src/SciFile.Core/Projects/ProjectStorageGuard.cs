using SciFile.Core.Scanning;

namespace SciFile.Core.Projects;

internal sealed class DirectoryStamp(string path)
{
    private readonly string _id = FileIdentity.TryRead(path) ?? throw new IOException("无法核对项目目录身份。");
    internal bool Current => FileIdentity.TryRead(path) == _id;
    internal void RequireCurrent()
    {
        if (!Current) throw new IOException("设备或目录已变化，操作已停止。请重新打开项目。");
    }
}

/// <summary>One writable session belongs to one directory and one database, even after a drive-letter swap.</summary>
public sealed class ProjectStorageGuard
{
    public const string Message = "项目位置已断开或更换，已停止保存。请复制未保存的内容，连接原设备后重新打开项目。";
    private readonly ProjectLayout _layout;
    private readonly string _folder;
    private readonly string _database;
    private int _interrupted;
    public bool Interrupted => Volatile.Read(ref _interrupted) != 0;
    public event Action? Disconnected;

    public ProjectStorageGuard(ProjectLayout layout)
    {
        _layout = layout;
        _folder = FileIdentity.TryRead(layout.Root) ?? throw new IOException("无法确认项目文件夹身份。");
        _database = FileIdentity.TryRead(layout.DatabasePath) ?? throw new IOException("无法确认项目数据库身份。");
    }

    public bool IsCurrent()
    {
        if (Interrupted) return false;
        if (FileIdentity.TryRead(_layout.Root) == _folder && FileIdentity.TryRead(_layout.DatabasePath) == _database)
            return !Interrupted;
        // A reattached volume needs fresh database handles. Never revive the old write queue.
        if (Interlocked.Exchange(ref _interrupted, 1) == 0) Disconnected?.Invoke();
        return false;
    }

    public void RequireCurrent()
    {
        if (!IsCurrent()) throw new IOException(Message);
    }
}
