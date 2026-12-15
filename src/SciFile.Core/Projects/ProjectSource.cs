using System.Security.Cryptography;
using SciFile.Core.Data;

namespace SciFile.Core.Projects;

/// <summary>只读持有已经关闭的项目。未合并的 WAL 只在临时目录中回放，不在原位置创建 SQLite 辅助文件。</summary>
internal sealed class ProjectSource : IDisposable
{
    private readonly List<FileStream> _handles = [];
    private DirectoryInfo? _scratch;
    internal ProjectLayout View { get; private set; }
    private ProjectSource(ProjectLayout layout) => View = layout;
    private bool _live;
    internal bool Immutable => !_live && _scratch is null;
    internal void RequireClosed()
    {
        if (_live) throw new IOException("项目仍被其他程序占用，请先关闭该项目，再重新打开。");
    }

    internal static async Task<ProjectSource> OpenAsync(ProjectLayout layout, CancellationToken ct, bool allowLiveRead = false)
    {
        ct.ThrowIfCancellationRequested();
        layout.RequireDatabase();
        var source = new ProjectSource(layout);
        try
        {
            source.Hold(layout.ManifestPath);
            FileStream db;
            try { db = source.Hold(layout.DatabasePath); }
            catch (IOException ex) when (allowLiveRead && ex.InnerException is IOException inner &&
                                         (inner.HResult & 0xffff) is 32 or 33)
            {
                // A live connection may be inspected with SQLite locking, never published over.
                source._live = true;
                return source;
            }
            string wal = layout.DatabasePath + "-wal";
            if (File.Exists(layout.DatabasePath + "-journal"))
                throw new IOException("项目仍有未完成的数据库日志，请在原位置正常关闭项目后重试。");
            if (File.Exists(wal) && source.Hold(wal) is { Length: > 0 } log)
            {
                // Both files are locked against writers. Let SQLite apply only committed frames on this copy.
                source._scratch = Directory.CreateTempSubdirectory("SciFile-read-");
                source.View = layout.InDirectory(source._scratch.FullName);
                await CopyAsync(db, source.View.DatabasePath, ct).ConfigureAwait(false);
                await CopyAsync(log, source.View.DatabasePath + "-wal", ct).ConfigureAwait(false);
            }
            return source;
        }
        catch
        {
            source.Dispose();
            throw;
        }
    }

    private FileStream Hold(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("项目管理文件不能指向其他位置。");
        try
        {
            var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            _handles.Add(stream);
            return stream;
        }
        catch (IOException ex)
        {
            throw new IOException("项目管理文件正被占用或无法读取，请先关闭其他使用此项目的程序，再重试。", ex);
        }
    }

    private static async Task CopyAsync(Stream input, string destination, CancellationToken ct)
    {
        input.Position = 0;
        await using var file = File.Open(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        await input.CopyToAsync(file, ct).ConfigureAwait(false);
        file.Flush(true);
    }

    internal Task<bool> InspectAsync(CancellationToken ct) =>
        DatabaseMigrator.InspectAsync(View.DatabasePath, ct, immutable: Immutable);

    internal async Task<(bool Upgrade, SearchDamage? Damage)> InspectWithSearchAsync(CancellationToken ct)
    {
        SearchDamage? damage = null;
        async Task CheckSearchAsync() => damage = await ProjectSearchIndex.DiagnoseAsync(this, ct).ConfigureAwait(false);
        bool upgrade = await DatabaseMigrator.InspectCoreAsync(View.DatabasePath, ct, false, Immutable,
            CheckSearchAsync).ConfigureAwait(false);
        if (!Immutable && !upgrade) await CheckSearchAsync().ConfigureAwait(false);
        return (upgrade, damage);
    }

    internal Task SnapshotAsync(string target, CancellationToken ct) =>
        new ProjectBackupService(View).SnapshotDatabaseAsync(target, ct, immutable: Immutable);

    internal async Task<string> FingerprintAsync(CancellationToken ct)
    {
        var hashes = new List<string>();
        foreach (var file in _handles)
        {
            if (file.Length == 0 && file.Name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase)) continue;
            file.Position = 0;
            hashes.Add(Convert.ToHexString(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false)));
        }
        return string.Join(".", hashes);
    }

    internal void ReleaseFiles()
    {
        foreach (var file in _handles) file.Dispose();
        _handles.Clear();
    }

    public void Dispose()
    {
        ReleaseFiles();
        if (_scratch is null) return;
        try { _scratch.Delete(true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        _scratch = null;
    }
}
