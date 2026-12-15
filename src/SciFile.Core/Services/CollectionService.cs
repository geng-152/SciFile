using System.Text.Json;
using Microsoft.Data.Sqlite;
using SciFile.Core.Data;
using SciFile.Core.Domain;

namespace SciFile.Core.Services;

public enum CollectionKind
{
    Manual,
    Favorite,
    Workspace
}

public sealed record CollectionDto(
    long Id,
    string Guid,
    CollectionKind Kind,
    long? ParentId,
    string Name,
    string Description,
    int SortOrder,
    int MemberCount,
    string HierarchyPath);

/// <summary>
/// 手动嵌套集合、单一扁平收藏夹与多命名临时工作区管理服务（仅保存引用，不修改原文件）。
/// </summary>
public sealed class CollectionService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteWriteQueue _writeQueue;

    public CollectionService(SqliteConnectionFactory connectionFactory, SqliteWriteQueue writeQueue)
    {
        _connectionFactory = connectionFactory;
        _writeQueue = writeQueue;
    }

    public async Task<long> EnsureFavoriteCollectionAsync(CancellationToken cancellationToken = default)
    {
        long favId = 0;
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            favId = await EnsureFavoriteInTxAsync(conn, tx, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return favId;
    }

    public async Task<IReadOnlyList<CollectionDto>> GetCollectionsAsync(
        CollectionKind? filterKind = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var raw = new List<(long Id, string Guid, CollectionKind Kind, long? ParentId, string Name, string Desc, int Sort, int Count)>();

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.id, c.guid, c.kind, c.parent_id, c.name, c.description, c.sort_order,
                   (
                       SELECT COUNT(1)
                       FROM collection_items ci
                       INNER JOIN objects o ON o.id = ci.object_id
                       LEFT JOIN files f ON f.object_id = o.id
                       WHERE ci.collection_id = c.id
                         AND o.record_status != 'trashed'
                         AND (o.kind != 'file' OR (f.object_id IS NOT NULL AND f.file_status != 'detached'))
                   ) AS member_count
            FROM collections c
            ORDER BY CASE c.kind WHEN 'favorite' THEN 0 WHEN 'workspace' THEN 1 ELSE 2 END ASC,
                     c.sort_order ASC, c.name ASC, c.id ASC;
            """;

        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            raw.Add((
                r.GetInt64(0),
                r.GetString(1),
                ParseKind(r.GetString(2)),
                r.IsDBNull(3) ? null : r.GetInt64(3),
                r.GetString(4),
                r.GetString(5),
                r.GetInt32(6),
                r.GetInt32(7)));
        }

        Dictionary<long, string> paths = BuildHierarchyPaths(raw.Select(x => (x.Id, x.ParentId, x.Name)));
        IEnumerable<CollectionDto> dtos = raw.Select(x => new CollectionDto(
            x.Id,
            x.Guid,
            x.Kind,
            x.ParentId,
            x.Name,
            x.Desc,
            x.Sort,
            x.Count,
            x.Kind == CollectionKind.Manual ? paths.GetValueOrDefault(x.Id, x.Name) : x.Name));

        if (filterKind is CollectionKind targetKind)
        {
            dtos = dtos.Where(c => c.Kind == targetKind);
        }

        return dtos.ToList();
    }

    /// <summary>批量查询这些记录里哪些已在收藏夹（只读），供列表星标一次回填，避免逐条查询。</summary>
    public async Task<IReadOnlySet<long>> GetFavoriteObjectIdsAsync(
        IReadOnlyList<long> objectIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(objectIds);
        var favorites = new HashSet<long>();
        if (objectIds.Count == 0)
        {
            return favorites;
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        string[] placeholders = new string[objectIds.Count];
        for (int i = 0; i < objectIds.Count; i++)
        {
            placeholders[i] = "$fav" + i;
            cmd.Parameters.AddWithValue(placeholders[i], objectIds[i]);
        }

        cmd.CommandText =
            "SELECT ci.object_id FROM collection_items ci " +
            "INNER JOIN collections c ON c.id = ci.collection_id " +
            "WHERE c.kind = 'favorite' AND ci.object_id IN (" +
            string.Join(", ", placeholders) + ");";
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            favorites.Add(reader.GetInt64(0));
        }

        return favorites;
    }

    public async Task<long> CreateCollectionAsync(
        CollectionKind kind,
        string name,
        long? parentId = null,
        string description = "",
        CancellationToken cancellationToken = default)
    {
        if (kind == CollectionKind.Favorite)
        {
            return await EnsureFavoriteCollectionAsync(cancellationToken).ConfigureAwait(false);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (kind == CollectionKind.Workspace && parentId is not null)
        {
            throw new InvalidOperationException("临时工作区为扁平列表，不支持嵌套父级。");
        }

        long createdId = 0;
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            if (parentId is long pid)
            {
                await using var pCmd = conn.CreateCommand();
                pCmd.Transaction = tx;
                pCmd.CommandText = "SELECT kind FROM collections WHERE id = $pid;";
                pCmd.Parameters.AddWithValue("$pid", pid);
                string? pKind = await pCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
                if (pKind != "manual")
                {
                    throw new InvalidOperationException("仅手动集合支持嵌套到另一手动集合下。");
                }
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO collections (guid, kind, parent_id, name, description, sort_order, created_at, updated_at)
                VALUES ($guid, $kind, $parentId, $name, $desc, 0, $now, $now);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
            cmd.Parameters.AddWithValue("$kind", ToSqlKind(kind));
            cmd.Parameters.AddWithValue("$parentId", (object?)parentId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$name", name.Trim());
            cmd.Parameters.AddWithValue("$desc", description?.Trim() ?? string.Empty);
            cmd.Parameters.AddWithValue("$now", now);
            createdId = (long)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
        }, cancellationToken).ConfigureAwait(false);

        return createdId;
    }

    public async Task RenameCollectionAsync(long collectionId, string newName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE collections SET name = $name, updated_at = $now WHERE id = $id AND kind != 'favorite';";
            cmd.Parameters.AddWithValue("$name", newName.Trim());
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$id", collectionId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetManualCollectionParentAsync(long collectionId, long? parentId, CancellationToken cancellationToken = default)
    {
        if (collectionId == parentId)
        {
            throw new InvalidOperationException("集合不能移动到自身下。");
        }

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            if (parentId is long pid)
            {
                long? cursor = pid;
                var visited = new HashSet<long>();
                while (cursor is long cid && visited.Add(cid))
                {
                    if (cid == collectionId)
                    {
                        throw new InvalidOperationException("不能将集合移动到其自身子集合下，避免形成环路。");
                    }
                    await using var pCmd = conn.CreateCommand();
                    pCmd.Transaction = tx;
                    pCmd.CommandText = "SELECT parent_id FROM collections WHERE id = $cid;";
                    pCmd.Parameters.AddWithValue("$cid", cid);
                    object? next = await pCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                    cursor = next is long np ? np : null;
                }
            }

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE collections
                SET parent_id = $pid, updated_at = $now
                WHERE id = $id AND kind = 'manual';
                """;
            cmd.Parameters.AddWithValue("$pid", (object?)parentId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$id", collectionId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task ClearCollectionMembersAsync(long collectionId, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM collection_items WHERE collection_id = $cid;";
            cmd.Parameters.AddWithValue("$cid", collectionId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteCollectionAsync(long collectionId, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var checkCmd = conn.CreateCommand();
            checkCmd.Transaction = tx;
            checkCmd.CommandText = "SELECT kind FROM collections WHERE id = $cid;";
            checkCmd.Parameters.AddWithValue("$cid", collectionId);
            string? kind = await checkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            if (kind == "favorite")
            {
                throw new InvalidOperationException("内置收藏夹不能删除，可通过移除成员或清空来管理。");
            }

            await using var delCmd = conn.CreateCommand();
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM collections WHERE id = $cid;";
            delCmd.Parameters.AddWithValue("$cid", collectionId);
            await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task AddObjectsToCollectionAsync(
        long collectionId,
        IReadOnlyList<long> objectIds,
        CancellationToken cancellationToken = default,
        Action<IReadOnlyList<long>>? onChanged = null)
    {
        long[] ids = objectIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        List<long> changed = [];
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (long oid in ids)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT OR IGNORE INTO collection_items (collection_id, object_id, sort_order, added_at)
                    VALUES ($cid, $oid, 0, $now);
                    """;
                cmd.Parameters.AddWithValue("$cid", collectionId);
                cmd.Parameters.AddWithValue("$oid", oid);
                cmd.Parameters.AddWithValue("$now", now);
                if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1) changed.Add(oid);
            }
        }, cancellationToken).ConfigureAwait(false);
        onChanged?.Invoke(changed);
    }

    public async Task<(long CollectionId, IReadOnlyList<long> Added)> AddFavoritesAsync(
        IReadOnlyList<long> objectIds, CancellationToken cancellationToken = default)
    {
        long collectionId = 0;
        var added = new List<long>();
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            collectionId = await EnsureFavoriteInTxAsync(conn, tx, ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR IGNORE INTO collection_items (collection_id, object_id, sort_order, added_at)
                SELECT $collection, id, 0, $now FROM objects
                WHERE record_status != 'trashed' AND id IN (SELECT value FROM json_each($ids))
                RETURNING object_id;
                """;
            cmd.Parameters.AddWithValue("$collection", collectionId);
            cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(objectIds));
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await using var rows = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await rows.ReadAsync(ct).ConfigureAwait(false)) added.Add(rows.GetInt64(0));
        }, cancellationToken).ConfigureAwait(false);
        return (collectionId, added);
    }

    public async Task RemoveObjectsFromCollectionAsync(
        long collectionId,
        IReadOnlyList<long> objectIds,
        CancellationToken cancellationToken = default,
        Action<IReadOnlyList<long>>? onChanged = null)
    {
        long[] ids = objectIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        List<long> changed = [];
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM collection_items
                WHERE collection_id = $cid
                  AND object_id IN (SELECT value FROM json_each($ids)) RETURNING object_id;
                """;
            cmd.Parameters.AddWithValue("$cid", collectionId);
            cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
            await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) changed.Add(reader.GetInt64(0));
        }, cancellationToken).ConfigureAwait(false);
        onChanged?.Invoke(changed);
    }

    /// <summary>
    /// 一键切换收藏：若所选对象均已收藏则全部移出收藏，否则全部加入收藏，返回最终是否为已收藏。
    /// </summary>
    public async Task<bool> ToggleFavoriteAsync(IReadOnlyList<long> objectIds, CancellationToken cancellationToken = default,
        Action<IReadOnlyList<long>>? onChanged = null)
    {
        long[] ids = objectIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return false;
        }

        bool added = false;
        List<long> changed = [];
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            long favId = await EnsureFavoriteInTxAsync(conn, tx, ct).ConfigureAwait(false);

            await using var cntCmd = conn.CreateCommand();
            cntCmd.Transaction = tx;
            cntCmd.CommandText = """
                SELECT COUNT(1) FROM collection_items
                WHERE collection_id = $favId
                  AND object_id IN (SELECT value FROM json_each($ids));
                """;
            cntCmd.Parameters.AddWithValue("$favId", favId);
            cntCmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
            long existingCount = Convert.ToInt64(await cntCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);

            if (existingCount == ids.Length)
            {
                await using var delCmd = conn.CreateCommand();
                delCmd.Transaction = tx;
                delCmd.CommandText = """
                    DELETE FROM collection_items
                    WHERE collection_id = $favId AND object_id IN (SELECT value FROM json_each($ids));
                    """;
                delCmd.Parameters.AddWithValue("$favId", favId);
                delCmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
                await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                changed.AddRange(ids);
                added = false;
            }
            else
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                foreach (long oid in ids)
                {
                    await using var insCmd = conn.CreateCommand();
                    insCmd.Transaction = tx;
                    insCmd.CommandText = """
                        INSERT OR IGNORE INTO collection_items (collection_id, object_id, sort_order, added_at)
                        VALUES ($favId, $oid, 0, $now);
                        """;
                    insCmd.Parameters.AddWithValue("$favId", favId);
                    insCmd.Parameters.AddWithValue("$oid", oid);
                    insCmd.Parameters.AddWithValue("$now", now);
                    if (await insCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1) changed.Add(oid);
                }
                added = true;
            }
        }, cancellationToken).ConfigureAwait(false);
        onChanged?.Invoke(changed);

        return added;
    }

    public async Task<IReadOnlyList<CollectionDto>> GetCollectionsForObjectAsync(
        long objectId,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<CollectionDto> all = await GetCollectionsAsync(null, cancellationToken).ConfigureAwait(false);
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var memberIds = new HashSet<long>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT collection_id FROM collection_items WHERE object_id = $oid;";
        cmd.Parameters.AddWithValue("$oid", objectId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            memberIds.Add(r.GetInt64(0));
        }
        return all.Where(c => memberIds.Contains(c.Id)).ToList();
    }

    private static async Task<long> EnsureFavoriteInTxAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        await using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT id FROM collections WHERE kind = 'favorite' LIMIT 1;";
            object? existing = await q.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (existing is long id)
            {
                return id;
            }
        }

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO collections (guid, kind, parent_id, name, description, sort_order, created_at, updated_at)
            VALUES ($guid, 'favorite', NULL, '收藏夹', '个人收藏快捷清单', 0, $now, $now);
            SELECT last_insert_rowid();
            """;
        ins.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
        ins.Parameters.AddWithValue("$now", now);
        return (long)(await ins.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
    }

    private static Dictionary<long, string> BuildHierarchyPaths(IEnumerable<(long Id, long? ParentId, string Name)> nodes)
    {
        var map = nodes.ToDictionary(n => n.Id, n => (n.ParentId, n.Name));
        var result = new Dictionary<long, string>(map.Count);
        foreach (long id in map.Keys)
        {
            var stack = new Stack<string>();
            var visited = new HashSet<long>();
            long? cur = id;
            while (cur is long cid && map.TryGetValue(cid, out var info) && visited.Add(cid))
            {
                stack.Push(info.Name);
                cur = info.ParentId;
            }
            result[id] = string.Join(" / ", stack);
        }
        return result;
    }

    private static CollectionKind ParseKind(string raw) => raw switch
    {
        "favorite" => CollectionKind.Favorite,
        "workspace" => CollectionKind.Workspace,
        _ => CollectionKind.Manual
    };

    private static string ToSqlKind(CollectionKind kind) => kind switch
    {
        CollectionKind.Favorite => "favorite",
        CollectionKind.Workspace => "workspace",
        _ => "manual"
    };
}
