using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SciFile.Core.Data;
using SciFile.Core.Domain;
using SciFile.Core.Search;

namespace SciFile.Core.Services;

/// <summary>
/// 虚拟实体与对象关系清理服务：管理样品、制备、实验、项目、仪器等非文件科研实体及其跨表全文索引与永久删除联动。
/// </summary>
public sealed class EntityService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteWriteQueue _writeQueue;

    /// <summary>新建虚拟实体成功后触发，供界面即时刷新混排列表与筛选选项。</summary>
    public event EventHandler<EntitySummaryDto>? EntityCreated;

    public EntityService(SqliteConnectionFactory connectionFactory, SqliteWriteQueue writeQueue)
    {
        _connectionFactory = connectionFactory;
        _writeQueue = writeQueue;
    }

    public async Task<EntitySummaryDto> CreateEntityAsync(
        ObjectKind kind,
        string title,
        string code = "",
        string summary = "",
        CancellationToken cancellationToken = default)
    {
        if (kind == ObjectKind.File)
        {
            throw new ArgumentException("要添加文件，请选择「文件 → 复制文件到项目」。", nameof(kind));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        string cleanTitle = title.Trim();
        string cleanCode = (code ?? string.Empty).Trim();
        string cleanSummary = summary ?? string.Empty;
        string titleKey = cleanTitle.ToLowerInvariant();
        string guid = Guid.CreateVersion7().ToString();
        long objectId = 0;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using (var objCmd = conn.CreateCommand())
            {
                objCmd.Transaction = tx;
                objCmd.CommandText = """
                    INSERT INTO objects (guid, kind, record_status, summary, created_at, updated_at)
                    VALUES ($guid, $kind, 'active', $summary, $now, $now);
                    SELECT last_insert_rowid();
                    """;
                objCmd.Parameters.AddWithValue("$guid", guid);
                objCmd.Parameters.AddWithValue("$kind", ObjectKindHelper.ToSql(kind));
                objCmd.Parameters.AddWithValue("$summary", cleanSummary);
                objCmd.Parameters.AddWithValue("$now", now);
                objectId = (long)(await objCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
            }

            await using (var entCmd = conn.CreateCommand())
            {
                entCmd.Transaction = tx;
                entCmd.CommandText = """
                    INSERT INTO entities (object_id, title, title_key, code)
                    VALUES ($id, $title, $titleKey, $code);
                    """;
                entCmd.Parameters.AddWithValue("$id", objectId);
                entCmd.Parameters.AddWithValue("$title", cleanTitle);
                entCmd.Parameters.AddWithValue("$titleKey", titleKey);
                entCmd.Parameters.AddWithValue("$code", cleanCode);
                await entCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);

        var created = new EntitySummaryDto(
            objectId,
            guid,
            kind,
            cleanTitle,
            cleanCode,
            cleanSummary,
            RecordStatus.Active,
            now,
            now);
        EntityCreated?.Invoke(this, created);
        return created;
    }

    public async Task UpdateEntityAsync(
        long objectId,
        string title,
        string code = "",
        string? summary = null,
        CancellationToken cancellationToken = default, EntitySummaryDto? expected = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        string cleanTitle = title.Trim();
        string cleanCode = (code ?? string.Empty).Trim();
        string titleKey = cleanTitle.ToLowerInvariant();

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            if (expected is not null)
            {
                await using var check = conn.CreateCommand();
                check.Transaction = tx;
                check.CommandText = "SELECT o.guid, e.title, e.code, o.summary FROM objects o JOIN entities e ON e.object_id=o.id WHERE o.id=$id AND o.record_status!='trashed'";
                check.Parameters.AddWithValue("$id", objectId);
                await using var reader = await check.ExecuteReaderAsync(ct);
                if (!await reader.ReadAsync(ct) || reader.GetString(0) != expected.Guid ||
                    reader.GetString(1) != expected.Title || reader.GetString(2) != expected.Code)
                    throw new InvalidOperationException("记录名称或编号已改变，暂未保存，请核对。");
                if (summary == expected.Summary) summary = null;
                string saved = reader.GetString(3);
                if (summary is not null && saved != summary && saved != expected.Summary)
                    throw new MetadataConflictException(new(objectId, saved, [], [], [], expected.Guid), true, []);
            }

            await using (var entCmd = conn.CreateCommand())
            {
                entCmd.Transaction = tx;
                entCmd.CommandText = """
                    UPDATE entities
                    SET title = $title,
                        title_key = $titleKey,
                        code = $code
                    WHERE object_id = $id;
                    """;
                entCmd.Parameters.AddWithValue("$title", cleanTitle);
                entCmd.Parameters.AddWithValue("$titleKey", titleKey);
                entCmd.Parameters.AddWithValue("$code", cleanCode);
                entCmd.Parameters.AddWithValue("$id", objectId);
                if (await entCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                {
                    throw new InvalidOperationException("找不到这条科研记录，请刷新后重试。");
                }
            }

            await using (var objCmd = conn.CreateCommand())
            {
                objCmd.Transaction = tx;
                objCmd.CommandText = summary is null
                    ? "UPDATE objects SET updated_at = $now WHERE id = $id;"
                    : "UPDATE objects SET summary = $summary, updated_at = $now WHERE id = $id;";
                if (summary is not null)
                {
                    objCmd.Parameters.AddWithValue("$summary", summary);
                }
                objCmd.Parameters.AddWithValue("$now", now);
                objCmd.Parameters.AddWithValue("$id", objectId);
                await objCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await SearchDocumentSync.RefreshReferrerExtraTextsAsync(conn, tx, objectId, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<EntitySummaryDto?> GetEntityByIdAsync(long objectId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT o.id, o.guid, o.kind, e.title, e.code, o.summary, o.record_status, o.created_at, o.updated_at
            FROM objects o
            INNER JOIN entities e ON e.object_id = o.id
            WHERE o.id = $id;
            """;
        cmd.Parameters.AddWithValue("$id", objectId);
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        return new EntitySummaryDto(
            r.GetInt64(0),
            r.GetString(1),
            ObjectKindHelper.Parse(r.GetString(2)),
            r.GetString(3),
            r.GetString(4),
            r.GetString(5),
            ParseRecordStatus(r.GetString(6)),
            r.GetInt64(7),
            r.GetInt64(8));
    }

    public async Task<(long ObjectId, string DisplayName)?> ResolveObjectByGuidAsync(string guid, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(guid))
        {
            return null;
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT o.id, COALESCE(f.name, e.title, '#' || CAST(o.id AS TEXT))
            FROM objects o
            LEFT JOIN files f ON f.object_id = o.id
            LEFT JOIN entities e ON e.object_id = o.id
            WHERE o.guid = $guid
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$guid", guid.Trim());
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await r.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? (r.GetInt64(0), r.GetString(1))
            : null;
    }

    public async Task<IReadOnlyList<EntitySummaryDto>> GetEntitiesAsync(
        ObjectKind? kind = null,
        RecordStatus? recordStatus = RecordStatus.Active,
        string? search = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        var sql = new StringBuilder("""
            SELECT o.id, o.guid, o.kind, e.title, e.code, o.summary, o.record_status, o.created_at, o.updated_at
            FROM objects o
            INNER JOIN entities e ON e.object_id = o.id
            WHERE o.kind != 'file'
            """);

        if (kind is ObjectKind k && k != ObjectKind.File)
        {
            sql.Append(" AND o.kind = $kind");
            cmd.Parameters.AddWithValue("$kind", ObjectKindHelper.ToSql(k));
        }

        if (recordStatus is RecordStatus rs)
        {
            sql.Append(" AND o.record_status = $status");
            cmd.Parameters.AddWithValue("$status", ToSqlRecordStatus(rs));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            string pat = $"%{FileQueryFilterBuilder.EscapeLikePattern(search.Trim())}%";
            sql.Append("""
                 AND (
                    lower(e.title) LIKE lower($pat) ESCAPE '\'
                    OR lower(e.code) LIKE lower($pat) ESCAPE '\'
                    OR lower(o.summary) LIKE lower($pat) ESCAPE '\'
                )
                """);
            cmd.Parameters.AddWithValue("$pat", pat);
        }

        sql.Append(" ORDER BY e.title_key ASC, o.id ASC;");
        cmd.CommandText = sql.ToString();

        var list = new List<EntitySummaryDto>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new EntitySummaryDto(
                r.GetInt64(0),
                r.GetString(1),
                ObjectKindHelper.Parse(r.GetString(2)),
                r.GetString(3),
                r.GetString(4),
                r.GetString(5),
                ParseRecordStatus(r.GetString(6)),
                r.GetInt64(7),
                r.GetInt64(8)));
        }
        return list;
    }

    public async Task<IReadOnlyList<ObjectRefTargetDto>> QuerySelectableObjectsAsync(
        IReadOnlyList<ObjectKind>? allowedKinds = null,
        string? search = null,
        long? excludeObjectId = null,
        int limit = 150,
        CancellationToken cancellationToken = default)
    {
        int safeLimit = Math.Clamp(limit, 1, 500);
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        var sql = new StringBuilder("""
            SELECT o.id, o.guid, o.kind,
                   COALESCE(f.name, e.title, '#' || CAST(o.id AS TEXT)) AS display_name,
                   COALESCE(f.display_path, e.code, '') AS sub_text,
                   o.record_status
            FROM objects o
            LEFT JOIN files f ON f.object_id = o.id
            LEFT JOIN entities e ON e.object_id = o.id
            WHERE o.record_status IN ('active', 'archived')
              AND (o.kind != 'file' OR (f.object_id IS NOT NULL AND f.file_status != 'detached'))
            """);

        if (excludeObjectId is long exId)
        {
            sql.Append(" AND o.id != $exId");
            cmd.Parameters.AddWithValue("$exId", exId);
        }

        if (allowedKinds is { Count: > 0 })
        {
            string[] kindSql = allowedKinds.Distinct().Select(ObjectKindHelper.ToSql).ToArray();
            sql.Append(" AND o.kind IN (SELECT value FROM json_each($kinds))");
            cmd.Parameters.AddWithValue("$kinds", JsonSerializer.Serialize(kindSql));
        }

        if (!string.IsNullOrWhiteSpace(search))
        {
            string pat = $"%{FileQueryFilterBuilder.EscapeLikePattern(search.Trim())}%";
            sql.Append("""
                 AND (
                    lower(COALESCE(f.name, e.title, '')) LIKE lower($pat) ESCAPE '\'
                    OR lower(COALESCE(f.display_path, e.code, '')) LIKE lower($pat) ESCAPE '\'
                )
                """);
            cmd.Parameters.AddWithValue("$pat", pat);
        }

        sql.Append(" ORDER BY CASE WHEN o.kind = 'file' THEN 1 ELSE 0 END ASC, lower(COALESCE(f.name, e.title, '')) ASC, o.id ASC LIMIT $limit;");
        cmd.CommandText = sql.ToString();
        cmd.Parameters.AddWithValue("$limit", safeLimit);

        var list = new List<ObjectRefTargetDto>();
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new ObjectRefTargetDto(
                r.GetInt64(0),
                r.GetString(1),
                ObjectKindHelper.Parse(r.GetString(2)),
                r.GetString(3),
                r.GetString(4),
                ParseRecordStatus(r.GetString(5))));
        }
        return list;
    }

    public async Task<AffectedRelationsPreview> PreviewPermanentDeleteRelationsAsync(
        IReadOnlyList<long> objectIds,
        CancellationToken cancellationToken = default)
    {
        long[] ids = objectIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return new AffectedRelationsPreview(0, 0, 0, 0);
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await PreviewPermanentDeleteRelationsAsync(conn, null, ids, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<AffectedRelationsPreview> PreviewPermanentDeleteRelationsAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        IReadOnlyList<long> ids,
        CancellationToken ct)
    {
        string idsJson = JsonSerializer.Serialize(ids);

        async Task<int> ScalarCountAsync(string query)
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = query;
            cmd.Parameters.AddWithValue("$ids", idsJson);
            return Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0);
        }

        int fileLinks = await ScalarCountAsync("""
            SELECT COUNT(*) FROM file_links
            WHERE object_a_id IN (SELECT value FROM json_each($ids))
               OR object_b_id IN (SELECT value FROM json_each($ids));
            """).ConfigureAwait(false);

        int reverseRefs = await ScalarCountAsync("""
            SELECT COUNT(*) FROM object_field_refs
            WHERE target_object_id IN (SELECT value FROM json_each($ids));
            """).ConfigureAwait(false);

        int derivations = await ScalarCountAsync("""
            SELECT COUNT(*) FROM object_derivations
            WHERE source_object_id IN (SELECT value FROM json_each($ids))
               OR target_object_id IN (SELECT value FROM json_each($ids));
            """).ConfigureAwait(false);

        int collections = await ScalarCountAsync("""
            SELECT COUNT(*) FROM collection_items
            WHERE object_id IN (SELECT value FROM json_each($ids));
            """).ConfigureAwait(false);

        return new AffectedRelationsPreview(fileLinks, reverseRefs, derivations, collections);
    }

    public async Task PermanentDeleteTrashedObjectsAsync(
        IReadOnlyList<long> objectIds,
        bool addExactPathIgnoreRuleForFiles,
        AffectedRelationsPreview? expectedRelations = null,
        CancellationToken cancellationToken = default)
    {
        long[] ids = objectIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return;
        }

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            if (expectedRelations is not null)
            {
                AffectedRelationsPreview actual = await PreviewPermanentDeleteRelationsAsync(conn, tx, ids, ct).ConfigureAwait(false);
                if (actual.FileLinkCount != expectedRelations.FileLinkCount
                    || actual.ReverseRefCount != expectedRelations.ReverseRefCount
                    || actual.DerivationCount != expectedRelations.DerivationCount)
                {
                    throw new InvalidOperationException("相关记录之间的关系已改变，请刷新后重新确认删除。");
                }
            }

            List<long> referrerObjectIds = await QueryReferrerObjectIdsAsync(conn, tx, ids, ct).ConfigureAwait(false);

            foreach (long id in ids)
            {
                if (addExactPathIgnoreRuleForFiles)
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
                    throw new InvalidOperationException("只能永久删除仍在回收站中的记录，请刷新后重试。");
                }
            }

            await CleanupEmptyObjectRefFieldRowsAsync(conn, tx, referrerObjectIds, ids, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<List<long>> QueryReferrerObjectIdsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<long> targetIds,
        CancellationToken ct)
    {
        var referrers = new List<long>();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT DISTINCT object_id
            FROM object_field_refs
            WHERE target_object_id IN (SELECT value FROM json_each($ids));
            """;
        cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(targetIds));
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            referrers.Add(r.GetInt64(0));
        }
        return referrers;
    }

    public static async Task CleanupEmptyObjectRefFieldRowsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<long> candidateReferrers,
        IReadOnlyList<long> deletedIds,
        CancellationToken ct)
    {
        HashSet<long> deletedSet = deletedIds.ToHashSet();
        foreach (long referrerId in candidateReferrers)
        {
            if (deletedSet.Contains(referrerId))
            {
                continue;
            }

            await using (var delEmptyFv = conn.CreateCommand())
            {
                delEmptyFv.Transaction = tx;
                delEmptyFv.CommandText = """
                    DELETE FROM field_values
                    WHERE object_id = $oid
                      AND field_id IN (SELECT id FROM field_definitions WHERE data_type = 'object_ref')
                      AND NOT EXISTS (
                          SELECT 1 FROM object_field_refs ofr
                          WHERE ofr.object_id = field_values.object_id
                            AND ofr.field_id = field_values.field_id
                      );
                    """;
                delEmptyFv.Parameters.AddWithValue("$oid", referrerId);
                await delEmptyFv.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, referrerId, ct).ConfigureAwait(false);
        }
    }

    private static RecordStatus ParseRecordStatus(string raw) => raw switch
    {
        "archived" => RecordStatus.Archived,
        "trashed" => RecordStatus.Trashed,
        _ => RecordStatus.Active
    };

    private static string ToSqlRecordStatus(RecordStatus status) => status switch
    {
        RecordStatus.Archived => "archived",
        RecordStatus.Trashed => "trashed",
        _ => "active"
    };
}
