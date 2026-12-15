using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SciFile.Core.Data;
using SciFile.Core.Domain;
using SciFile.Core.Projects;
using SciFile.Core.Scanning;
using SciFile.Core.Search;

namespace SciFile.Core.Services;

/// <summary>
/// 文件生命周期服务：监测根目录管理、分页浏览、回收站、永久删除与空壳接管重定位。
/// </summary>
public sealed partial class FileLifecycleService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteWriteQueue _writeQueue;

    private readonly ProjectLayout? _layout;

    public FileLifecycleService(SqliteConnectionFactory connectionFactory, SqliteWriteQueue writeQueue, ProjectLayout? layout = null)
    {
        _connectionFactory = connectionFactory;
        _writeQueue = writeQueue;
        _layout = layout;
    }

    public async Task<IReadOnlyList<ScanRootEntry>> GetScanRootsAsync(CancellationToken cancellationToken = default)
    {
        var roots = new List<ScanRootEntry>();
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, guid, entry_type, root_path, root_path_key, include_subdirs, is_enabled, created_at
            FROM scan_roots
            ORDER BY id ASC;
            """;

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            roots.Add(new ScanRootEntry(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetInt64(5) == 1,
                reader.GetInt64(6) == 1,
                reader.GetInt64(7)));
        }

        return roots;
    }

    public async Task AddDirectoryRootAsync(
        string directoryPath,
        bool includeSubdirs = true,
        CancellationToken cancellationToken = default)
    {
        string display = PathNormalizer.NormalizeDisplayPath(directoryPath);
        string key = PathNormalizer.ToPathKey(display);

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO scan_roots (guid, entry_type, root_path, root_path_key, include_subdirs, is_enabled, created_at)
                VALUES ($guid, 'dir', $path, $key, $inc, 1, $now);
                """;
            cmd.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
            cmd.Parameters.AddWithValue("$path", display);
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$inc", includeSubdirs ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task EnsureProjectScanRootAsync(string root, CancellationToken cancellationToken = default) =>
        _writeQueue.EnqueueHighAsync((conn, tx, ct) => ProjectDatabasePaths.EnsureScanRootAsync(conn, tx, root, ct),
            cancellationToken);

    public async Task<(ManualAddConflict Conflict, long? ExistingObjectId)> CheckManualAddFileAsync(
        string filePath,
        CancellationToken cancellationToken = default)
    {
        string key = PathNormalizer.ToPathKey(filePath);
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT o.id, o.record_status
            FROM files f
            INNER JOIN objects o ON o.id = f.object_id
            WHERE f.path_key = $key AND f.file_status != 'detached'
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$key", key);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return (ManualAddConflict.None, null);
        }

        long id = reader.GetInt64(0);
        string status = reader.GetString(1);
        return status == "trashed"
            ? (ManualAddConflict.OccupiedByTrashed, id)
            : (ManualAddConflict.AlreadyActive, id);
    }

    public async Task<IReadOnlySet<string>> GetRegisteredImportPathKeysAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT path_key FROM files WHERE file_status != 'detached' AND path_key IS NOT NULL;";
        var paths = new HashSet<string>(StringComparer.Ordinal);
        await using var rows = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false)) paths.Add(rows.GetString(0));
        return paths;
    }

    public async Task<IReadOnlyDictionary<string, long>> ResolveImportedFilesAsync(
        IReadOnlyList<string> paths, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.path_key, o.id FROM files f JOIN objects o ON o.id = f.object_id
            WHERE f.file_status != 'detached' AND o.record_status != 'trashed'
                AND f.path_key IN (SELECT value FROM json_each($paths));
            """;
        cmd.Parameters.AddWithValue("$paths", JsonSerializer.Serialize(paths.Select(PathNormalizer.ToPathKey).Distinct()));
        var result = new Dictionary<string, long>();
        await using var rows = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await rows.ReadAsync(cancellationToken).ConfigureAwait(false)) result[rows.GetString(0)] = rows.GetInt64(1);
        return result;
    }

    public async Task AddSingleFileAsync(
        string filePath,
        bool deleteExistingTrashed = false,
        CancellationToken cancellationToken = default)
    {
        string display = PathNormalizer.NormalizeDisplayPath(filePath);
        string key = PathNormalizer.ToPathKey(display);
        string parentKey = PathNormalizer.ToParentDirKey(display);
        string longPath = PathNormalizer.ToLongPath(display);
        var info = new FileInfo(longPath);

        bool exists = info.Exists;
        long size = 0;
        DateTime? lastWrite = null;
        string? identity = null;
        if (exists)
        {
            using var handle = WindowsVolume.Open(display);
            if (handle.IsInvalid) throw new IOException("无法读取文件信息，请检查文件是否仍然可用。");
            (identity, size, lastWrite) = FileIdentity.ReadMetadata(handle);
        }
        long mtime = lastWrite is DateTime observed ? new DateTimeOffset(observed).ToUnixTimeSeconds() : 0;
        string name = info.Name;
        string nameKey = name.ToLowerInvariant();
        string ext = info.Extension.ToLowerInvariant();

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            await using (var checkCmd = conn.CreateCommand())
            {
                checkCmd.Transaction = tx;
                checkCmd.CommandText = """
                    SELECT o.id, o.record_status
                    FROM files f
                    INNER JOIN objects o ON o.id = f.object_id
                    WHERE f.path_key = $key AND f.file_status != 'detached'
                    LIMIT 1;
                    """;
                checkCmd.Parameters.AddWithValue("$key", key);
                await using var reader = await checkCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    long existingId = reader.GetInt64(0);
                    string existingStatus = reader.GetString(1);
                    if (existingStatus == "trashed" && deleteExistingTrashed)
                    {
                        await reader.DisposeAsync().ConfigureAwait(false);
                        await using var delCmd = conn.CreateCommand();
                        delCmd.Transaction = tx;
                        delCmd.CommandText = "DELETE FROM objects WHERE id = $id;";
                        delCmd.Parameters.AddWithValue("$id", existingId);
                        await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                    else
                    {
                        return;
                    }
                }
            }

            await using var objCmd = conn.CreateCommand();
            objCmd.Transaction = tx;
            objCmd.CommandText = """
                INSERT INTO objects (guid, kind, record_status, summary, created_at, updated_at)
                VALUES ($guid, 'file', 'active', '', $now, $now);
                SELECT last_insert_rowid();
                """;
            objCmd.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
            objCmd.Parameters.AddWithValue("$now", now);
            long objId = (long)(await objCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);

            await using var fileCmd = conn.CreateCommand();
            fileCmd.Transaction = tx;
            fileCmd.CommandText = """
                INSERT INTO files (object_id, display_path, path_key, parent_dir_key, name, name_key, ext,
                                   size_bytes, mtime_utc, mtime_utc_ticks, file_status, revision, file_identity)
                VALUES ($id, $display, $key, $parent, $name, $nameKey, $ext, $size, $mtime, $ticks, $status, 1, $identity);
                """;
            fileCmd.Parameters.AddWithValue("$id", objId);
            fileCmd.Parameters.AddWithValue("$display", display);
            fileCmd.Parameters.AddWithValue("$key", key);
            fileCmd.Parameters.AddWithValue("$parent", parentKey);
            fileCmd.Parameters.AddWithValue("$name", name);
            fileCmd.Parameters.AddWithValue("$nameKey", nameKey);
            fileCmd.Parameters.AddWithValue("$ext", ext);
            fileCmd.Parameters.AddWithValue("$size", size);
            fileCmd.Parameters.AddWithValue("$mtime", mtime);
            fileCmd.Parameters.AddWithValue("$ticks", (object?)lastWrite?.Ticks ?? DBNull.Value);
            fileCmd.Parameters.AddWithValue("$status", exists ? "accessible" : "missing");
            fileCmd.Parameters.AddWithValue("$identity", (object?)identity ?? DBNull.Value);
            await fileCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await using var rootCmd = conn.CreateCommand();
            rootCmd.Transaction = tx;
            rootCmd.CommandText = """
                INSERT OR IGNORE INTO scan_roots (guid, entry_type, root_path, root_path_key, include_subdirs, is_enabled, created_at)
                VALUES ($guid, 'file', $display, $key, 0, 1, $now);
                """;
            rootCmd.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
            rootCmd.Parameters.AddWithValue("$display", display);
            rootCmd.Parameters.AddWithValue("$key", key);
            rootCmd.Parameters.AddWithValue("$now", now);
            await rootCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetScanRootIncludeSubdirsAsync(long rootId, bool includeSubdirs, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE scan_roots SET include_subdirs = $inc WHERE id = $id;";
            cmd.Parameters.AddWithValue("$inc", includeSubdirs ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", rootId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task RemoveScanRootAsync(long rootId, CancellationToken cancellationToken = default)
        => RemoveScanRootAsync(rootId, removeManagedRecords: false, progress: null, cancellationToken: cancellationToken);

    public async Task<ScanRootRemovalPreview?> PreviewSubdirCleanupAsync(
        long rootId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        (string RootPath, string RootPathKey, bool IncludeSubdirs)? root =
            await ReadScanRootAsync(conn, null, rootId, cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return null;
        }

        List<ScanRootEntry> otherRoots = (await GetScanRootsAsync(cancellationToken).ConfigureAwait(false))
            .Where(r => r.Id != rootId && r.IsEnabled)
            .ToList();

        return await BuildCleanupPreviewAsync(
            conn,
            rootId,
            root.Value.RootPath,
            root.Value.RootPathKey,
            includeSubdirs: true,
            subfoldersOnly: true,
            otherRoots,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ScanRootRemovalResult> CleanupSubdirRecordsAsync(
        long rootId,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await using var readConn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        (string RootPath, string RootPathKey, bool IncludeSubdirs)? root =
            await ReadScanRootAsync(readConn, null, rootId, cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return new ScanRootRemovalResult(0);
        }

        List<ScanRootEntry> otherRoots = (await GetScanRootsAsync(cancellationToken).ConfigureAwait(false))
            .Where(r => r.Id != rootId && r.IsEnabled)
            .ToList();

        return await ExecuteBatchedRecordDeletionAsync(
            root.Value.RootPathKey,
            includeSubdirs: true,
            subfoldersOnly: true,
            otherRoots,
            progress,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ScanRootRemovalPreview?> PreviewScanRootRemovalAsync(
        long rootId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        (string RootPath, string RootPathKey, bool IncludeSubdirs)? root =
            await ReadScanRootAsync(conn, null, rootId, cancellationToken).ConfigureAwait(false);
        if (root is null)
        {
            return null;
        }

        List<ScanRootEntry> otherRoots = (await GetScanRootsAsync(cancellationToken).ConfigureAwait(false))
            .Where(r => r.Id != rootId && r.IsEnabled)
            .ToList();

        return await BuildCleanupPreviewAsync(
            conn,
            rootId,
            root.Value.RootPath,
            root.Value.RootPathKey,
            root.Value.IncludeSubdirs,
            subfoldersOnly: false,
            otherRoots,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<ScanRootRemovalPreview> BuildCleanupPreviewAsync(
        SqliteConnection conn,
        long rootId,
        string rootPath,
        string rootPathKey,
        bool includeSubdirs,
        bool subfoldersOnly,
        IReadOnlyList<ScanRootEntry> otherRoots,
        CancellationToken cancellationToken)
    {
        var whereSql = new StringBuilder("o.kind = 'file' AND f.file_status != 'detached'");
        await using var countCmd = conn.CreateCommand();
        AppendRootCleanupScopeSql(whereSql, countCmd, rootPathKey, includeSubdirs, subfoldersOnly, otherRoots);
        countCmd.CommandText = $"SELECT COUNT(1) FROM objects o INNER JOIN files f ON f.object_id = o.id WHERE {whereSql};";
        int totalCount = Convert.ToInt32((long)(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L));

        await using var userCmd = conn.CreateCommand();
        var userWhere = new StringBuilder("o.kind = 'file' AND f.file_status != 'detached'");
        AppendRootCleanupScopeSql(userWhere, userCmd, rootPathKey, includeSubdirs, subfoldersOnly, otherRoots);
        userCmd.CommandText = $"""
            SELECT COUNT(1)
            FROM objects o
            INNER JOIN files f ON f.object_id = o.id
            WHERE {userWhere}
              AND ({FileRecordProtection.HasUserData});
            """;
        int withUserDataCount = Convert.ToInt32((long)(await userCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L));

        await using var linkCmd = conn.CreateCommand();
        var linkWhere = new StringBuilder("o.kind = 'file' AND f.file_status != 'detached'");
        AppendRootCleanupScopeSql(linkWhere, linkCmd, rootPathKey, includeSubdirs, subfoldersOnly, otherRoots);
        linkCmd.CommandText = $"""
            SELECT COUNT(DISTINCT fl.id)
            FROM file_links fl
            WHERE fl.object_a_id IN (
                SELECT o.id FROM objects o INNER JOIN files f ON f.object_id = o.id WHERE {linkWhere}
            )
               OR fl.object_b_id IN (
                SELECT o.id FROM objects o INNER JOIN files f ON f.object_id = o.id WHERE {linkWhere}
            );
            """;
        int linkCount = Convert.ToInt32((long)(await linkCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L));

        int coveredByOthersCount = 0;
        if (subfoldersOnly && otherRoots.Count > 0)
        {
            await using var allSubCmd = conn.CreateCommand();
            allSubCmd.CommandText = """
                SELECT COUNT(1)
                FROM objects o
                INNER JOIN files f ON f.object_id = o.id
                WHERE o.kind = 'file' AND f.file_status != 'detached'
                  AND f.parent_dir_key LIKE $dirPrefix ESCAPE '\';
                """;
            allSubCmd.Parameters.AddWithValue("$dirPrefix", FileQueryFilterBuilder.BuildDirPrefixLikePattern(rootPathKey));
            int allSubdirCount = Convert.ToInt32((long)(await allSubCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L));
            coveredByOthersCount = Math.Max(0, allSubdirCount - totalCount);
        }

        return new ScanRootRemovalPreview(rootId, rootPath, includeSubdirs, totalCount, withUserDataCount, linkCount, coveredByOthersCount);
    }

    public async Task<ScanRootRemovalResult> RemoveScanRootAsync(
        long rootId,
        bool removeManagedRecords,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!removeManagedRecords)
        {
            await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM scan_roots WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", rootId);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
            return new ScanRootRemovalResult(0);
        }

        string? rootKey = null;
        bool includeSubdirs = true;
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            (string RootPath, string RootPathKey, bool IncludeSubdirs)? root =
                await ReadScanRootAsync(conn, tx, rootId, ct).ConfigureAwait(false);
            if (root is not null)
            {
                rootKey = root.Value.RootPathKey;
                includeSubdirs = root.Value.IncludeSubdirs;
            }

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM scan_roots WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", rootId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        if (rootKey is null)
        {
            return new ScanRootRemovalResult(0);
        }

        List<ScanRootEntry> otherRoots = (await GetScanRootsAsync(cancellationToken).ConfigureAwait(false))
            .Where(r => r.Id != rootId && r.IsEnabled)
            .ToList();

        // 若该目录下还有曾单独添加、且不被其它剩余监测目录覆盖的单文件根记录，一并清除以免后续重扫静默复活。
        var otherDirRoots = otherRoots.Where(r => r.EntryType == "dir").ToList();
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cleanSingleRoots = conn.CreateCommand();
            cleanSingleRoots.Transaction = tx;
            var sql = new StringBuilder(includeSubdirs
                ? "DELETE FROM scan_roots WHERE entry_type = 'file' AND root_path_key LIKE $dirPrefix ESCAPE '\\'"
                : "DELETE FROM scan_roots WHERE entry_type = 'file' AND root_path_key LIKE $dirPrefix ESCAPE '\\' AND root_path_key NOT LIKE $nestedPrefix ESCAPE '\\'");
            string prefix = FileQueryFilterBuilder.BuildDirPrefixLikePattern(rootKey);
            cleanSingleRoots.Parameters.AddWithValue("$dirPrefix", prefix);
            if (!includeSubdirs)
            {
                cleanSingleRoots.Parameters.AddWithValue("$nestedPrefix", prefix + @"\\" + "%");
            }

            int idx = 0;
            foreach (ScanRootEntry other in otherDirRoots)
            {
                string otherPrefix = FileQueryFilterBuilder.BuildDirPrefixLikePattern(other.RootPathKey);
                if (other.IncludeSubdirs)
                {
                    sql.Append($" AND NOT (root_path_key LIKE $otherSinglePrefix_{idx} ESCAPE '\\')");
                    cleanSingleRoots.Parameters.AddWithValue($"$otherSinglePrefix_{idx}", otherPrefix);
                }
                else
                {
                    sql.Append($" AND NOT (root_path_key LIKE $otherSinglePrefix_{idx} ESCAPE '\\' AND root_path_key NOT LIKE $otherSingleNested_{idx} ESCAPE '\\')");
                    cleanSingleRoots.Parameters.AddWithValue($"$otherSinglePrefix_{idx}", otherPrefix);
                    cleanSingleRoots.Parameters.AddWithValue($"$otherSingleNested_{idx}", otherPrefix + @"\\" + "%");
                }
                idx++;
            }
            sql.Append(';');
            cleanSingleRoots.CommandText = sql.ToString();
            await cleanSingleRoots.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        return await ExecuteBatchedRecordDeletionAsync(
            rootKey,
            includeSubdirs,
            subfoldersOnly: false,
            otherRoots,
            progress,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<ScanRootRemovalResult> ExecuteBatchedRecordDeletionAsync(
        string rootKey,
        bool includeSubdirs,
        bool subfoldersOnly,
        IReadOnlyList<ScanRootEntry> otherRoots,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        const int chunkLimit = 1000;
        int totalDeleted = 0;
        while (true)
        {
            int batchDeleted = 0;
            await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
            {
                await using var delCmd = conn.CreateCommand();
                delCmd.Transaction = tx;
                var whereSql = new StringBuilder("o.kind = 'file' AND f.file_status != 'detached'");
                AppendRootCleanupScopeSql(whereSql, delCmd, rootKey, includeSubdirs, subfoldersOnly, otherRoots);
                delCmd.CommandText = $"""
                    DELETE FROM objects
                    WHERE id IN (
                        SELECT o.id
                        FROM objects o
                        INNER JOIN files f ON f.object_id = o.id
                        WHERE {whereSql}
                        LIMIT $chunk
                    );
                    """;
                delCmd.Parameters.AddWithValue("$chunk", chunkLimit);
                batchDeleted = await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);

            totalDeleted += batchDeleted;
            if (batchDeleted > 0)
            {
                progress?.Report(totalDeleted);
            }
            if (batchDeleted < chunkLimit)
            {
                break;
            }
        }

        return new ScanRootRemovalResult(totalDeleted);
    }

    private static void AppendRootCleanupScopeSql(
        StringBuilder whereSql,
        SqliteCommand cmd,
        string rootPathKey,
        bool includeSubdirs,
        bool subfoldersOnly,
        IReadOnlyList<ScanRootEntry> otherRoots)
    {
        if (subfoldersOnly)
        {
            whereSql.Append(" AND f.parent_dir_key LIKE $dirPrefix ESCAPE '\\'");
            cmd.Parameters.AddWithValue("$dirPrefix", FileQueryFilterBuilder.BuildDirPrefixLikePattern(rootPathKey));
        }
        else if (includeSubdirs)
        {
            whereSql.Append(" AND (f.parent_dir_key = $dirKey OR f.parent_dir_key LIKE $dirPrefix ESCAPE '\\')");
            cmd.Parameters.AddWithValue("$dirKey", rootPathKey);
            cmd.Parameters.AddWithValue("$dirPrefix", FileQueryFilterBuilder.BuildDirPrefixLikePattern(rootPathKey));
        }
        else
        {
            whereSql.Append(" AND f.parent_dir_key = $dirKey");
            cmd.Parameters.AddWithValue("$dirKey", rootPathKey);
        }

        int idx = 0;
        foreach (ScanRootEntry other in otherRoots)
        {
            if (other.EntryType == "file")
            {
                whereSql.Append($" AND f.path_key != $otherFile_{idx}");
                cmd.Parameters.AddWithValue($"$otherFile_{idx}", other.RootPathKey);
            }
            else if (other.IncludeSubdirs)
            {
                whereSql.Append($" AND NOT (f.parent_dir_key = $otherDir_{idx} OR f.parent_dir_key LIKE $otherDirPrefix_{idx} ESCAPE '\\')");
                cmd.Parameters.AddWithValue($"$otherDir_{idx}", other.RootPathKey);
                cmd.Parameters.AddWithValue($"$otherDirPrefix_{idx}", FileQueryFilterBuilder.BuildDirPrefixLikePattern(other.RootPathKey));
            }
            else
            {
                whereSql.Append($" AND f.parent_dir_key != $otherDir_{idx}");
                cmd.Parameters.AddWithValue($"$otherDir_{idx}", other.RootPathKey);
            }
            idx++;
        }
    }

    private static async Task<(string RootPath, string RootPathKey, bool IncludeSubdirs)?> ReadScanRootAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        long rootId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT root_path, root_path_key, include_subdirs FROM scan_roots WHERE id = $id;";
        cmd.Parameters.AddWithValue("$id", rootId);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (!await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return null;
        }
        return (reader.GetString(0), reader.GetString(1), reader.GetInt64(2) == 1);
    }

    public async Task<IReadOnlyList<IgnoreRuleEntry>> GetIgnoreRulesAsync(CancellationToken cancellationToken = default)
    {
        var rules = new List<IgnoreRuleEntry>();
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, rule_type, rule_key, note, is_enabled, created_at
            FROM ignore_rules
            ORDER BY rule_type ASC, id ASC;
            """;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rules.Add(new IgnoreRuleEntry(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetString(3),
                reader.GetInt64(4) == 1,
                reader.GetInt64(5)));
        }
        return rules;
    }

    public async Task AddIgnorePatternAsync(string pattern, string? note = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        string trimmed = pattern.Trim();
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO ignore_rules (rule_type, rule_key, note, is_enabled, created_at)
                VALUES ('pattern', $key, $note, 1, $now)
                ON CONFLICT(rule_type, rule_key) DO UPDATE SET
                    is_enabled = 1,
                    note = COALESCE(excluded.note, ignore_rules.note);
                """;
            cmd.Parameters.AddWithValue("$key", trimmed);
            cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetIgnoreRuleEnabledAsync(long ruleId, bool enabled, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE ignore_rules SET is_enabled = $en WHERE id = $id;";
            cmd.Parameters.AddWithValue("$en", enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", ruleId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteIgnoreRuleAsync(long ruleId, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM ignore_rules WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", ruleId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> GetDistinctExtensionsAsync(CancellationToken cancellationToken = default)
    {
        var exts = new List<string>();
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT ext
            FROM files
            WHERE ext IS NOT NULL AND trim(ext) != '' AND file_status != 'detached'
            ORDER BY ext ASC;
            """;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            exts.Add(reader.GetString(0));
        }
        return exts;
    }

    /// <summary>Locate one sorted page without loading all preceding records into the UI.</summary>
    public async Task<int?> FindBrowsePageOffsetAsync(
        BrowseFilter filter, long objectId, int pageSize = 200, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        var sql = new StringBuilder($"""
            WITH ranked AS (
                SELECT o.id, ROW_NUMBER() OVER ({FileSortSql.OrderBy(filter)}) - 1 AS position
                FROM objects o
                LEFT JOIN files f ON f.object_id = o.id
                LEFT JOIN entities e ON e.object_id = o.id
                WHERE (o.kind != 'file' OR (f.object_id IS NOT NULL AND f.file_status != 'detached'))
            """);
        FileQueryFilterBuilder.AppendWhereClauses(sql, cmd, filter);
        sql.Append(") SELECT (position / $pageSize) * $pageSize FROM ranked WHERE id = $targetId;");
        cmd.CommandText = sql.ToString();
        cmd.Parameters.AddWithValue("$pageSize", Math.Clamp(pageSize, 1, 1000));
        cmd.Parameters.AddWithValue("$targetId", objectId);
        object? result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return result is null or DBNull ? null : Convert.ToInt32(result);
    }

    public async Task<BrowsePageResult> BrowsePageAsync(
        BrowseFilter filter,
        int offset = 0,
        int limit = 200,
        CancellationToken cancellationToken = default,
        long? objectId = null)
    {
        int safeOffset = Math.Max(0, offset);
        int safeLimit = Math.Clamp(limit, 1, 1000);
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var countCmd = conn.CreateCommand();
        var countSql = new StringBuilder("""
            SELECT COUNT(1)
            FROM objects o
            LEFT JOIN files f ON f.object_id = o.id
            LEFT JOIN entities e ON e.object_id = o.id
            WHERE (o.kind != 'file' OR (f.object_id IS NOT NULL AND f.file_status != 'detached'))
            """);
        FileQueryFilterBuilder.AppendWhereClauses(countSql, countCmd, filter, objectId);
        countSql.Append(';');
        countCmd.CommandText = countSql.ToString();
        int totalCount = Convert.ToInt32((long)(await countCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L));

        await using var queryCmd = conn.CreateCommand();
        var querySql = new StringBuilder(BrowseRowQuery);
        FileQueryFilterBuilder.AppendWhereClauses(querySql, queryCmd, filter, objectId);
        querySql.AppendLine().AppendLine(FileSortSql.OrderBy(filter)).AppendLine("LIMIT $limit OFFSET $offset;");
        queryCmd.CommandText = querySql.ToString();
        queryCmd.Parameters.AddWithValue("$limit", safeLimit);
        queryCmd.Parameters.AddWithValue("$offset", safeOffset);
        return new BrowsePageResult(await ReadBrowseRowsAsync(queryCmd, cancellationToken).ConfigureAwait(false), totalCount);
    }

    public async Task<IReadOnlyList<BrowseRow>> ReadBrowseRowsByIdAsync(IReadOnlyCollection<long> ids,
        CancellationToken cancellationToken = default)
    {
        if (ids.Count == 0) return [];
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        string[] parameters = ids.Select((id, index) =>
        {
            string name = $"$record{index}";
            cmd.Parameters.AddWithValue(name, id);
            return name;
        }).ToArray();
        cmd.CommandText = BrowseRowQuery + $" AND o.id IN ({string.Join(", ", parameters)});";
        return await ReadBrowseRowsAsync(cmd, cancellationToken).ConfigureAwait(false);
    }

    private static readonly string BrowseRowQuery = $"""
            SELECT o.id, o.guid,
                   COALESCE(f.name, e.title, ''),
                   COALESCE(f.ext, ''),
                   COALESCE(f.display_path, e.code, ''),
                   COALESCE(f.path_key, e.title_key, ''),
                   COALESCE(f.size_bytes, 0),
                   COALESCE(f.mtime_utc, o.updated_at),
                   COALESCE(f.file_status, 'accessible'),
                   o.record_status,
                   COALESCE(f.revision, 1),
                   o.summary,
                   o.kind,
                   COALESCE(e.code, ''),
                   o.created_at,
                   {FileSortSql.ModifiedTimeExpression},
                   COALESCE(f.identity_changed, 0)
            FROM objects o
            LEFT JOIN files f ON f.object_id = o.id
            LEFT JOIN entities e ON e.object_id = o.id
            WHERE (o.kind != 'file' OR (f.object_id IS NOT NULL AND f.file_status != 'detached'))
            """;

    private static async Task<List<BrowseRow>> ReadBrowseRowsAsync(SqliteCommand queryCmd, CancellationToken cancellationToken)
    {
        var rows = new List<BrowseRow>();
        await using var reader = await queryCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            rows.Add(new BrowseRow(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                ParseFileStatus(reader.GetString(8)),
                ParseRecordStatus(reader.GetString(9)),
                reader.GetInt64(10),
                reader.GetString(11),
                ObjectKindHelper.Parse(reader.GetString(12)),
                reader.GetString(13),
                reader.GetInt64(14),
                reader.IsDBNull(15) ? null : reader.GetInt64(15),
                reader.GetInt64(16) != 0));
        }

        return rows;
    }

    public Task MoveToTrashAsync(long objectId, CancellationToken cancellationToken = default)
        => SetRecordStatusAsync(objectId, "trashed", cancellationToken);

    public Task ArchiveAsync(long objectId, CancellationToken cancellationToken = default)
        => SetRecordStatusAsync(objectId, "archived", cancellationToken);

    public Task UnarchiveAsync(long objectId, CancellationToken cancellationToken = default)
        => SetRecordStatusAsync(objectId, "active", cancellationToken);

    public Task RestoreFromTrashAsync(long objectId, CancellationToken cancellationToken = default)
        => SetRecordStatusAsync(objectId, "active", cancellationToken);

    public async Task AcknowledgeFileChangedAsync(long objectId, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE files
                SET file_status = 'accessible'
                WHERE object_id = $id AND file_status = 'changed';
                """;
            cmd.Parameters.AddWithValue("$id", objectId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task PermanentDeleteAsync(
        long objectId,
        bool addExactPathIgnoreRule,
        CancellationToken cancellationToken = default) =>
        PermanentDeleteAsync([objectId], addExactPathIgnoreRule, cancellationToken: cancellationToken);

    public async Task<int> CountAffectedLinksAsync(
        IReadOnlyList<long> objectIds, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await CountAffectedLinksAsync(conn, null, objectIds, cancellationToken).ConfigureAwait(false);
    }

    public async Task PermanentDeleteAsync(
        IReadOnlyList<long> objectIds,
        bool addExactPathIgnoreRule,
        int? expectedLinkCount = null,
        CancellationToken cancellationToken = default)
    {
        long[] ids = objectIds.Distinct().ToArray();
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            if (expectedLinkCount is int count &&
                await CountAffectedLinksAsync(conn, tx, ids, ct).ConfigureAwait(false) != count)
            {
                throw new InvalidOperationException("受影响的关联数量已变化，请重新确认删除。");
            }

            List<long> referrerObjectIds = await EntityService.QueryReferrerObjectIdsAsync(conn, tx, ids, ct).ConfigureAwait(false);

            foreach (long id in ids)
            {
                if (addExactPathIgnoreRule)
                {
                    await using var ignCmd = conn.CreateCommand();
                    ignCmd.Transaction = tx;
                    ignCmd.CommandText = """
                        INSERT INTO ignore_rules (rule_type, rule_key, note, is_enabled, created_at)
                        SELECT 'exact_path', f.path_key, 'Added on permanent delete', 1, $now
                        FROM files f JOIN objects o ON o.id = f.object_id
                        WHERE o.id = $id AND o.kind = 'file' AND o.record_status = 'trashed' AND f.path_key IS NOT NULL
                        ON CONFLICT(rule_type, rule_key) DO UPDATE SET is_enabled = 1;
                        """;
                    ignCmd.Parameters.AddWithValue("$id", id);
                    ignCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    await ignCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using var delCmd = conn.CreateCommand();
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM objects WHERE id = $id AND record_status = 'trashed';";
                delCmd.Parameters.AddWithValue("$id", id);
                if (await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                {
                    throw new InvalidOperationException("只能永久删除仍在回收站中的记录。请刷新后重试。");
                }
            }

            await EntityService.CleanupEmptyObjectRefFieldRowsAsync(conn, tx, referrerObjectIds, ids, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<int> CountAffectedLinksAsync(
        SqliteConnection conn, SqliteTransaction? tx, IReadOnlyList<long> ids, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT COUNT(*) FROM file_links
            WHERE object_a_id IN (SELECT value FROM json_each($ids))
               OR object_b_id IN (SELECT value FROM json_each($ids));
            """;
        cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
    }

    public async Task<RelocationPreview> PreviewRelocationAsync(
        long missingObjectId,
        string targetPath,
        string projectRoot,
        CancellationToken cancellationToken = default)
    {
        string display = PathNormalizer.NormalizeDisplayPath(targetPath);
        string key = PathNormalizer.ToPathKey(display);
        ProjectLayout.ForRoot(projectRoot).RequireResearchFile(display);
        bool existsOnDisk = File.Exists(PathNormalizer.ToLongPath(display));

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT o.id, o.record_status
            FROM files f
            INNER JOIN objects o ON o.id = f.object_id
            WHERE f.path_key = $key AND f.file_status != 'detached'
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$key", key);

        long? occupyingId = null;
        RecordStatus? occupyingStatus = null;
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                occupyingId = reader.GetInt64(0);
                occupyingStatus = ParseRecordStatus(reader.GetString(1));
            }
        }

        if (occupyingId is null || occupyingId == missingObjectId)
        {
            return new RelocationPreview(
                missingObjectId,
                display,
                key,
                existsOnDisk,
                occupyingId,
                occupyingStatus,
                OccupyingIsEmptyShell: false,
                CanApply: existsOnDisk,
                Message: existsOnDisk ? "将把原记录和笔记对应到所选文件。文件不会移动。" : "找不到所选文件，请检查文件位置。");
        }

        if (occupyingStatus == RecordStatus.Trashed)
        {
            return new RelocationPreview(
                missingObjectId,
                display,
                key,
                existsOnDisk,
                occupyingId,
                occupyingStatus,
                OccupyingIsEmptyShell: false,
                CanApply: false,
                Message: "这个文件的记录在「记录回收站」中。请先还原记录，核对后再操作。");
        }

        bool isEmptyShell = await IsEmptyShellAsync(conn, null, occupyingId.Value, cancellationToken).ConfigureAwait(false);
        return new RelocationPreview(
            missingObjectId,
            display,
            key,
            existsOnDisk,
            occupyingId,
            occupyingStatus,
            isEmptyShell,
            CanApply: existsOnDisk && isEmptyShell,
            Message: isEmptyShell
                ? "这个文件有一条空白记录。确认后会保留原记录的笔记、标签等信息，移除重复的空白记录。文件本身不会改变。"
                : "这个文件已有其他整理信息。为避免覆盖，请选择其他文件。");
    }

    public async Task ApplyRelocationAsync(
        RelocationPreview preview, string projectRoot,
        CancellationToken cancellationToken = default)
    {
        if (!preview.CanApply) throw new InvalidOperationException(preview.Message);
        long missingObjectId = preview.MissingObjectId;
        string display = PathNormalizer.NormalizeDisplayPath(preview.TargetDisplayPath);
        string key = PathNormalizer.ToPathKey(display);
        var layout = ProjectLayout.ForRoot(projectRoot);
        string relative = layout.RequireResearchFile(display);
        string parentKey = PathNormalizer.ToParentDirKey(display);
        var info = new FileInfo(PathNormalizer.ToLongPath(display));
        if (!info.Exists)
        {
            throw new FileNotFoundException("找不到所选文件，请检查文件位置。", display);
        }

        long size = info.Length;
        DateTime lastWrite = info.LastWriteTimeUtc;
        long mtime = new DateTimeOffset(lastWrite).ToUnixTimeSeconds();
        string name = info.Name;
        string nameKey = name.ToLowerInvariant();
        string ext = info.Extension.ToLowerInvariant();

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            layout.RequireResearchFile(display);
            info.Refresh();
            if (!info.Exists || info.Length != size || info.LastWriteTimeUtc != lastWrite)
                throw new InvalidOperationException("目标文件已变化，请重新核对。");
            long? occupyingId = null;
            string? occupyingStatus = null;

            await using (var occCmd = conn.CreateCommand())
            {
                occCmd.Transaction = tx;
                occCmd.CommandText = """
                    SELECT o.id, o.record_status
                    FROM files f
                    INNER JOIN objects o ON o.id = f.object_id
                    WHERE f.path_key = $key AND f.file_status != 'detached'
                    LIMIT 1;
                    """;
                occCmd.Parameters.AddWithValue("$key", key);
                await using var reader = await occCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                if (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    occupyingId = reader.GetInt64(0);
                    occupyingStatus = reader.GetString(1);
                }
            }

            if (occupyingId != preview.OccupyingObjectId)
                throw new InvalidOperationException("目标记录已变化，请重新核对。");
            if (occupyingId is not null && occupyingId.Value != missingObjectId)
            {
                if (occupyingStatus == "trashed")
                {
                    throw new InvalidOperationException("这个文件的记录已移入回收站，请先还原记录。");
                }

                bool stillEmptyShell = await IsEmptyShellAsync(conn, tx, occupyingId.Value, ct).ConfigureAwait(false);
                if (!stillEmptyShell)
                {
                    throw new InvalidOperationException("这个文件刚刚有了新的整理信息，无法覆盖。请刷新后重试。");
                }

                await using var delShellCmd = conn.CreateCommand();
                delShellCmd.Transaction = tx;
                delShellCmd.CommandText = "DELETE FROM objects WHERE id = $shellId;";
                delShellCmd.Parameters.AddWithValue("$shellId", occupyingId.Value);
                await delShellCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var updCmd = conn.CreateCommand();
            updCmd.Transaction = tx;
            updCmd.CommandText = """
                UPDATE files
                SET display_path = $display,
                    path_key = $key,
                    project_rel_path = $relative, file_identity = $identity, identity_changed = 0,
                    parent_dir_key = $parent,
                    name = $name,
                    name_key = $nameKey,
                    ext = $ext,
                    revision = revision + CASE WHEN size_bytes IS NOT $size OR mtime_utc IS NOT $mtime OR
                        (mtime_utc_ticks IS NOT NULL AND mtime_utc_ticks != $ticks) THEN 1 ELSE 0 END,
                    size_bytes = $size,
                    mtime_utc = $mtime,
                    mtime_utc_ticks = $ticks,
                    file_status = 'accessible'
                WHERE object_id = $id AND file_status = 'missing'
                  AND EXISTS (SELECT 1 FROM objects WHERE id = $id AND record_status != 'trashed');
                """;
            updCmd.Parameters.AddWithValue("$display", display);
            updCmd.Parameters.AddWithValue("$key", key);
            updCmd.Parameters.AddWithValue("$parent", parentKey);
            updCmd.Parameters.AddWithValue("$relative", relative);
            updCmd.Parameters.AddWithValue("$identity", (object?)FileIdentity.TryRead(display) ?? DBNull.Value);
            updCmd.Parameters.AddWithValue("$name", name);
            updCmd.Parameters.AddWithValue("$nameKey", nameKey);
            updCmd.Parameters.AddWithValue("$ext", ext);
            updCmd.Parameters.AddWithValue("$size", size);
            updCmd.Parameters.AddWithValue("$mtime", mtime);
            updCmd.Parameters.AddWithValue("$ticks", lastWrite.Ticks);
            updCmd.Parameters.AddWithValue("$id", missingObjectId);
            if (await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
            {
                throw new InvalidOperationException("原记录已删除或移入回收站，无法更新文件位置。");
            }
            await SearchDocumentSync.RefreshReferrerExtraTextsAsync(conn, tx, missingObjectId, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private async Task SetRecordStatusAsync(long objectId, string status, CancellationToken cancellationToken)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE objects
                SET record_status = $status, updated_at = $now
                WHERE id = $id;
                """;
            cmd.Parameters.AddWithValue("$status", status);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$id", objectId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await SearchDocumentSync.RefreshReferrerExtraTextsAsync(conn, tx, objectId, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<bool> IsEmptyShellAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        long objectId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"SELECT 1 FROM objects o WHERE o.id = $id AND NOT ({FileRecordProtection.HasUserData});";
        cmd.Parameters.AddWithValue("$id", objectId);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
    }

    /// <summary>这条文件记录是否被标记为“同路径身份变化，疑似被替换”。</summary>
    public async Task<bool> IsIdentityChangedAsync(long objectId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT identity_changed FROM files WHERE object_id = $id;";
        cmd.Parameters.AddWithValue("$id", objectId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L) != 0;
    }

    private static RecordStatus ParseRecordStatus(string raw) => raw switch
    {
        "archived" => RecordStatus.Archived,
        "trashed" => RecordStatus.Trashed,
        _ => RecordStatus.Active
    };

    private static FileAccessStatus ParseFileStatus(string raw) => raw switch
    {
        "changed" => FileAccessStatus.Changed,
        "missing" => FileAccessStatus.Missing,
        "read_failed" => FileAccessStatus.ReadFailed,
        "detached" => FileAccessStatus.Detached,
        _ => FileAccessStatus.Accessible
    };
}
