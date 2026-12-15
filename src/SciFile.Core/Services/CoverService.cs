using System.IO;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using SciFile.Core.Data;
using SciFile.Core.Domain;

namespace SciFile.Core.Services;

/// <summary>
/// 不可变手工封面服务：按 sha256 去重存储封面资产，更新对象引用并在后台清理无引用封面。
/// </summary>
public sealed class CoverService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteWriteQueue _writeQueue;
    private readonly string _coversDir;

    public CoverService(SqliteConnectionFactory connectionFactory, SqliteWriteQueue writeQueue, string coversDir)
    {
        _connectionFactory = connectionFactory;
        _writeQueue = writeQueue;
        _coversDir = Path.GetFullPath(coversDir);
    }

    public string CoversDirectory => _coversDir;

    public async Task<string> SetManualCoverAsync(
        long objectId,
        string sourceImagePath,
        CancellationToken cancellationToken = default, Action<byte[]>? validateImage = null)
    {
        string longSrc = PathNormalizer.ToLongPath(sourceImagePath);
        if (!File.Exists(longSrc))
        {
            throw new FileNotFoundException("封面图片文件不存在", sourceImagePath);
        }

        byte[] bytes = await File.ReadAllBytesAsync(longSrc, cancellationToken).ConfigureAwait(false);
        if (validateImage is not null)
            await Task.Run(() => validateImage(bytes), cancellationToken).ConfigureAwait(false);
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        string ext = Path.GetExtension(sourceImagePath).ToLowerInvariant();
        if (string.IsNullOrEmpty(ext))
        {
            ext = ".png";
        }

        string relPath = $"{sha256}{ext}";
        _connectionFactory.StorageGuard?.RequireCurrent();
        Directory.CreateDirectory(_coversDir);
        string destPath = Path.Combine(_coversDir, relPath);
        if (!File.Exists(destPath))
        {
            string tempDest = Path.Combine(_coversDir, $"{relPath}.{Guid.NewGuid():N}.tmp");
            try
            {
                await File.WriteAllBytesAsync(tempDest, bytes, cancellationToken).ConfigureAwait(false);
                _connectionFactory.StorageGuard?.RequireCurrent();
                File.Move(tempDest, destPath, overwrite: false);
            }
            finally { if (_connectionFactory.StorageGuard?.IsCurrent() != false) File.Delete(tempDest); }
        }

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await using (var insAsset = conn.CreateCommand())
            {
                insAsset.Transaction = tx;
                insAsset.CommandText = """
                    INSERT OR IGNORE INTO cover_assets (guid, rel_path, sha256, size_bytes, created_at)
                    VALUES ($guid, $relPath, $sha256, $size, $now);
                    """;
                insAsset.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
                insAsset.Parameters.AddWithValue("$relPath", relPath);
                insAsset.Parameters.AddWithValue("$sha256", sha256);
                insAsset.Parameters.AddWithValue("$size", bytes.LongLength);
                insAsset.Parameters.AddWithValue("$now", now);
                await insAsset.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            long coverId;
            await using (var idCmd = conn.CreateCommand())
            {
                idCmd.Transaction = tx;
                idCmd.CommandText = "SELECT id FROM cover_assets WHERE rel_path = $relPath;";
                idCmd.Parameters.AddWithValue("$relPath", relPath);
                coverId = (long)(await idCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
            }

            await using var linkCmd = conn.CreateCommand();
            linkCmd.Transaction = tx;
            linkCmd.CommandText = """
                INSERT INTO object_covers (object_id, cover_id, updated_at)
                VALUES ($objId, $coverId, $now)
                ON CONFLICT(object_id) DO UPDATE SET
                    cover_id = excluded.cover_id,
                    updated_at = excluded.updated_at;
                """;
            linkCmd.Parameters.AddWithValue("$objId", objectId);
            linkCmd.Parameters.AddWithValue("$coverId", coverId);
            linkCmd.Parameters.AddWithValue("$now", now);
            await linkCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        return destPath;
    }

    /// <summary>清除对象的手工封面引用；封面资产留给 CollectUnusedCoversAsync 在无引用时清理。</summary>
    public async Task<bool> ClearManualCoverAsync(long objectId, CancellationToken cancellationToken = default)
    {
        int affected = 0;
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM object_covers WHERE object_id = $id;";
            cmd.Parameters.AddWithValue("$id", objectId);
            affected = await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return affected > 0;
    }

    public async Task<string?> GetCoverFilePathAsync(long objectId, CancellationToken cancellationToken = default)
    {
        (string Path, long UpdatedAt)? info = await GetCoverInfoAsync(objectId, cancellationToken).ConfigureAwait(false);
        return info?.Path;
    }

    public async Task<(string Path, long UpdatedAt)?> GetCoverInfoAsync(long objectId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT ca.rel_path, oc.updated_at
            FROM object_covers oc
            INNER JOIN cover_assets ca ON ca.id = oc.cover_id
            WHERE oc.object_id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", objectId);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        string relPath = reader.GetString(0);
        long updatedAt = reader.GetInt64(1);
        string full = Path.Combine(_coversDir, relPath);
        return File.Exists(full) ? (full, updatedAt) : null;
    }

    public async Task<Dictionary<long, (string Path, long UpdatedAt)>> GetCoverInfosAsync(
        IReadOnlyCollection<long> ids, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<long, (string, long)>();
        if (ids.Count == 0) return result;
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT oc.object_id, ca.rel_path, oc.updated_at
            FROM object_covers oc JOIN cover_assets ca ON ca.id = oc.cover_id
            WHERE oc.object_id IN (SELECT value FROM json_each($ids))
            """;
        cmd.Parameters.AddWithValue("$ids", System.Text.Json.JsonSerializer.Serialize(ids));
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string path = Path.Combine(_coversDir, reader.GetString(1));
            if (File.Exists(path)) result[reader.GetInt64(0)] = (path, reader.GetInt64(2));
        }
        return result;
    }

    public async Task<int> CollectUnusedCoversAsync(CancellationToken cancellationToken = default)
    {
        int removed = 0;
        var orphanAssets = new List<(long Id, string RelPath)>();

        await using (var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT ca.id, ca.rel_path
                FROM cover_assets ca
                LEFT JOIN object_covers oc ON oc.cover_id = ca.id
                WHERE oc.object_id IS NULL;
                """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                orphanAssets.Add((reader.GetInt64(0), reader.GetString(1)));
            }
        }

        if (orphanAssets.Count == 0)
        {
            return 0;
        }

        await _writeQueue.EnqueueLowAsync(async (conn, tx, ct) =>
        {
            foreach ((long id, string relPath) in orphanAssets)
            {
                await using var checkCmd = conn.CreateCommand();
                checkCmd.Transaction = tx;
                checkCmd.CommandText = "SELECT COUNT(1) FROM object_covers WHERE cover_id = $id;";
                checkCmd.Parameters.AddWithValue("$id", id);
                long refs = (long)(await checkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
                if (refs > 0)
                {
                    continue;
                }

                await using var delCmd = conn.CreateCommand();
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM cover_assets WHERE id = $id;";
                delCmd.Parameters.AddWithValue("$id", id);
                await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

                string full = Path.Combine(_coversDir, relPath);
                if (File.Exists(full))
                {
                    _connectionFactory.StorageGuard?.RequireCurrent();
                    File.Delete(full);
                }
                removed++;
            }
        }, cancellationToken).ConfigureAwait(false);

        return removed;
    }
}
