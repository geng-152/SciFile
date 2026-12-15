using Microsoft.Data.Sqlite;
using SciFile.Core.Data;

namespace SciFile.Core.Projects;

/// <summary>只发布已校验的管理文件。登记操作编号与 ready 一起决定重启后保留哪一份。</summary>
internal static class ProjectInstall
{
    internal const string Journal = ".intake";
    internal const string ListName = "backup-manifest.json";

    private static FileStream Lock(string dir)
    {
        if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint) ||
            Directory.EnumerateFileSystemEntries(dir).Any(f => File.GetAttributes(f).HasFlag(FileAttributes.ReparsePoint)))
            throw new InvalidDataException("管理目录不能使用指向其他位置的链接。");
        return new FileStream(Path.Combine(dir, "busy"), FileMode.OpenOrCreate, FileAccess.ReadWrite,
            FileShare.None, 1, FileOptions.DeleteOnClose);
    }

    internal static async Task RecoverAsync(ProjectLayout layout, ProjectRecord? registered, CancellationToken ct,
        string? installation = null)
    {
        string dir = Path.Combine(layout.ScifileDirectory, Journal);
        if (!Directory.Exists(dir)) return;
        var journal = new DirectoryStamp(dir);
        using (Lock(dir))
        {
            string marker = Path.Combine(dir, "ready");
            if (File.Exists(marker))
            {
                string[] parts = await File.ReadAllLinesAsync(marker, ct).ConfigureAwait(false);
                if (parts.Length is not (1 or 2) || parts.Any(id => !Guid.TryParseExact(id, "N", out _)))
                    throw new InvalidDataException("上次打开项目的记录不完整。请保留当前文件夹并检查备份。");
                // Older backup intakes always changed the project ID. In-place upgrades do not.
                bool committed = registered?.Id == parts[0] && (parts.Length == 1 || parts[1] == installation);
                journal.RequireCurrent();
                if (!committed) Rollback(layout, dir);
                else if ((await layout.ReadManifestAsync(ct).ConfigureAwait(false)).ProjectId != parts[0])
                    throw new InvalidDataException("登记和项目身份不一致，已保留上次操作的管理文件。请检查备份。");
            }
            journal.RequireCurrent();
            CleanFiles(dir);
        }
        if (journal.Current) RemoveEmpty(dir);
    }

    internal static async Task PublishAsync(ProjectLayout layout, ProjectManifest manifest, ProjectLocationPlan plan,
        Func<Task> register, CancellationToken ct, bool backup = false, Action? finishing = null,
        ProjectSource? source = null, string? installation = null, bool upgrade = false,
        bool repair = false, bool applyLocation = true)
    {
        using var owned = source is null ? await ProjectSource.OpenAsync(layout, ct).ConfigureAwait(false) : null;
        source ??= owned!;
        source.RequireClosed();
        string db = layout.DatabasePath;
        string dir = Path.Combine(layout.ScifileDirectory, Journal);
        if (Directory.Exists(dir)) throw new IOException("上次项目检查尚未完成，请重新打开。");
        bool protect = (upgrade || repair) && !backup;
        CheckStorage(layout, protect);
        Directory.CreateDirectory(dir);
        var journal = new DirectoryStamp(dir);
        try
        {
            using var gate = Lock(dir);
            bool clean = true;
            try
            {
                string next = Path.Combine(dir, "next.db");
                string? original = null;
                if (protect)
                {
                    original = await ProtectAsync(layout, source, ct, repair).ConfigureAwait(false);
                    File.Copy(original, next);
                }
                else await source.SnapshotAsync(next, ct).ConfigureAwait(false);

                bool pending = await DatabaseMigrator.InspectAsync(next, ct, full: true).ConfigureAwait(false);
                if (pending != upgrade) throw new InvalidDataException("项目版本已变化，请重新打开并核对。");
                if (upgrade)
                    await new DatabaseMigrator(new SqliteConnectionFactory(next, false, false))
                        .MigrateAsync(ct, keepUpgradeCopy: false).ConfigureAwait(false);
                if (repair)
                {
                    await ProjectSearchIndex.CheckCopyAsync(next, true, ct).ConfigureAwait(false);
                    await ProjectSearchIndex.VerifyUnchangedAsync(original!, next, ct).ConfigureAwait(false);
                }
                if (applyLocation) await plan.ApplyAsync(next, ct).ConfigureAwait(false);
                if (await DatabaseMigrator.InspectAsync(next, ct, full: true).ConfigureAwait(false))
                    throw new InvalidDataException("项目升级未完成，已停止替换。");
                await ProjectIntegrity.VerifyAsync(next, layout.CoversDirectory, ct).ConfigureAwait(false);
                var after = await ProjectLocationPlan.ReadAsync(layout, null, null, false, ct, database: next).ConfigureAwait(false);
                if (!after.OldRoot.Equals(layout.Root, StringComparison.OrdinalIgnoreCase) ||
                    !plan.Rows.Select(r => (r.Id, r.Relative, r.Occupied)).SequenceEqual(
                        after.Rows.Select(r => (r.Id, r.Relative, r.Occupied))))
                    throw new InvalidDataException("升级后的记录位置不一致，已停止替换。");
                string nextManifest = Path.Combine(dir, "next.json");
                await WriteDurableAsync(nextManifest, manifest.ToJson(), ct).ConfigureAwait(false);
                if (ProjectManifest.FromJson(await File.ReadAllTextAsync(nextManifest, ct).ConfigureAwait(false)) != manifest)
                    throw new InvalidDataException("升级后的项目身份核对失败。");
                string marker = installation is null ? manifest.ProjectId : $"{manifest.ProjectId}\n{installation}";
                await WriteDurableAsync(Path.Combine(dir, "prepare"), marker, ct).ConfigureAwait(false);
                finishing?.Invoke();
                ct.ThrowIfCancellationRequested();
                journal.RequireCurrent();
                // After ready, either publish and register together or recover. No cancellable writes.
                File.Move(Path.Combine(dir, "prepare"), Path.Combine(dir, "ready"));
                clean = false;
                source.ReleaseFiles();
                try
                {
                    foreach (string suffix in new[] { "-wal", "-shm" })
                        if (File.Exists(db + suffix)) File.Move(db + suffix, Path.Combine(dir, "old.db" + suffix));
                    File.Replace(next, db, Path.Combine(dir, "old.db"));
                    File.Replace(nextManifest, layout.ManifestPath, Path.Combine(dir, "old.json"));
                    if (backup) File.Move(Path.Combine(layout.ScifileDirectory, ListName), Path.Combine(dir, "old.list"));
                    journal.RequireCurrent();
                    await register().ConfigureAwait(false);
                }
                catch
                {
                    journal.RequireCurrent();
                    Rollback(layout, dir);
                    clean = true;
                    throw;
                }
                clean = true;
            }
            finally
            {
                if (clean && journal.Current) CleanFiles(dir);
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 13)
        {
            throw new IOException("磁盘空间不足，未能完成项目检查。请释放空间后重试。", ex);
        }
        catch (SqliteException ex)
        {
            throw new InvalidDataException(repair ? "搜索重建未通过检查。请保留原项目并检查备份。" :
                "临时管理副本未通过迁移或完整性检查，未能完成升级。请保留原项目并检查备份。", ex);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 39 or 112)
        {
            throw new IOException("磁盘空间不足，请释放空间后重新打开项目。", ex);
        }
        finally { if (journal.Current) RemoveEmpty(dir); }
    }

    private static void CheckStorage(ProjectLayout layout, bool protect)
    {
        foreach (string path in new[] { layout.DatabasePath, layout.ManifestPath })
            if ((File.GetAttributes(path) & (FileAttributes.ReadOnly | FileAttributes.ReparsePoint)) != 0)
                throw new UnauthorizedAccessException("项目管理文件只读或不可替换，请检查项目位置和写入权限。");
        string root = Path.GetPathRoot(layout.DatabasePath)!;
        long bytes = new FileInfo(layout.DatabasePath).Length;
        if (new FileInfo(layout.DatabasePath + "-wal") is { Exists: true } wal) bytes += wal.Length;
        if (OperatingSystem.IsWindows())
        {
            if (!GetDiskFreeSpaceExW(layout.ScifileDirectory, out long available, 0, 0))
                throw new IOException("无法确认项目所在磁盘的可用空间，请检查项目位置和权限。");
            RequireSpace(available, bytes, protect);
        }
        else RequireSpace(new DriveInfo(root).AvailableFreeSpace, bytes, protect);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode,
        ExactSpelling = true)]
    private static extern bool GetDiskFreeSpaceExW(string directory, out long available, nint total, nint free);

    internal static void RequireSpace(long available, long bytes, bool protect)
    {
        // Retained snapshot, staged database and temporary SQLite journal. Actual write errors remain authoritative.
        if (available < checked(bytes * (protect ? 3L : 2L) + 1024 * 1024))
            throw new IOException("磁盘空间不足，无法安全准备项目管理副本。请释放空间后重新打开。");
    }

    internal static async Task<string> ProtectAsync(ProjectLayout layout, ProjectSource source, CancellationToken ct, bool repair = false)
    {
        string prefix = repair ? "pre-search" : "pre-upgrade";
        string target = Path.Combine(layout.ScifileDirectory, $"{prefix}-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.CreateVersion7():N}");
        string pending = Path.Combine(layout.ScifileDirectory, Journal, "protection");
        try
        {
            if (Directory.Exists(pending) || File.Exists(pending)) throw new IOException("保护副本暂存位置已被占用。");
            Directory.CreateDirectory(pending);
            string original = Path.Combine(pending, ProjectLayout.DatabaseFileName);
            await source.SnapshotAsync(original, ct).ConfigureAwait(false);
            string identity = Path.Combine(pending, ProjectLayout.ManifestFileName);
            File.Copy(layout.ManifestPath, identity);
            using (var file = File.Open(identity, FileMode.Open, FileAccess.Write, FileShare.None)) file.Flush(true);
            if (await DatabaseMigrator.InspectAsync(original, ct, full: true, immutable: true).ConfigureAwait(false) == repair ||
                ProjectManifest.FromJson(await File.ReadAllTextAsync(identity, ct)
                    .ConfigureAwait(false)) != await layout.ReadManifestAsync(ct).ConfigureAwait(false))
                throw new InvalidDataException("原整理信息或身份核对失败。");
            Directory.Move(pending, target);
            return Path.Combine(target, ProjectLayout.DatabaseFileName);
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 13) { throw; }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 39 or 112) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException)
        {
            throw new IOException(repair ? "无法保存原管理副本，已停止重建搜索。请检查权限和磁盘空间。" :
                "无法保存升级前的管理副本，已停止升级。请检查写入权限和磁盘空间后重试。", ex);
        }
    }

    private static async Task WriteDurableAsync(string path, string content, CancellationToken ct)
    {
        await File.WriteAllTextAsync(path, content, ct).ConfigureAwait(false);
        using var file = File.Open(path, FileMode.Open, FileAccess.Write, FileShare.None);
        file.Flush(true);
    }

    private static void Rollback(ProjectLayout layout, string dir)
    {
        Restore("old.list", Path.Combine(layout.ScifileDirectory, ListName));
        Restore("old.json", layout.ManifestPath);
        Restore("old.db", layout.DatabasePath);
        Restore("old.db-wal", layout.DatabasePath + "-wal");
        Restore("old.db-shm", layout.DatabasePath + "-shm");

        void Restore(string name, string target)
        {
            string path = Path.Combine(dir, name);
            if (File.Exists(path)) File.Move(path, target, overwrite: true);
        }
    }

    private static void CleanFiles(string dir)
    {
        try
        {
            foreach (string name in new[] { "ready", "prepare", "old.list", "old.json", "old.db",
                         "old.db-wal", "old.db-shm", "next.json", "next.db", "next.db-shm", "next.db-wal", "next.db-journal" })
                File.Delete(Path.Combine(dir, name));
            var incomplete = Path.Combine(dir, "protection");
            if (Directory.Exists(incomplete) && !File.GetAttributes(incomplete).HasFlag(FileAttributes.ReparsePoint))
            {
                foreach (string suffix in new[] { "", "-wal", "-shm", "-journal" })
                    File.Delete(Path.Combine(incomplete, ProjectLayout.DatabaseFileName + suffix));
                File.Delete(Path.Combine(incomplete, ProjectLayout.ManifestFileName));
                RemoveEmpty(incomplete);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static void RemoveEmpty(string dir)
    {
        try { Directory.Delete(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
