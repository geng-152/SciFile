using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SciFile.Core.Data;
using SciFile.Core.Domain;
using SciFile.Core.Search;

namespace SciFile.Core.Services;

/// <summary>
/// 元数据服务：自定义字段定义、科学计数法数值保留、标签、批注、模板，并同事务刷新全文索引。
/// </summary>
public sealed partial class MetadataService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteWriteQueue _writeQueue;

    public MetadataService(SqliteConnectionFactory connectionFactory, SqliteWriteQueue writeQueue)
    {
        _connectionFactory = connectionFactory;
        _writeQueue = writeQueue;
    }

    public async Task<IReadOnlyList<FieldDefinitionDto>> GetFieldDefinitionsAsync(
        bool includeDisabled = false,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var choicesByField = new Dictionary<long, List<FieldChoiceDto>>();
        await using (var choiceCmd = conn.CreateCommand())
        {
            choiceCmd.CommandText = includeDisabled
                ? """
                  SELECT id, guid, field_id, label, sort_order, is_disabled
                  FROM field_choices
                  ORDER BY sort_order ASC, id ASC;
                  """
                : """
                  SELECT id, guid, field_id, label, sort_order, is_disabled
                  FROM field_choices
                  WHERE is_disabled = 0
                  ORDER BY sort_order ASC, id ASC;
                  """;
            await using var reader = await choiceCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long fieldId = reader.GetInt64(2);
                if (!choicesByField.TryGetValue(fieldId, out var list))
                {
                    list = new List<FieldChoiceDto>();
                    choicesByField[fieldId] = list;
                }

                list.Add(new FieldChoiceDto(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    fieldId,
                    reader.GetString(3),
                    reader.GetInt32(4),
                    reader.GetInt64(5) == 1));
            }
        }

        var defs = new List<FieldDefinitionDto>();
        await using (var defCmd = conn.CreateCommand())
        {
            defCmd.CommandText = includeDisabled
                ? """
                  SELECT id, guid, name, data_type, format_config_json
                  FROM field_definitions
                  ORDER BY sort_order ASC, id ASC;
                  """
                : """
                  SELECT id, guid, name, data_type, format_config_json
                  FROM field_definitions
                  WHERE is_disabled = 0
                  ORDER BY sort_order ASC, id ASC;
                  """;
            await using var reader = await defCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long id = reader.GetInt64(0);
                defs.Add(new FieldDefinitionDto(
                    id,
                    reader.GetString(1),
                    reader.GetString(2),
                    ParseDataType(reader.GetString(3)),
                    choicesByField.TryGetValue(id, out var choices) ? choices : Array.Empty<FieldChoiceDto>(),
                    reader.IsDBNull(4) ? null : reader.GetString(4)));
            }
        }

        return defs;
    }

    public Task<IReadOnlyList<FieldDefinitionDto>> GetFieldDefinitionsAsync(CancellationToken cancellationToken)
        => GetFieldDefinitionsAsync(includeDisabled: false, cancellationToken);

    public async Task<IReadOnlyList<FieldUsageStats>> GetAllFieldsWithUsageAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<FieldDefinitionDto> defs = await GetFieldDefinitionsAsync(includeDisabled: true, cancellationToken).ConfigureAwait(false);

        var disabledMap = new Dictionary<long, bool>();
        var objCounts = new Dictionary<long, int>();
        var tplCounts = new Dictionary<long, int>();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT fd.id, fd.is_disabled,
                       (SELECT COUNT(1) FROM field_values fv WHERE fv.field_id = fd.id),
                       (SELECT COUNT(1) FROM template_fields tf WHERE tf.field_id = fd.id)
                FROM field_definitions fd;
                """;
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long fid = r.GetInt64(0);
                disabledMap[fid] = r.GetInt64(1) == 1;
                objCounts[fid] = r.GetInt32(2);
                tplCounts[fid] = r.GetInt32(3);
            }
        }

        return defs.Select(d => new FieldUsageStats(
            d.Id,
            d.Guid,
            d.Name,
            d.DataType,
            disabledMap.TryGetValue(d.Id, out bool dis) && dis,
            objCounts.TryGetValue(d.Id, out int oc) ? oc : 0,
            tplCounts.TryGetValue(d.Id, out int tc) ? tc : 0,
            d.Choices,
            d.FormatConfigJson)).ToList();
    }

    public async Task RenameFieldDefinitionAsync(long fieldId, string newName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE field_definitions SET name = $name, updated_at = $now WHERE id = $id;";
            cmd.Parameters.AddWithValue("$name", newName.Trim());
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$id", fieldId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateFieldDefinitionAsync(
        long fieldId,
        string newName,
        FieldDataType newDataType,
        string? formatConfigJson,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            string? oldTypeSql;
            await using (var curCmd = conn.CreateCommand())
            {
                curCmd.Transaction = tx;
                curCmd.CommandText = "SELECT data_type FROM field_definitions WHERE id = $id;";
                curCmd.Parameters.AddWithValue("$id", fieldId);
                oldTypeSql = await curCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            }

            if (oldTypeSql is null)
            {
                throw new InvalidOperationException("找不到这个属性，请刷新后重试。");
            }

            string targetTypeSql = ToSqlDataType(newDataType);
            if (!string.Equals(oldTypeSql, targetTypeSql, StringComparison.Ordinal))
            {
                await using var cntCmd = conn.CreateCommand();
                cntCmd.Transaction = tx;
                cntCmd.CommandText = "SELECT COUNT(1) FROM field_values WHERE field_id = $id;";
                cntCmd.Parameters.AddWithValue("$id", fieldId);
                long usedCount = (long)(await cntCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
                if (usedCount > 0)
                {
                    throw new InvalidOperationException("已有记录添加了这个属性，即使还没填写也不能更改类型。可以修改名称和默认单位。");
                }
            }

            await using var updCmd = conn.CreateCommand();
            updCmd.Transaction = tx;
            updCmd.CommandText = """
                UPDATE field_definitions
                SET name = $name,
                    data_type = $type,
                    format_config_json = $cfg,
                    updated_at = $now
                WHERE id = $id;
                """;
            updCmd.Parameters.AddWithValue("$name", newName.Trim());
            updCmd.Parameters.AddWithValue("$type", targetTypeSql);
            updCmd.Parameters.AddWithValue("$cfg", (object?)formatConfigJson ?? DBNull.Value);
            updCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            updCmd.Parameters.AddWithValue("$id", fieldId);
            await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TryDeleteUnusedFieldAsync(long fieldId, CancellationToken cancellationToken = default)
    {
        bool deleted = false;
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var chkCmd = conn.CreateCommand();
            chkCmd.Transaction = tx;
            chkCmd.CommandText = """
                SELECT (SELECT COUNT(1) FROM field_values WHERE field_id = $id) +
                       (SELECT COUNT(1) FROM template_fields WHERE field_id = $id);
                """;
            chkCmd.Parameters.AddWithValue("$id", fieldId);
            long refs = (long)(await chkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
            if (refs > 0)
            {
                return;
            }

            foreach (string sql in new[]
            {
                "DELETE FROM field_choices WHERE field_id = $id;",
                "DELETE FROM field_definitions WHERE id = $id;"
            })
            {
                await using var delCmd = conn.CreateCommand();
                delCmd.Transaction = tx;
                delCmd.CommandText = sql;
                delCmd.Parameters.AddWithValue("$id", fieldId);
                await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            deleted = true;
        }, cancellationToken).ConfigureAwait(false);
        return deleted;
    }

    public async Task SetFieldDisabledAsync(long fieldId, bool disabled, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE field_definitions SET is_disabled = $dis, updated_at = $now WHERE id = $id;";
            cmd.Parameters.AddWithValue("$dis", disabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$id", fieldId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteFieldDefinitionAsync(long fieldId, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            var affectedObjIds = await QueryAffectedObjectIdsAsync(
                conn, tx, "SELECT DISTINCT object_id FROM field_values WHERE field_id = $id;", fieldId, ct).ConfigureAwait(false);

            foreach (string sql in new[]
            {
                "DELETE FROM object_field_refs WHERE field_id = $id;",
                "DELETE FROM field_value_choices WHERE field_id = $id;",
                "DELETE FROM field_values WHERE field_id = $id;",
                "DELETE FROM template_fields WHERE field_id = $id;",
                "DELETE FROM field_definitions WHERE id = $id;"
            })
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$id", fieldId);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (long oid in affectedObjIds)
            {
                await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, oid, ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task DetachFieldFromObjectAsync(long objectId, long fieldId, CancellationToken cancellationToken = default, Action<MetadataChange>? onCommitted = null)
        => DetachFieldFromObjectAsync(objectId, fieldId, removeUnusedDefinition: false, cancellationToken, onCommitted);

    public Task CancelCreatedFieldAsync(long objectId, long fieldId, CancellationToken cancellationToken = default)
        => DetachFieldFromObjectAsync(objectId, fieldId, removeUnusedDefinition: true, cancellationToken);

    private async Task DetachFieldFromObjectAsync(long objectId, long fieldId, bool removeUnusedDefinition, CancellationToken cancellationToken, Action<MetadataChange>? onCommitted = null)
    {
        await ChangeObjectAsync(objectId, onCommitted, async (conn, tx, ct) =>
        {
            await using (var delRef = conn.CreateCommand())
            {
                delRef.Transaction = tx;
                delRef.CommandText = "DELETE FROM object_field_refs WHERE object_id = $oid AND field_id = $fid;";
                delRef.Parameters.AddWithValue("$oid", objectId);
                delRef.Parameters.AddWithValue("$fid", fieldId);
                await delRef.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var delMc = conn.CreateCommand())
            {
                delMc.Transaction = tx;
                delMc.CommandText = "DELETE FROM field_value_choices WHERE object_id = $oid AND field_id = $fid;";
                delMc.Parameters.AddWithValue("$oid", objectId);
                delMc.Parameters.AddWithValue("$fid", fieldId);
                await delMc.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var delFv = conn.CreateCommand())
            {
                delFv.Transaction = tx;
                delFv.CommandText = "DELETE FROM field_values WHERE object_id = $oid AND field_id = $fid;";
                delFv.Parameters.AddWithValue("$oid", objectId);
                delFv.Parameters.AddWithValue("$fid", fieldId);
                await delFv.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (removeUnusedDefinition)
            {
                await using var delete = conn.CreateCommand();
                delete.Transaction = tx;
                delete.CommandText = """
                    DELETE FROM field_definitions WHERE id = $fid
                    AND NOT EXISTS (SELECT 1 FROM field_values WHERE field_id = $fid)
                    AND NOT EXISTS (SELECT 1 FROM template_fields WHERE field_id = $fid);
                    """;
                delete.Parameters.AddWithValue("$fid", fieldId);
                await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, objectId, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task RenameFieldChoiceAsync(long choiceId, string newLabel, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newLabel);
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            var affected = await QueryAffectedObjectIdsAsync(conn, tx, """
                SELECT object_id FROM field_values WHERE choice_id = $id
                UNION
                SELECT object_id FROM field_value_choices WHERE choice_id = $id;
                """, choiceId, ct).ConfigureAwait(false);

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE field_choices SET label = $label WHERE id = $id;";
                cmd.Parameters.AddWithValue("$label", newLabel.Trim());
                cmd.Parameters.AddWithValue("$id", choiceId);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (long oid in affected)
            {
                await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, oid, ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetFieldChoiceDisabledAsync(long choiceId, bool disabled, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE field_choices SET is_disabled = $dis WHERE id = $id;";
            cmd.Parameters.AddWithValue("$dis", disabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$id", choiceId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteFieldChoiceAsync(long choiceId, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            var affected = await QueryAffectedObjectIdsAsync(conn, tx, """
                SELECT object_id FROM field_values WHERE choice_id = $id
                UNION
                SELECT object_id FROM field_value_choices WHERE choice_id = $id;
                """, choiceId, ct).ConfigureAwait(false);

            await using (var clearSingle = conn.CreateCommand())
            {
                clearSingle.Transaction = tx;
                clearSingle.CommandText = "UPDATE field_values SET choice_id = NULL WHERE choice_id = $id;";
                clearSingle.Parameters.AddWithValue("$id", choiceId);
                await clearSingle.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var clearMulti = conn.CreateCommand())
            {
                clearMulti.Transaction = tx;
                clearMulti.CommandText = "DELETE FROM field_value_choices WHERE choice_id = $id;";
                clearMulti.Parameters.AddWithValue("$id", choiceId);
                await clearMulti.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var delChoice = conn.CreateCommand())
            {
                delChoice.Transaction = tx;
                delChoice.CommandText = "DELETE FROM field_choices WHERE id = $id;";
                delChoice.Parameters.AddWithValue("$id", choiceId);
                await delChoice.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (long oid in affected)
            {
                await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, oid, ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TagUsageStats>> GetAllTagsWithUsageAsync(CancellationToken cancellationToken = default)
    {
        var raw = new List<(long Id, string Guid, long? ParentId, string Name, string ColorHex, int ObjectCount)>();
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT t.id, t.guid, t.parent_id, t.name, t.color_hex, COUNT(ot.object_id) AS use_count
            FROM tags t
            LEFT JOIN object_tags ot ON ot.tag_id = t.id
            GROUP BY t.id
            ORDER BY t.name ASC, t.id ASC;
            """;
        await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            raw.Add((
                r.GetInt64(0),
                r.GetString(1),
                r.IsDBNull(2) ? null : r.GetInt64(2),
                r.GetString(3),
                r.GetString(4),
                r.GetInt32(5)));
        }

        Dictionary<long, string> paths = BuildTagHierarchyPaths(raw.Select(x => (x.Id, x.ParentId, x.Name)));
        return raw
            .Select(x => new TagUsageStats(x.Id, x.Guid, x.Name, x.ColorHex, x.ObjectCount, x.ParentId, paths.GetValueOrDefault(x.Id, x.Name)))
            .OrderBy(x => x.HierarchyPath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.TagId)
            .ToList();
    }

    public async Task RenameTagAsync(long tagId, string newName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        string trimmed = newName.Trim();
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using (var dupCmd = conn.CreateCommand())
            {
                dupCmd.Transaction = tx;
                dupCmd.CommandText = """
                    SELECT COUNT(1)
                    FROM tags t1
                    INNER JOIN tags t2 ON t2.id = $id
                    WHERE t1.parent_id IS t2.parent_id
                      AND t1.name = $name
                      AND t1.id != $id;
                    """;
                dupCmd.Parameters.AddWithValue("$name", trimmed);
                dupCmd.Parameters.AddWithValue("$id", tagId);
                long dupCount = (long)(await dupCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
                if (dupCount > 0)
                {
                    throw new InvalidOperationException($"这里已有同名标签“{trimmed}”");
                }
            }

            var affected = await QueryAffectedObjectIdsAsync(
                conn, tx, "SELECT object_id FROM object_tags WHERE tag_id = $id;", tagId, ct).ConfigureAwait(false);

            await using (var updCmd = conn.CreateCommand())
            {
                updCmd.Transaction = tx;
                updCmd.CommandText = "UPDATE tags SET name = $name WHERE id = $id;";
                updCmd.Parameters.AddWithValue("$name", trimmed);
                updCmd.Parameters.AddWithValue("$id", tagId);
                await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (long oid in affected)
            {
                await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, oid, ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateTagColorAsync(long tagId, string colorHex, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(colorHex);
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE tags SET color_hex = $color WHERE id = $id;";
            cmd.Parameters.AddWithValue("$color", colorHex.Trim());
            cmd.Parameters.AddWithValue("$id", tagId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteTagAsync(long tagId, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            var affected = await QueryAffectedObjectIdsAsync(
                conn, tx, "SELECT object_id FROM object_tags WHERE tag_id = $id;", tagId, ct).ConfigureAwait(false);

            await using (var delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM tags WHERE id = $id;";
                delCmd.Parameters.AddWithValue("$id", tagId);
                await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (long oid in affected)
            {
                await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, oid, ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> TryDeleteUnusedTagAsync(long tagId, CancellationToken cancellationToken = default)
    {
        bool deleted = false;
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var chkCmd = conn.CreateCommand();
            chkCmd.Transaction = tx;
            chkCmd.CommandText = """
                SELECT (SELECT COUNT(1) FROM object_tags WHERE tag_id = $id) +
                       (SELECT COUNT(1) FROM tags WHERE parent_id = $id);
                """;
                chkCmd.Parameters.AddWithValue("$id", tagId);
            long refs = (long)(await chkCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
            if (refs > 0)
            {
                return;
            }

            await using var delCmd = conn.CreateCommand();
            delCmd.Transaction = tx;
            delCmd.CommandText = "DELETE FROM tags WHERE id = $id;";
            delCmd.Parameters.AddWithValue("$id", tagId);
            await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            deleted = true;
        }, cancellationToken).ConfigureAwait(false);
        return deleted;
    }

    public async Task RenameTemplateAsync(long templateId, string newName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newName);
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE templates SET name = $name, updated_at = $now WHERE id = $id;";
            cmd.Parameters.AddWithValue("$name", newName.Trim());
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$id", templateId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateTemplateAsync(
        long templateId,
        string name,
        string description,
        IReadOnlyList<long> fieldIds,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            var existingMeta = new Dictionary<long, (string? DefaultJson, string? HintText)>();
            await using (var readCmd = conn.CreateCommand())
            {
                readCmd.Transaction = tx;
                readCmd.CommandText = "SELECT field_id, default_value_json, hint_text FROM template_fields WHERE template_id = $id;";
                readCmd.Parameters.AddWithValue("$id", templateId);
                await using var r = await readCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                {
                    existingMeta[r.GetInt64(0)] = (
                        r.IsDBNull(1) ? null : r.GetString(1),
                        r.IsDBNull(2) ? null : r.GetString(2));
                }
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await using (var updCmd = conn.CreateCommand())
            {
                updCmd.Transaction = tx;
                updCmd.CommandText = "UPDATE templates SET name = $name, description = $desc, updated_at = $now WHERE id = $id;";
                updCmd.Parameters.AddWithValue("$name", name.Trim());
                updCmd.Parameters.AddWithValue("$desc", description ?? string.Empty);
                updCmd.Parameters.AddWithValue("$now", now);
                updCmd.Parameters.AddWithValue("$id", templateId);
                await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var delCmd = conn.CreateCommand())
            {
                delCmd.Transaction = tx;
                delCmd.CommandText = "DELETE FROM template_fields WHERE template_id = $id;";
                delCmd.Parameters.AddWithValue("$id", templateId);
                await delCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            int order = 0;
            foreach (long fid in fieldIds.Distinct())
            {
                existingMeta.TryGetValue(fid, out var prev);
                await using var insCmd = conn.CreateCommand();
                insCmd.Transaction = tx;
                insCmd.CommandText = """
                    INSERT INTO template_fields (template_id, field_id, sort_order, default_value_json, hint_text)
                    VALUES ($tid, $fid, $order, $defJson, $hint);
                    """;
                insCmd.Parameters.AddWithValue("$tid", templateId);
                insCmd.Parameters.AddWithValue("$fid", fid);
                insCmd.Parameters.AddWithValue("$order", order++);
                insCmd.Parameters.AddWithValue("$defJson", (object?)prev.DefaultJson ?? DBNull.Value);
                insCmd.Parameters.AddWithValue("$hint", (object?)prev.HintText ?? DBNull.Value);
                await insCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task UpdateTemplateFieldDefaultAsync(
        long templateId,
        long fieldId,
        TemplateFieldDefaultDto? defaultValue,
        string? hintText = null,
        CancellationToken cancellationToken = default)
    {
        string? json = defaultValue is null ? null : SerializeTemplateFieldDefault(defaultValue);
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE template_fields
                    SET default_value_json = $defJson,
                        hint_text = COALESCE($hint, hint_text)
                    WHERE template_id = $tid AND field_id = $fid;
                    """;
                cmd.Parameters.AddWithValue("$defJson", (object?)json ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$hint", (object?)hintText ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$tid", templateId);
                cmd.Parameters.AddWithValue("$fid", fieldId);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using var touchCmd = conn.CreateCommand();
            touchCmd.Transaction = tx;
            touchCmd.CommandText = "UPDATE templates SET updated_at = $now WHERE id = $tid;";
            touchCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            touchCmd.Parameters.AddWithValue("$tid", templateId);
            await touchCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteTemplateAsync(long templateId, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM templates WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", templateId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<long>> QueryAffectedObjectIdsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string sql,
        long entityId,
        CancellationToken ct)
    {
        var ids = new List<long>();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$id", entityId);
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            ids.Add(r.GetInt64(0));
        }
        return ids;
    }

    public Task<long> CreateFieldDefinitionAsync(
        string name,
        FieldDataType dataType,
        CancellationToken cancellationToken = default)
        => CreateFieldDefinitionAsync(name, dataType, formatConfigJson: null, cancellationToken);

    public Task<long> CreateFieldDefinitionAsync(
        string name,
        FieldDataType dataType,
        string? formatConfigJson,
        CancellationToken cancellationToken = default)
        => CreateFieldDefinitionAsync(name, dataType, formatConfigJson, objectId: null, cancellationToken);

    public Task<long> CreateAndAttachFieldDefinitionAsync(
        long objectId,
        string name,
        FieldDataType dataType,
        CancellationToken cancellationToken = default)
        => CreateFieldDefinitionAsync(name, dataType, formatConfigJson: null, objectId, cancellationToken);

    public Task<long> CreateFieldDefinitionWithChoicesAsync(
        string name, FieldDataType dataType, IReadOnlyList<string> initialChoices,
        CancellationToken cancellationToken = default)
        => CreateFieldDefinitionAsync(name, dataType, null, null, cancellationToken, initialChoices);

    public Task<long> CreateAndAttachFieldDefinitionAsync(
        long objectId, string name, FieldDataType dataType, IReadOnlyList<string> initialChoices,
        CancellationToken cancellationToken = default)
        => CreateFieldDefinitionAsync(name, dataType, null, objectId, cancellationToken, initialChoices);

    private async Task<long> CreateFieldDefinitionAsync(
        string name,
        FieldDataType dataType,
        string? formatConfigJson,
        long? objectId,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? initialChoices = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        string[] labels = (initialChoices ?? []).Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (labels.Length > 0 && dataType is not (FieldDataType.SingleSelect or FieldDataType.MultiSelect))
            throw new ArgumentException("只有单选或多选属性可以设置选项。", nameof(initialChoices));
        long createdId = 0;

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO field_definitions (guid, name, data_type, format_config_json, sort_order, created_at, updated_at)
                VALUES ($guid, $name, $type, $cfg, 0, $now, $now);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
            cmd.Parameters.AddWithValue("$name", name.Trim());
            cmd.Parameters.AddWithValue("$type", ToSqlDataType(dataType));
            cmd.Parameters.AddWithValue("$cfg", (object?)formatConfigJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", now);
            createdId = (long)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
            for (int i = 0; i < labels.Length; i++)
            {
                await using var choice = conn.CreateCommand();
                choice.Transaction = tx;
                choice.CommandText = "INSERT INTO field_choices (guid, field_id, label, sort_order) VALUES ($guid, $fieldId, $label, $order);";
                choice.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
                choice.Parameters.AddWithValue("$fieldId", createdId);
                choice.Parameters.AddWithValue("$label", labels[i]);
                choice.Parameters.AddWithValue("$order", i);
                await choice.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            if (objectId is long targetId)
            {
                await AttachFieldToObjectAsync(conn, tx, targetId, createdId, ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);

        return createdId;
    }

    public async Task UpdateFieldFormatConfigAsync(
        long fieldId,
        string? formatConfigJson,
        CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE field_definitions SET format_config_json = $cfg, updated_at = $now WHERE id = $id;";
            cmd.Parameters.AddWithValue("$cfg", (object?)formatConfigJson ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$id", fieldId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public static string? ParseDefaultUnit(string? formatConfigJson)
    {
        if (string.IsNullOrWhiteSpace(formatConfigJson))
        {
            return null;
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(formatConfigJson);
            if (doc.RootElement.TryGetProperty("default_unit", out JsonElement unitEl) &&
                unitEl.ValueKind == JsonValueKind.String)
            {
                string? trimmed = unitEl.GetString()?.Trim();
                return string.IsNullOrEmpty(trimmed) ? null : trimmed;
            }
        }
        catch
        {
        }
        return null;
    }

    public static string? SerializeDefaultUnitConfig(string? existingJson, string? defaultUnit)
    {
        string? trimmed = string.IsNullOrWhiteSpace(defaultUnit) ? null : defaultUnit.Trim();
        var map = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(existingJson))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(existingJson);
                if (parsed is not null)
                {
                    foreach (var kv in parsed)
                    {
                        if (!string.Equals(kv.Key, "default_unit", StringComparison.Ordinal))
                        {
                            map[kv.Key] = kv.Value;
                        }
                    }
                }
            }
            catch
            {
            }
        }

        if (trimmed is not null)
        {
            map["default_unit"] = trimmed;
        }

        return map.Count == 0 ? null : JsonSerializer.Serialize(map);
    }

    public static ObjectRefFieldConfig ParseObjectRefConfig(string? formatConfigJson)
    {
        if (string.IsNullOrWhiteSpace(formatConfigJson))
        {
            return new ObjectRefFieldConfig();
        }

        try
        {
            using JsonDocument doc = JsonDocument.Parse(formatConfigJson);
            bool allowMultiple = true;
            if (doc.RootElement.TryGetProperty("allow_multiple", out JsonElement amEl) &&
                (amEl.ValueKind == JsonValueKind.True || amEl.ValueKind == JsonValueKind.False))
            {
                allowMultiple = amEl.GetBoolean();
            }

            List<ObjectKind>? allowedKinds = null;
            if (doc.RootElement.TryGetProperty("allowed_kinds", out JsonElement kindsEl) &&
                kindsEl.ValueKind == JsonValueKind.Array)
            {
                allowedKinds = new List<ObjectKind>();
                foreach (JsonElement item in kindsEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    {
                        allowedKinds.Add(ObjectKindHelper.Parse(item.GetString()));
                    }
                }
            }

            return new ObjectRefFieldConfig(allowMultiple, allowedKinds);
        }
        catch
        {
            return new ObjectRefFieldConfig();
        }
    }

    public static string SerializeObjectRefConfig(ObjectRefFieldConfig config)
    {
        return JsonSerializer.Serialize(new
        {
            allow_multiple = config.AllowMultiple,
            allowed_kinds = config.AllowedKinds?.Distinct().Select(ObjectKindHelper.ToSql).ToArray()
        });
    }

    public Task AttachFieldToObjectAsync(long objectId, long fieldId, CancellationToken cancellationToken = default)
        => _writeQueue.EnqueueHighAsync(
            (conn, tx, ct) => AttachFieldToObjectAsync(conn, tx, objectId, fieldId, ct), cancellationToken);

    private static async ValueTask AttachFieldToObjectAsync(
        SqliteConnection conn, SqliteTransaction tx, long objectId, long fieldId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO field_values (object_id, field_id, updated_at)
            VALUES ($objId, $fid, $now);
            """;
        cmd.Parameters.AddWithValue("$objId", objectId);
        cmd.Parameters.AddWithValue("$fid", fieldId);
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<long> AddFieldChoiceAsync(long fieldId, string label, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        long choiceId = 0;

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO field_choices (guid, field_id, label, sort_order, is_disabled)
                VALUES ($guid, $fieldId, $label, 0, 0);
                SELECT last_insert_rowid();
                """;
            cmd.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
            cmd.Parameters.AddWithValue("$fieldId", fieldId);
            cmd.Parameters.AddWithValue("$label", label.Trim());
            choiceId = (long)(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
        }, cancellationToken).ConfigureAwait(false);

        return choiceId;
    }

    public async Task<IReadOnlyList<TagDto>> GetAllTagsAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await QueryAllTagsWithPathsAsync(conn, null, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<TagDto>> QueryAllTagsWithPathsAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        CancellationToken ct)
    {
        var raw = new List<(long Id, string Guid, long? ParentId, string Name, string ColorHex)>();
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT id, guid, parent_id, name, color_hex FROM tags ORDER BY name ASC, id ASC;";
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            raw.Add((
                reader.GetInt64(0),
                reader.GetString(1),
                reader.IsDBNull(2) ? null : reader.GetInt64(2),
                reader.GetString(3),
                reader.GetString(4)));
        }

        Dictionary<long, string> paths = BuildTagHierarchyPaths(raw.Select(x => (x.Id, x.ParentId, x.Name)));
        return raw
            .Select(x => new TagDto(x.Id, x.Guid, x.Name, x.ColorHex, x.ParentId, paths.GetValueOrDefault(x.Id, x.Name)))
            .OrderBy(t => t.HierarchyPath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Id)
            .ToList();
    }

    private static Dictionary<long, string> BuildTagHierarchyPaths(
        IEnumerable<(long Id, long? ParentId, string Name)> nodes)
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

    public async Task<IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>>> GetFormattedFieldValuesForObjectsAsync(
        IReadOnlyList<long> objectIds,
        IReadOnlyList<long>? fieldIds = null,
        CancellationToken cancellationToken = default,
        Action<long, IReadOnlyDictionary<long, FieldValueDto>>? capture = null)
    {
        if (objectIds.Count == 0)
        {
            return new Dictionary<long, IReadOnlyDictionary<long, string>>();
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<FieldDefinitionDto> defs = await GetFieldDefinitionsAsync(cancellationToken).ConfigureAwait(false);
        Dictionary<long, string> choiceLabels = defs
            .SelectMany(d => d.Choices)
            .ToDictionary(c => c.Id, c => c.Label);
        var values = await ReadFieldValuesForObjectsAsync(conn, objectIds, defs, fieldIds, cancellationToken).ConfigureAwait(false);
        if (capture is not null)
            foreach (var pair in values) capture(pair.Key, pair.Value);
        return values.ToDictionary(pair => pair.Key, pair => (IReadOnlyDictionary<long, string>)pair.Value
            .ToDictionary(value => value.Key, value => FormatFieldValueDisplay(value.Value, choiceLabels)));
    }

    private static async Task<Dictionary<long, Dictionary<long, FieldValueDto>>> ReadFieldValuesForObjectsAsync(
        SqliteConnection conn, IReadOnlyList<long> objectIds, IReadOnlyList<FieldDefinitionDto> definitions,
        IReadOnlyList<long>? fieldIds, CancellationToken cancellationToken)
    {
        string selectedIds = JsonSerializer.Serialize(objectIds.Distinct().ToArray());
        Dictionary<long, FieldDefinitionDto> defById = definitions.ToDictionary(d => d.Id);
        var multiByObjField = new Dictionary<(long ObjId, long FieldId), List<long>>();
        await using (var mcCmd = conn.CreateCommand())
        {
            mcCmd.CommandText = """
                SELECT object_id, field_id, choice_id
                FROM field_value_choices
                WHERE object_id IN (SELECT value FROM json_each($ids))
                  AND ($visible IS NULL OR field_id IN (SELECT value FROM json_each($visible)))
                ORDER BY choice_id ASC;
                """;
            mcCmd.Parameters.AddWithValue("$visible", fieldIds is { Count: > 0 } ? System.Text.Json.JsonSerializer.Serialize(fieldIds) : DBNull.Value);
            mcCmd.Parameters.AddWithValue("$ids", selectedIds);
            await using var mr = await mcCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await mr.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var key = (mr.GetInt64(0), mr.GetInt64(1));
                if (!multiByObjField.TryGetValue(key, out var list))
                {
                    list = new List<long>();
                    multiByObjField[key] = list;
                }
                list.Add(mr.GetInt64(2));
            }
        }

        var refsByObjField = await LoadObjectRefTargetsMapAsync(conn, null, objectIds.Distinct().ToArray(), cancellationToken, fieldIds).ConfigureAwait(false);

        HashSet<long>? fieldFilter = fieldIds is { Count: > 0 } ? fieldIds.ToHashSet() : null;
        var values = new Dictionary<long, Dictionary<long, FieldValueDto>>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT fv.object_id, fv.field_id, fv.text_value, fv.raw_text, fv.number_value,
                       fv.unit_text, fv.bool_value, fv.date_value, fv.choice_id, fv.number_max_value
                FROM field_values fv
                WHERE fv.object_id IN (SELECT value FROM json_each($ids))
                  AND ($visible IS NULL OR fv.field_id IN (SELECT value FROM json_each($visible)));
                """;
            cmd.Parameters.AddWithValue("$visible", fieldIds is { Count: > 0 } ? System.Text.Json.JsonSerializer.Serialize(fieldIds) : DBNull.Value);
            cmd.Parameters.AddWithValue("$ids", selectedIds);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long objId = reader.GetInt64(0);
                long fieldId = reader.GetInt64(1);
                if ((fieldFilter is not null && !fieldFilter.Contains(fieldId)) ||
                    !defById.TryGetValue(fieldId, out var def))
                {
                    continue;
                }

                var dto = new FieldValueDto(
                    fieldId,
                    def.Name,
                    def.DataType,
                    reader.IsDBNull(2) ? null : reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetDouble(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5),
                    reader.IsDBNull(6) ? null : reader.GetInt64(6) == 1,
                    reader.IsDBNull(7) ? null : reader.GetString(7),
                    reader.IsDBNull(8) ? null : reader.GetInt64(8),
                    multiByObjField.TryGetValue((objId, fieldId), out var mc) ? mc : Array.Empty<long>(),
                    refsByObjField.TryGetValue((objId, fieldId), out var objRefs) ? objRefs : Array.Empty<ObjectRefTargetDto>(),
                    reader.IsDBNull(9) ? null : reader.GetDouble(9));

                if (!values.TryGetValue(objId, out var map))
                {
                    map = new Dictionary<long, FieldValueDto>();
                    values[objId] = map;
                }
                map[fieldId] = dto;
            }
        }

        return values;
    }

    public async Task<string> UpdateSingleFieldCellAsync(
        long objectId,
        FieldDefinitionDto field,
        string? rawInput,
        CancellationToken cancellationToken = default)
    {
        FieldValueSaveInput saveInput = ParseCellInput(field, rawInput);
        await _writeQueue.EnqueueDetailOnlyAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await UpsertFieldValueAsync(conn, tx, objectId, saveInput, now, ct).ConfigureAwait(false);
            await using var touchCmd = conn.CreateCommand();
            touchCmd.Transaction = tx;
            touchCmd.CommandText = "UPDATE objects SET updated_at = $now WHERE id = $id;";
            touchCmd.Parameters.AddWithValue("$now", now);
            touchCmd.Parameters.AddWithValue("$id", objectId);
            await touchCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, objectId, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);

        IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>> refreshed =
            await GetFormattedFieldValuesForObjectsAsync(new[] { objectId }, new[] { field.Id }, cancellationToken).ConfigureAwait(false);
        return refreshed.TryGetValue(objectId, out var map) && map.TryGetValue(field.Id, out string? formatted)
            ? formatted
            : string.Empty;
    }

    public async Task<BatchEditInspection> InspectBatchFieldsAsync(
        IReadOnlyList<long> objectIds,
        CancellationToken cancellationToken = default)
    {
        long[] distinctIds = objectIds.Distinct().ToArray();
        if (distinctIds.Length == 0)
        {
            return new BatchEditInspection(0, false, string.Empty, Array.Empty<BatchFieldInspection>());
        }

        (bool summaryMulti, string commonSummary) = await InspectBatchSummaryAsync(distinctIds, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<FieldDefinitionDto> defs = await GetFieldDefinitionsAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyDictionary<long, IReadOnlyDictionary<long, string>> formattedByObj =
            await GetFormattedFieldValuesForObjectsAsync(distinctIds, cancellationToken: cancellationToken).ConfigureAwait(false);

        var fieldInspections = new List<BatchFieldInspection>(defs.Count);
        foreach (FieldDefinitionDto def in defs)
        {
            var distinctDisplays = new HashSet<string>(StringComparer.Ordinal);
            foreach (long oid in distinctIds)
            {
                string val = formattedByObj.TryGetValue(oid, out var map) && map.TryGetValue(def.Id, out string? s)
                    ? s
                    : string.Empty;
                distinctDisplays.Add(val);
            }

            bool hasMulti = distinctDisplays.Count > 1;
            string common = hasMulti ? string.Empty : (distinctDisplays.FirstOrDefault() ?? string.Empty);
            FieldValueDto? commonDto = null;
            if (!hasMulti && !string.IsNullOrEmpty(common))
            {
                ObjectDetailDto? sample = await GetObjectDetailAsync(distinctIds[0], cancellationToken).ConfigureAwait(false);
                commonDto = sample?.FieldValues.FirstOrDefault(f => f.FieldId == def.Id);
            }

            fieldInspections.Add(new BatchFieldInspection(
                def.Id,
                def.Name,
                def.DataType,
                hasMulti,
                common,
                commonDto,
                def.Choices));
        }

        return new BatchEditInspection(distinctIds.Length, summaryMulti, commonSummary, fieldInspections);
    }

    public async Task<BatchCommitReport> BatchEditObjectsAsync(
        IReadOnlyList<long> objectIds,
        bool updateSummary,
        string? summary,
        IReadOnlyList<BatchFieldEditItem> fieldEdits,
        int batchSize = 500,
        CancellationToken cancellationToken = default,
        IReadOnlyDictionary<long, ObjectMetadataSnapshot>? expected = null,
        Action<IReadOnlyList<MetadataChange>>? onCommitted = null)
    {
        long[] ids = objectIds.Distinct().ToArray();
        int safeBatchSize = Math.Clamp(batchSize, 1, 500);
        if (ids.Length == 0 || (!updateSummary && fieldEdits.All(e => e.Mode == BatchFieldEditMode.Keep)))
        {
            return new BatchCommitReport(ids.Length, 0, Array.Empty<long>());
        }

        int committed = 0;
        for (int start = 0; start < ids.Length; start += safeBatchSize)
        {
            long[] chunk = ids.Skip(start).Take(safeBatchSize).ToArray();
            MetadataChange[]? changes = null;
            try
            {
                await _writeQueue.EnqueueDetailOnlyAsync(async (conn, tx, ct) =>
                {
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    var current = expected is null ? null :
                        (await SessionUndoService.ReadAsync(conn, tx, chunk, ct).ConfigureAwait(false)).ToDictionary(s => s.ObjectId);
                    var inputs = fieldEdits.Where(e => e.Mode != BatchFieldEditMode.Keep)
                        .Select(e => e.Mode == BatchFieldEditMode.Clear ? new FieldValueSaveInput(e.FieldId) :
                            e.Value is { } v && v.FieldId == e.FieldId ? v : throw new InvalidOperationException("预览属性与提交内容不符。")).ToArray();
                    foreach (long id in chunk)
                    {
                        if (expected is not null)
                        {
                            if (!expected.TryGetValue(id, out var basis) || !current!.TryGetValue(id, out var actual))
                                throw new InvalidOperationException("批量编辑目标已改变，请重新预览。");
                            CheckEdit(basis, actual, updateSummary ? summary ?? "" : null, inputs);
                        }
                        if (updateSummary)
                        {
                            await using var sumCmd = conn.CreateCommand();
                            sumCmd.Transaction = tx;
                            sumCmd.CommandText = "UPDATE objects SET summary = $summary, updated_at = $now WHERE id = $id;";
                            sumCmd.Parameters.AddWithValue("$summary", summary ?? string.Empty);
                            sumCmd.Parameters.AddWithValue("$now", now);
                            sumCmd.Parameters.AddWithValue("$id", id);
                            await sumCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                        }
                        else
                        {
                            await using var touchCmd = conn.CreateCommand();
                            touchCmd.Transaction = tx;
                            touchCmd.CommandText = "UPDATE objects SET updated_at = $now WHERE id = $id;";
                            touchCmd.Parameters.AddWithValue("$now", now);
                            touchCmd.Parameters.AddWithValue("$id", id);
                            await touchCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                        }

                        foreach (BatchFieldEditItem edit in fieldEdits)
                        {
                            if (edit.Mode == BatchFieldEditMode.Keep)
                            {
                                continue;
                            }

                            if (edit.Mode == BatchFieldEditMode.Clear)
                            {
                                await ClearFieldValueAsync(conn, tx, id, edit.FieldId, now, ct).ConfigureAwait(false);
                            }
                            else if (edit.Value is not null)
                            {
                                await UpsertFieldValueAsync(conn, tx, id, edit.Value, now, ct).ConfigureAwait(false);
                            }
                        }

                        await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, id, ct).ConfigureAwait(false);
                    }
                    if (current is not null && onCommitted is not null)
                        changes = (await SessionUndoService.ReadAsync(conn, tx, chunk, ct).ConfigureAwait(false))
                            .Select(s => new MetadataChange(current[s.ObjectId], s, now)).ToArray();
                }, cancellationToken).ConfigureAwait(false);

                committed += chunk.Length;
                if (changes is not null) onCommitted!(changes);
            }
            catch (Exception ex)
            {
                long[] failed = ids.Skip(committed).ToArray();
                return new BatchCommitReport(ids.Length, committed, failed, ex.Message);
            }
        }

        return new BatchCommitReport(ids.Length, committed, Array.Empty<long>());
    }

    public static IReadOnlyList<string> FindSimilarUnits(string? inputUnit, IEnumerable<string> existingUnits)
    {
        if (string.IsNullOrWhiteSpace(inputUnit))
        {
            return Array.Empty<string>();
        }

        string trimmed = inputUnit.Trim();
        string normalized = NormalizeUnitForSimilarity(trimmed);
        return existingUnits
            .Where(u => !string.Equals(u, trimmed, StringComparison.Ordinal) &&
                        string.Equals(NormalizeUnitForSimilarity(u), normalized, StringComparison.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
    }

    private static string NormalizeUnitForSimilarity(string unit)
    {
        var chars = new List<char>(unit.Length);
        foreach (char c in unit)
        {
            if (!char.IsWhiteSpace(c))
            {
                chars.Add(char.ToLowerInvariant(c));
            }
        }
        return new string(chars.ToArray());
    }

    public static string FormatFieldValueDisplay(FieldValueDto val, IReadOnlyDictionary<long, string> choiceLabels)
    {
        return val.DataType switch
        {
            FieldDataType.SingleSelect => val.ChoiceId is long cid && choiceLabels.TryGetValue(cid, out string? label) ? label : string.Empty,
            FieldDataType.MultiSelect => string.Join("; ", val.MultiChoiceIds.Where(choiceLabels.ContainsKey).Select(id => choiceLabels[id])),
            FieldDataType.ObjectRef => val.ObjectRefs is { Count: > 0 }
                ? string.Join("; ", val.ObjectRefs.Select(r =>
                    r.RecordStatus == RecordStatus.Trashed ? $"{r.DisplayName}(已移入回收站)" : r.DisplayName))
                : string.Empty,
            FieldDataType.Boolean => val.BoolValue switch
            {
                true => "是",
                false => "否",
                _ => val.TextValue ?? string.Empty
            },
            FieldDataType.Number or FieldDataType.NumberWithUnit => FormatNumber(val),
            FieldDataType.NumberRange => FormatNumberRangeDisplay(val.NumberValue, val.NumberMaxValue, val.UnitText, val.RawText),
            FieldDataType.Date or FieldDataType.DateTime => val.DateValue ?? val.TextValue ?? string.Empty,
            _ => val.TextValue ?? val.RawText ?? string.Empty
        };
    }

    private static string FormatNumber(FieldValueDto value)
    {
        string? number = string.IsNullOrWhiteSpace(value.RawText)
            ? value.NumberValue?.ToString(CultureInfo.InvariantCulture)
            : value.RawText.Trim();
        // 模板可以只预填单位。没有数值时不把单位单独当作实验结果。
        if (number is null) return string.Empty;
        return string.IsNullOrWhiteSpace(value.UnitText) ? number : $"{number} {value.UnitText.Trim()}";
    }

    public static string FormatNumberRangeDisplay(double? min, double? max, string? unitText, string? rawFallback = null)
    {
        string body;
        if (min is double lo && max is double hi)
        {
            body = $"{lo.ToString("G", CultureInfo.InvariantCulture)} ~ {hi.ToString("G", CultureInfo.InvariantCulture)}";
        }
        else if (min is double onlyMin)
        {
            body = $"≥ {onlyMin.ToString("G", CultureInfo.InvariantCulture)}";
        }
        else if (max is double onlyMax)
        {
            body = $"≤ {onlyMax.ToString("G", CultureInfo.InvariantCulture)}";
        }
        else
        {
            body = rawFallback?.Trim() ?? string.Empty;
        }

        if (string.IsNullOrEmpty(body))
        {
            return string.Empty;
        }

        string? unit = string.IsNullOrWhiteSpace(unitText) ? null : unitText.Trim();
        return unit is null ? body : $"{body} {unit}";
    }

    public static FieldValueSaveInput ParseCellInput(FieldDefinitionDto field, string? rawInput, string? existingUnit = null)
    {
        string trimmed = (rawInput ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return new FieldValueSaveInput(
                field.Id,
                MultiChoiceIds: field.DataType == FieldDataType.MultiSelect ? Array.Empty<long>() : null,
                ObjectRefTargetIds: field.DataType == FieldDataType.ObjectRef ? Array.Empty<long>() : null);
        }

        if (field.DataType == FieldDataType.ObjectRef)
        {
            throw new InvalidOperationException($"属性“{field.Name}”需要选择一条记录，不能直接输入文字。");
        }

        switch (field.DataType)
        {
            case FieldDataType.Number:
            case FieldDataType.NumberWithUnit:
                int spaceIdx = trimmed.IndexOfAny(new[] { ' ', '\t' });
                string numPart = spaceIdx > 0 ? trimmed[..spaceIdx].Trim() : trimmed;
                string? unitPart = spaceIdx > 0 ? trimmed[(spaceIdx + 1)..].Trim() : null;
                if (!StrictNumericParser.TryParseDouble(numPart, out double numWithUnit))
                {
                    throw new InvalidOperationException($"属性“{field.Name}”数值格式无效，仅允许数字或科学计数法（如 5e-3 mV/s）。");
                }
                return new FieldValueSaveInput(
                    field.Id,
                    RawText: numPart,
                    NumberValue: numWithUnit,
                    UnitText: string.IsNullOrEmpty(unitPart) ? existingUnit : unitPart);

            case FieldDataType.NumberRange:
                return ParseRangeCellInput(field, trimmed, existingUnit);

            case FieldDataType.Boolean:
                bool? parsedBool = trimmed.ToLowerInvariant() switch
                {
                    "1" or "true" or "是" or "yes" => true,
                    "0" or "false" or "否" or "no" => false,
                    _ => null
                };
                return new FieldValueSaveInput(field.Id, TextValue: trimmed, BoolValue: parsedBool);

            case FieldDataType.Date:
            case FieldDataType.DateTime:
                return new FieldValueSaveInput(field.Id, DateValue: trimmed);

            case FieldDataType.SingleSelect:
                FieldChoiceDto? choice = field.Choices.FirstOrDefault(c =>
                    string.Equals(c.Label, trimmed, StringComparison.OrdinalIgnoreCase));
                if (choice is null)
                {
                    throw new InvalidOperationException($"属性“{field.Name}”无选项“{trimmed}”");
                }
                return new FieldValueSaveInput(field.Id, ChoiceId: choice.Id);

            case FieldDataType.MultiSelect:
                string[] parts = trimmed.Split(new[] { ';', '；', ',', '，' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                var ids = new List<long>();
                foreach (string part in parts)
                {
                    FieldChoiceDto? matched = field.Choices.FirstOrDefault(c =>
                        string.Equals(c.Label, part, StringComparison.OrdinalIgnoreCase));
                    if (matched is null)
                    {
                        throw new InvalidOperationException($"属性“{field.Name}”无选项“{part}”");
                    }
                    ids.Add(matched.Id);
                }
                return new FieldValueSaveInput(field.Id, MultiChoiceIds: ids);

            default:
                return new FieldValueSaveInput(field.Id, TextValue: trimmed);
        }
    }

    private static async Task ClearFieldValueAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long objectId,
        long fieldId,
        long now,
        CancellationToken ct)
    {
        await UpsertFieldValueAsync(
            conn,
            tx,
            objectId,
            new FieldValueSaveInput(
                fieldId,
                MultiChoiceIds: Array.Empty<long>(),
                ObjectRefTargetIds: Array.Empty<long>()),
            now,
            ct).ConfigureAwait(false);
    }

    public async Task<ObjectDetailDto?> GetObjectDetailAsync(long objectId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        string guid;
        string summary;
        long updatedAt;
        ObjectKind kind;
        string displayName;
        string entityCode;
        await using (var objCmd = conn.CreateCommand())
        {
            objCmd.CommandText = """
                SELECT o.guid, o.summary, o.updated_at, o.kind,
                       COALESCE(f.name, e.title, '#' || CAST(o.id AS TEXT)),
                       COALESCE(e.code, '')
                FROM objects o
                LEFT JOIN files f ON f.object_id = o.id
                LEFT JOIN entities e ON e.object_id = o.id
                WHERE o.id = $id;
                """;
            objCmd.Parameters.AddWithValue("$id", objectId);
            await using var reader = await objCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            guid = reader.GetString(0);
            summary = reader.GetString(1);
            updatedAt = reader.GetInt64(2);
            kind = ObjectKindHelper.Parse(reader.GetString(3));
            displayName = reader.GetString(4);
            entityCode = reader.GetString(5);
        }

        Dictionary<(long ObjId, long FieldId), List<ObjectRefTargetDto>> refsMap =
            await LoadObjectRefTargetsMapAsync(conn, null, [objectId], cancellationToken).ConfigureAwait(false);

        var multiChoices = new Dictionary<long, List<long>>();
        await using (var mcCmd = conn.CreateCommand())
        {
            mcCmd.CommandText = "SELECT field_id, choice_id FROM field_value_choices WHERE object_id = $id ORDER BY choice_id ASC;";
            mcCmd.Parameters.AddWithValue("$id", objectId);
            await using var reader = await mcCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long fid = reader.GetInt64(0);
                if (!multiChoices.TryGetValue(fid, out var list))
                {
                    list = new List<long>();
                    multiChoices[fid] = list;
                }
                list.Add(reader.GetInt64(1));
            }
        }

        var values = new List<FieldValueDto>();
        await using (var valCmd = conn.CreateCommand())
        {
            valCmd.CommandText = """
                SELECT fv.field_id, fd.name, fd.data_type,
                       fv.text_value, fv.raw_text, fv.number_value, fv.unit_text, fv.bool_value, fv.date_value, fv.choice_id,
                       fv.number_max_value
                FROM field_values fv
                INNER JOIN field_definitions fd ON fd.id = fv.field_id
                WHERE fv.object_id = $id
                ORDER BY fd.sort_order ASC, fd.id ASC;
                """;
            valCmd.Parameters.AddWithValue("$id", objectId);
            await using var reader = await valCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long fid = reader.GetInt64(0);
                values.Add(new FieldValueDto(
                    fid,
                    reader.GetString(1),
                    ParseDataType(reader.GetString(2)),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetDouble(5),
                    reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetInt64(7) == 1,
                    reader.IsDBNull(8) ? null : reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetInt64(9),
                    multiChoices.TryGetValue(fid, out var mc) ? mc : Array.Empty<long>(),
                    refsMap.TryGetValue((objectId, fid), out var objRefs) ? objRefs : Array.Empty<ObjectRefTargetDto>(),
                    reader.IsDBNull(10) ? null : reader.GetDouble(10)));
            }
        }

        IReadOnlyDictionary<long, TagDto> allTagsById = (await QueryAllTagsWithPathsAsync(conn, null, cancellationToken).ConfigureAwait(false))
            .ToDictionary(t => t.Id);
        var tags = new List<TagDto>();
        await using (var tagCmd = conn.CreateCommand())
        {
            tagCmd.CommandText = """
                SELECT t.id, t.guid, t.name, t.color_hex, t.parent_id
                FROM object_tags ot
                INNER JOIN tags t ON t.id = ot.tag_id
                WHERE ot.object_id = $id
                ORDER BY t.name ASC;
                """;
            tagCmd.Parameters.AddWithValue("$id", objectId);
            await using var reader = await tagCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long tid = reader.GetInt64(0);
                if (allTagsById.TryGetValue(tid, out var fullTag))
                {
                    tags.Add(fullTag);
                }
                else
                {
                    tags.Add(new TagDto(
                        tid,
                        reader.GetString(1),
                        reader.GetString(2),
                        reader.GetString(3),
                        reader.IsDBNull(4) ? null : reader.GetInt64(4),
                        reader.GetString(2)));
                }
            }
        }

        var comments = new List<CommentDto>();
        await using (var cmtCmd = conn.CreateCommand())
        {
            cmtCmd.CommandText = """
                SELECT id, guid, object_id, content, created_at, updated_at
                FROM comments
                WHERE object_id = $id
                ORDER BY created_at DESC, id DESC;
                """;
            cmtCmd.Parameters.AddWithValue("$id", objectId);
            await using var reader = await cmtCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                comments.Add(new CommentDto(
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetInt64(2),
                    reader.GetString(3),
                    reader.GetInt64(4),
                    reader.GetInt64(5)));
            }
        }

        IReadOnlyList<FileLinkView> links = await FileLinkService.QueryLinksAsync(conn, objectId, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ReverseReferenceView> reverseRefs = await QueryReverseReferencesAsync(conn, objectId, cancellationToken).ConfigureAwait(false);
        return new ObjectDetailDto(
            objectId,
            guid,
            summary,
            updatedAt,
            values,
            tags,
            comments,
            links,
            kind,
            displayName,
            entityCode,
            reverseRefs);
    }

    public async Task<long> SaveSummaryAndFieldsAsync(
        long objectId,
        string summary,
        IReadOnlyList<FieldValueSaveInput> fields,
        ObjectDetailDto? expectedDetail = null,
        CancellationToken cancellationToken = default)
    {
        if (expectedDetail is not null)
        {
            if (expectedDetail.ObjectId != objectId) throw new InvalidOperationException("记录身份不符。");
            return (await SaveEditAsync(ObjectMetadataSnapshot.FromDetail(expectedDetail),
                summary == expectedDetail.Summary ? null : summary, fields, cancellationToken).ConfigureAwait(false)).UpdatedAt;
        }

        long savedUpdatedAt = 0;
        await _writeQueue.EnqueueDetailOnlyAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await using (var objCmd = conn.CreateCommand())
            {
                objCmd.Transaction = tx;
                objCmd.CommandText = "UPDATE objects SET summary = $summary, updated_at = $now WHERE id = $id;";
                objCmd.Parameters.AddWithValue("$summary", summary ?? string.Empty);
                objCmd.Parameters.AddWithValue("$now", now);
                objCmd.Parameters.AddWithValue("$id", objectId);
                await objCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (FieldValueSaveInput field in fields)
            {
                await UpsertFieldValueAsync(conn, tx, objectId, field, now, ct).ConfigureAwait(false);
            }

            await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, objectId, ct).ConfigureAwait(false);
            savedUpdatedAt = now;
        }, cancellationToken).ConfigureAwait(false);
        return savedUpdatedAt;
    }

    public Task AddTagToObjectAsync(long objectId, string tagName, string colorHex = "#6B7280", CancellationToken cancellationToken = default)
        => AddTagToObjectAsync(objectId, tagName, colorHex, parentId: null, cancellationToken);

    public Task AddTagToObjectAsync(
        long objectId,
        string tagName,
        string colorHex,
        long? parentId,
        CancellationToken cancellationToken = default) =>
        AddTagToObjectAsync(objectId, tagName, colorHex, parentId, createdIds: null, cancellationToken);

    public async Task<IReadOnlyList<long>> AddTagTrackingCreationAsync(long objectId, string tagName,
        CancellationToken cancellationToken = default, Action<MetadataChange>? onCommitted = null)
    {
        var createdIds = new List<long>();
        await AddTagToObjectAsync(objectId, tagName, "#6B7280", parentId: null, createdIds, cancellationToken, onCommitted).ConfigureAwait(false);
        return createdIds;
    }

    private async Task AddTagToObjectAsync(long objectId, string tagName, string colorHex, long? parentId,
        List<long>? createdIds, CancellationToken cancellationToken, Action<MetadataChange>? onCommitted = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tagName);
        string trimmed = tagName.Trim();

        await ChangeObjectAsync(objectId, onCommitted, async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long tagId = await EnsureTagAsync(conn, tx, trimmed, colorHex, parentId, now, ct, createdIds).ConfigureAwait(false);

            await using (var linkCmd = conn.CreateCommand())
            {
                linkCmd.Transaction = tx;
                linkCmd.CommandText = """
                    INSERT OR IGNORE INTO object_tags (object_id, tag_id, created_at)
                    VALUES ($objId, $tagId, $now);
                    """;
                linkCmd.Parameters.AddWithValue("$objId", objectId);
                linkCmd.Parameters.AddWithValue("$tagId", tagId);
                linkCmd.Parameters.AddWithValue("$now", now);
                await linkCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, objectId, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<long> CreateTagAsync(
        string tagName,
        string colorHex = "#6B7280",
        long? parentId = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tagName);
        long tagId = 0;
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            tagId = await EnsureTagAsync(conn, tx, tagName.Trim(), colorHex, parentId, now, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return tagId;
    }

    public async Task AddTagByIdToObjectAsync(long objectId, long tagId, CancellationToken cancellationToken = default, Action<MetadataChange>? onCommitted = null)
    {
        await ChangeObjectAsync(objectId, onCommitted, async (conn, tx, ct) =>
        {
            await using var linkCmd = conn.CreateCommand();
            linkCmd.Transaction = tx;
            linkCmd.CommandText = """
                INSERT OR IGNORE INTO object_tags (object_id, tag_id, created_at)
                VALUES ($objId, $tagId, $now);
                """;
            linkCmd.Parameters.AddWithValue("$objId", objectId);
            linkCmd.Parameters.AddWithValue("$tagId", tagId);
            linkCmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await linkCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, objectId, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<BatchCommitReport> AddTagByIdToObjectsAsync(IReadOnlyList<long> objectIds, long tagId, CancellationToken cancellationToken = default)
        => (await AddTagWithDeltaAsync(objectIds, tagId, cancellationToken).ConfigureAwait(false)).Report;

    public async Task<(BatchCommitReport Report, IReadOnlyList<long> Added)> AddTagWithDeltaAsync(
        IReadOnlyList<long> objectIds, long tagId, CancellationToken cancellationToken = default)
    {
        long[] ids = objectIds.Distinct().ToArray();
        var added = new List<long>();
        int committed = 0;
        foreach (long[] batch in ids.Chunk(500))
        {
            try
            {
                var batchAdded = new List<long>();
                await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
                {
                    foreach (long id in batch)
                    {
                        await using var check = conn.CreateCommand();
                        check.Transaction = tx;
                        check.CommandText = "SELECT COUNT(*) FROM objects WHERE id=$id AND record_status!='trashed';";
                        check.Parameters.AddWithValue("$id", id);
                        if ((long)(await check.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L) != 1)
                            throw new InvalidOperationException($"记录 #{id} 已删除或移入回收站，请刷新。");
                        await using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = "INSERT OR IGNORE INTO object_tags(object_id,tag_id,created_at) VALUES($id,$tag,$now);";
                        cmd.Parameters.AddWithValue("$id", id);
                        cmd.Parameters.AddWithValue("$tag", tagId);
                        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) == 1)
                        {
                            batchAdded.Add(id);
                            await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, id, ct).ConfigureAwait(false);
                        }
                    }
                }, cancellationToken).ConfigureAwait(false);
                added.AddRange(batchAdded);
                committed += batch.Length;
            }
            catch (Exception ex)
            {
                return (new(ids.Length, committed, ids.Skip(committed).ToArray(), ex.Message), added);
            }
        }
        return (new(ids.Length, committed, []), added);
    }

    public async Task SetTagParentAsync(long tagId, long? parentId, CancellationToken cancellationToken = default)
    {
        if (parentId == tagId)
        {
            throw new InvalidOperationException("不能把标签移到它自己下面。");
        }

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            if (parentId is long pid)
            {
                long? cursor = pid;
                var visited = new HashSet<long>();
                while (cursor is long cid && visited.Add(cid))
                {
                    if (cid == tagId)
                    {
                        throw new InvalidOperationException("不能把标签移到自己的子标签下。");
                    }

                    await using var parentCmd = conn.CreateCommand();
                    parentCmd.Transaction = tx;
                    parentCmd.CommandText = "SELECT parent_id FROM tags WHERE id = $cid;";
                    parentCmd.Parameters.AddWithValue("$cid", cid);
                    object? next = await parentCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                    cursor = next is long p ? p : null;
                }
            }

            await using (var dupCmd = conn.CreateCommand())
            {
                dupCmd.Transaction = tx;
                dupCmd.CommandText = """
                    SELECT COUNT(1)
                    FROM tags t1
                    INNER JOIN tags self ON self.id = $id
                    WHERE t1.parent_id IS $pid
                      AND t1.name = self.name
                      AND t1.id != $id;
                    """;
                dupCmd.Parameters.AddWithValue("$id", tagId);
                dupCmd.Parameters.AddWithValue("$pid", (object?)parentId ?? DBNull.Value);
                if (Convert.ToInt64(await dupCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L) > 0)
                {
                    throw new InvalidOperationException("这里已有同名标签，请先改名再移动。");
                }
            }

            await using var updCmd = conn.CreateCommand();
            updCmd.Transaction = tx;
            updCmd.CommandText = "UPDATE tags SET parent_id = $pid WHERE id = $id;";
            updCmd.Parameters.AddWithValue("$pid", (object?)parentId ?? DBNull.Value);
            updCmd.Parameters.AddWithValue("$id", tagId);
            await updCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<(int SourceObjectCount, int TargetAlreadyTaggedCount, int ChildTagCount)> PreviewTagMergeAsync(
        long sourceTagId,
        long targetTagId,
        CancellationToken cancellationToken = default)
    {
        if (sourceTagId == targetTagId)
        {
            return (0, 0, 0);
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var srcCmd = conn.CreateCommand();
        srcCmd.CommandText = "SELECT COUNT(1) FROM object_tags WHERE tag_id = $src;";
        srcCmd.Parameters.AddWithValue("$src", sourceTagId);
        int srcCount = Convert.ToInt32(await srcCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0);

        await using var overlapCmd = conn.CreateCommand();
        overlapCmd.CommandText = """
            SELECT COUNT(1) FROM object_tags ot1
            INNER JOIN object_tags ot2 ON ot1.object_id = ot2.object_id
            WHERE ot1.tag_id = $src AND ot2.tag_id = $dst;
            """;
        overlapCmd.Parameters.AddWithValue("$src", sourceTagId);
        overlapCmd.Parameters.AddWithValue("$dst", targetTagId);
        int overlapCount = Convert.ToInt32(await overlapCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0);

        await using var childCmd = conn.CreateCommand();
        childCmd.CommandText = "SELECT COUNT(1) FROM tags WHERE parent_id = $src;";
        childCmd.Parameters.AddWithValue("$src", sourceTagId);
        int childCount = Convert.ToInt32(await childCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0);

        return (srcCount, overlapCount, childCount);
    }

    public async Task MergeTagsAsync(
        long sourceTagId,
        long targetTagId,
        CancellationToken cancellationToken = default)
    {
        if (sourceTagId == targetTagId)
        {
            throw new InvalidOperationException("不能将标签合并到自身。");
        }

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            long? targetCursor = targetTagId;
            var visited = new HashSet<long>();
            while (targetCursor is long cid && visited.Add(cid))
            {
                if (cid == sourceTagId)
                {
                    throw new InvalidOperationException("不能把标签合并到自己的子标签中。请先移出子标签。");
                }
                await using var pCmd = conn.CreateCommand();
                pCmd.Transaction = tx;
                pCmd.CommandText = "SELECT parent_id FROM tags WHERE id = $cid;";
                pCmd.Parameters.AddWithValue("$cid", cid);
                object? p = await pCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
                targetCursor = p is long pid ? pid : null;
            }

            List<long> affectedObjects = await QueryAffectedObjectIdsAsync(
                conn, tx, "SELECT object_id FROM object_tags WHERE tag_id = $id;", sourceTagId, ct).ConfigureAwait(false);

            await using (var dupChildCmd = conn.CreateCommand())
            {
                dupChildCmd.Transaction = tx;
                dupChildCmd.CommandText = """
                    SELECT COUNT(1)
                    FROM tags c
                    INNER JOIN tags existing ON existing.parent_id = $dst AND existing.name = c.name
                    WHERE c.parent_id = $src;
                    """;
                dupChildCmd.Parameters.AddWithValue("$src", sourceTagId);
                dupChildCmd.Parameters.AddWithValue("$dst", targetTagId);
                if (Convert.ToInt64(await dupChildCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L) > 0)
                {
                    throw new InvalidOperationException("这两个标签下有同名的子标签。请先给子标签改名，或将它们合并。");
                }
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await using (var copyCmd = conn.CreateCommand())
            {
                copyCmd.Transaction = tx;
                copyCmd.CommandText = """
                    INSERT OR IGNORE INTO object_tags (object_id, tag_id, created_at)
                    SELECT object_id, $dst, $now
                    FROM object_tags
                    WHERE tag_id = $src;
                    """;
                copyCmd.Parameters.AddWithValue("$src", sourceTagId);
                copyCmd.Parameters.AddWithValue("$dst", targetTagId);
                copyCmd.Parameters.AddWithValue("$now", now);
                await copyCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var moveChildrenCmd = conn.CreateCommand())
            {
                moveChildrenCmd.Transaction = tx;
                moveChildrenCmd.CommandText = "UPDATE tags SET parent_id = $dst WHERE parent_id = $src;";
                moveChildrenCmd.Parameters.AddWithValue("$src", sourceTagId);
                moveChildrenCmd.Parameters.AddWithValue("$dst", targetTagId);
                await moveChildrenCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            await using (var delTagCmd = conn.CreateCommand())
            {
                delTagCmd.Transaction = tx;
                delTagCmd.CommandText = "DELETE FROM tags WHERE id = $src;";
                delTagCmd.Parameters.AddWithValue("$src", sourceTagId);
                await delTagCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (long oid in affectedObjects)
            {
                await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, oid, ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<long> EnsureTagAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string trimmedName,
        string colorHex,
        long? parentId,
        long now,
        CancellationToken ct,
        List<long>? createdIds = null)
    {
        if (trimmedName.Contains('/'))
        {
            string[] parts = trimmedName.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) throw new ArgumentException("标签名称不能为空。");
            long? cursor = parentId;
            foreach (string part in parts)
                cursor = await EnsureTagAsync(conn, tx, part, colorHex, cursor, now, ct, createdIds).ConfigureAwait(false);
            return cursor!.Value;
        }
        await using (var findCmd = conn.CreateCommand())
        {
            findCmd.Transaction = tx;
            findCmd.CommandText = "SELECT id FROM tags WHERE name = $name AND parent_id IS $pid LIMIT 1;";
            findCmd.Parameters.AddWithValue("$name", trimmedName);
            findCmd.Parameters.AddWithValue("$pid", (object?)parentId ?? DBNull.Value);
            object? existing = await findCmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
            if (existing is long id)
            {
                return id;
            }
        }

        await using var insCmd = conn.CreateCommand();
        insCmd.Transaction = tx;
        insCmd.CommandText = """
            INSERT INTO tags (guid, parent_id, name, color_hex, created_at)
            VALUES ($guid, $pid, $name, $color, $now);
            SELECT last_insert_rowid();
            """;
        insCmd.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
        insCmd.Parameters.AddWithValue("$pid", (object?)parentId ?? DBNull.Value);
        insCmd.Parameters.AddWithValue("$name", trimmedName);
        insCmd.Parameters.AddWithValue("$color", string.IsNullOrWhiteSpace(colorHex) ? "#6B7280" : colorHex.Trim());
        insCmd.Parameters.AddWithValue("$now", now);
        long createdId = (long)(await insCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
        createdIds?.Add(createdId);
        return createdId;
    }

    /// <summary>Turn old slash-delimited labels into real parents without changing leaf IDs or object links.</summary>
    public Task NormalizeLegacyTagPathsAsync(CancellationToken cancellationToken = default) =>
        _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            var legacy = new List<(long Id, long? Parent, string Name, string Color)>();
            await using (var read = conn.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT id, parent_id, name, color_hex FROM tags WHERE instr(name, '/') > 0 ORDER BY length(name), id;";
                await using var rows = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await rows.ReadAsync(ct).ConfigureAwait(false))
                    legacy.Add((rows.GetInt64(0), rows.IsDBNull(1) ? null : rows.GetInt64(1), rows.GetString(2), rows.GetString(3)));
            }
            bool changed = false;
            foreach (var tag in legacy)
            {
                string[] parts = tag.Name.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                long? parent = tag.Parent;
                foreach (string part in parts[..^1])
                    parent = await EnsureTagAsync(conn, tx, part, tag.Color, parent, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct).ConfigureAwait(false);
                await using var update = conn.CreateCommand();
                update.Transaction = tx;
                // Preserve both tags when an actual hierarchy already contains the same name.
                update.CommandText = """
                    UPDATE tags SET parent_id=$parent, name=$name WHERE id=$id
                    AND NOT EXISTS (SELECT 1 FROM tags WHERE parent_id IS $parent AND name=$name AND id!=$id);
                    """;
                update.Parameters.AddWithValue("$parent", (object?)parent ?? DBNull.Value);
                update.Parameters.AddWithValue("$name", parts[^1]); update.Parameters.AddWithValue("$id", tag.Id);
                changed |= await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false) > 0;
            }
            if (changed)
            {
                var ids = new List<long>();
                await using (var read = conn.CreateCommand())
                {
                    read.Transaction = tx; read.CommandText = "SELECT DISTINCT object_id FROM object_tags;";
                    await using var rows = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await rows.ReadAsync(ct).ConfigureAwait(false)) ids.Add(rows.GetInt64(0));
                }
                foreach (long id in ids) await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, id, ct).ConfigureAwait(false);
            }
        }, cancellationToken);

    public Task RemoveTagFromObjectAsync(long objectId, long tagId, CancellationToken cancellationToken = default, Action<MetadataChange>? onCommitted = null)
        => RemoveTagFromObjectAsync(objectId, tagId, createdTagIds: null, cancellationToken, onCommitted);

    public Task CancelCreatedTagAsync(long objectId, long tagId, IReadOnlySet<long> createdTagIds,
        CancellationToken cancellationToken = default)
        => RemoveTagFromObjectAsync(objectId, tagId, createdTagIds.ToHashSet(), cancellationToken);

    private async Task RemoveTagFromObjectAsync(long objectId, long tagId, HashSet<long>? createdTagIds, CancellationToken cancellationToken, Action<MetadataChange>? onCommitted = null)
    {
        await ChangeObjectAsync(objectId, onCommitted, async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM object_tags WHERE object_id = $objId AND tag_id = $tagId;";
            cmd.Parameters.AddWithValue("$objId", objectId);
            cmd.Parameters.AddWithValue("$tagId", tagId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            if (createdTagIds?.Contains(tagId) == true)
            {
                const string pathFromLeaf = """
                    WITH RECURSIVE path(id, parent_id, depth) AS (
                        SELECT id, parent_id, 0 FROM tags WHERE id = $id
                        UNION ALL
                        SELECT t.id, t.parent_id, p.depth + 1 FROM tags t JOIN path p ON t.id = p.parent_id
                    ) SELECT id FROM path ORDER BY depth;
                    """;
                var path = await QueryAffectedObjectIdsAsync(conn, tx, pathFromLeaf, tagId, ct).ConfigureAwait(false);
                foreach (long id in path.Where(createdTagIds.Contains))
                {
                    await using var delete = conn.CreateCommand();
                    delete.Transaction = tx;
                    delete.CommandText = """
                        DELETE FROM tags WHERE id = $id
                        AND NOT EXISTS (SELECT 1 FROM object_tags WHERE tag_id = $id)
                        AND NOT EXISTS (SELECT 1 FROM tags WHERE parent_id = $id);
                        """;
                    delete.Parameters.AddWithValue("$id", id);
                    await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, objectId, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task AddCommentAsync(long objectId, string content, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(content);

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO comments (guid, object_id, content, created_at, updated_at)
                VALUES ($guid, $objId, $content, $now, $now);
                """;
            cmd.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
            cmd.Parameters.AddWithValue("$objId", objectId);
            cmd.Parameters.AddWithValue("$content", content.Trim());
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

            await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, objectId, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<TemplateDto>> GetTemplatesAsync(CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var fieldsByTpl = new Dictionary<long, List<long>>();
        var specsByTpl = new Dictionary<long, List<TemplateFieldSpec>>();
        await using (var tfCmd = conn.CreateCommand())
        {
            tfCmd.CommandText = "SELECT template_id, field_id, default_value_json, hint_text FROM template_fields ORDER BY sort_order ASC, field_id ASC;";
            await using var reader = await tfCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long tid = reader.GetInt64(0);
                long fid = reader.GetInt64(1);
                string? defJson = reader.IsDBNull(2) ? null : reader.GetString(2);
                string? hint = reader.IsDBNull(3) ? null : reader.GetString(3);

                if (!fieldsByTpl.TryGetValue(tid, out var list))
                {
                    list = new List<long>();
                    fieldsByTpl[tid] = list;
                }
                list.Add(fid);

                if (!specsByTpl.TryGetValue(tid, out var specList))
                {
                    specList = new List<TemplateFieldSpec>();
                    specsByTpl[tid] = specList;
                }
                specList.Add(new TemplateFieldSpec(fid, DeserializeTemplateFieldDefault(defJson), hint));
            }
        }

        var templates = new List<TemplateDto>();
        await using (var tplCmd = conn.CreateCommand())
        {
            tplCmd.CommandText = "SELECT id, guid, name, description FROM templates ORDER BY id ASC;";
            await using var reader = await tplCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long id = reader.GetInt64(0);
                templates.Add(new TemplateDto(
                    id,
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    fieldsByTpl.TryGetValue(id, out var fids) ? fids : Array.Empty<long>(),
                    specsByTpl.TryGetValue(id, out var specs) ? specs : Array.Empty<TemplateFieldSpec>()));
            }
        }

        return templates;
    }

    public Task<long> SaveAsTemplateAsync(
        string name,
        IReadOnlyList<long> fieldIds,
        string description = "",
        CancellationToken cancellationToken = default)
        => SaveAsTemplateAsync(name, fieldIds.Distinct().Select(id => new TemplateFieldSpec(id)).ToList(), description, cancellationToken);

    public async Task<long> SaveAsTemplateAsync(
        string name,
        IReadOnlyList<TemplateFieldSpec> fieldSpecs,
        string description = "",
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        long templateId = 0;

        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await using (var tplCmd = conn.CreateCommand())
            {
                tplCmd.Transaction = tx;
                tplCmd.CommandText = """
                    INSERT INTO templates (guid, name, description, created_at, updated_at)
                    VALUES ($guid, $name, $desc, $now, $now);
                    SELECT last_insert_rowid();
                    """;
                tplCmd.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
                tplCmd.Parameters.AddWithValue("$name", name.Trim());
                tplCmd.Parameters.AddWithValue("$desc", description ?? string.Empty);
                tplCmd.Parameters.AddWithValue("$now", now);
                templateId = (long)(await tplCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L);
            }

            int order = 0;
            foreach (TemplateFieldSpec spec in fieldSpecs.DistinctBy(s => s.FieldId))
            {
                string? defJson = spec.DefaultValue is null ? null : SerializeTemplateFieldDefault(spec.DefaultValue);
                await using var tfCmd = conn.CreateCommand();
                tfCmd.Transaction = tx;
                tfCmd.CommandText = """
                    INSERT INTO template_fields (template_id, field_id, sort_order, default_value_json, hint_text)
                    VALUES ($tid, $fid, $order, $defJson, $hint);
                    """;
                tfCmd.Parameters.AddWithValue("$tid", templateId);
                tfCmd.Parameters.AddWithValue("$fid", spec.FieldId);
                tfCmd.Parameters.AddWithValue("$order", order++);
                tfCmd.Parameters.AddWithValue("$defJson", (object?)defJson ?? DBNull.Value);
                tfCmd.Parameters.AddWithValue("$hint", (object?)spec.HintText ?? DBNull.Value);
                await tfCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);

        return templateId;
    }

    public async Task ApplyTemplateToObjectAsync(long templateId, long objectId, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            var specs = new List<(long FieldId, TemplateFieldDefaultDto? DefaultValue)>();
            await using (var tfCmd = conn.CreateCommand())
            {
                tfCmd.Transaction = tx;
                tfCmd.CommandText = "SELECT field_id, default_value_json FROM template_fields WHERE template_id = $tid ORDER BY sort_order ASC;";
                tfCmd.Parameters.AddWithValue("$tid", templateId);
                await using var reader = await tfCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    specs.Add((
                        reader.GetInt64(0),
                        reader.IsDBNull(1) ? null : DeserializeTemplateFieldDefault(reader.GetString(1))));
                }
            }

            var existingNonEmpty = new HashSet<long>();
            await using (var valCmd = conn.CreateCommand())
            {
                valCmd.Transaction = tx;
                valCmd.CommandText = """
                    SELECT field_id
                    FROM field_values
                    WHERE object_id = $objId
                      AND (
                           NULLIF(TRIM(COALESCE(text_value, '')), '') IS NOT NULL
                        OR NULLIF(TRIM(COALESCE(raw_text, '')), '') IS NOT NULL
                        OR number_value IS NOT NULL
                        OR number_max_value IS NOT NULL
                        OR NULLIF(TRIM(COALESCE(unit_text, '')), '') IS NOT NULL
                        OR bool_value IS NOT NULL
                        OR NULLIF(TRIM(COALESCE(date_value, '')), '') IS NOT NULL
                        OR choice_id IS NOT NULL
                        OR EXISTS (
                            SELECT 1 FROM field_value_choices fvc
                            WHERE fvc.object_id = field_values.object_id AND fvc.field_id = field_values.field_id
                        )
                      );
                    """;
                valCmd.Parameters.AddWithValue("$objId", objectId);
                await using var vr = await valCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await vr.ReadAsync(ct).ConfigureAwait(false))
                {
                    existingNonEmpty.Add(vr.GetInt64(0));
                }
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            bool wroteDefaults = false;
            foreach ((long fid, TemplateFieldDefaultDto? defVal) in specs)
            {
                if (existingNonEmpty.Contains(fid) || defVal is null || IsEmptyTemplateDefault(defVal))
                {
                    await using var insCmd = conn.CreateCommand();
                    insCmd.Transaction = tx;
                    insCmd.CommandText = """
                        INSERT OR IGNORE INTO field_values (object_id, field_id, updated_at)
                        VALUES ($objId, $fid, $now);
                        """;
                    insCmd.Parameters.AddWithValue("$objId", objectId);
                    insCmd.Parameters.AddWithValue("$fid", fid);
                    insCmd.Parameters.AddWithValue("$now", now);
                    await insCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    continue;
                }

                long? validChoiceId = null;
                if (defVal.ChoiceId is long cid)
                {
                    await using var cCmd = conn.CreateCommand();
                    cCmd.Transaction = tx;
                    cCmd.CommandText = "SELECT COUNT(1) FROM field_choices WHERE id = $cid AND field_id = $fid;";
                    cCmd.Parameters.AddWithValue("$cid", cid);
                    cCmd.Parameters.AddWithValue("$fid", fid);
                    if ((long)(await cCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) ?? 0L) > 0)
                    {
                        validChoiceId = cid;
                    }
                }

                List<long>? validMultiIds = null;
                if (defVal.MultiChoiceIds is { Count: > 0 } mcIds)
                {
                    validMultiIds = new List<long>();
                    await using var mcCmd = conn.CreateCommand();
                    mcCmd.Transaction = tx;
                    mcCmd.CommandText = "SELECT id FROM field_choices WHERE field_id = $fid AND id IN (SELECT value FROM json_each($ids));";
                    mcCmd.Parameters.AddWithValue("$fid", fid);
                    mcCmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(mcIds.Distinct()));
                    await using var mr = await mcCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await mr.ReadAsync(ct).ConfigureAwait(false))
                    {
                        validMultiIds.Add(mr.GetInt64(0));
                    }
                }

                var input = new FieldValueSaveInput(
                    fid,
                    TextValue: defVal.TextValue,
                    RawText: defVal.RawText,
                    NumberValue: defVal.NumberValue,
                    UnitText: defVal.UnitText,
                    BoolValue: defVal.BoolValue,
                    DateValue: defVal.DateValue,
                    ChoiceId: validChoiceId,
                    MultiChoiceIds: validMultiIds,
                    NumberMaxValue: defVal.NumberMaxValue);
                await UpsertFieldValueAsync(conn, tx, objectId, input, now, ct).ConfigureAwait(false);
                wroteDefaults = true;
            }

            if (wroteDefaults)
            {
                await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, objectId, ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> GetDistinctUnitsAsync(CancellationToken cancellationToken = default)
    {
        var units = new List<string>();
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT unit_text
            FROM field_values
            WHERE unit_text IS NOT NULL AND trim(unit_text) != ''
            ORDER BY unit_text ASC;
            """;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            units.Add(reader.GetString(0));
        }

        return units;
    }

    public async Task<(bool HasMultipleValues, string CommonSummary)> InspectBatchSummaryAsync(
        IReadOnlyList<long> objectIds,
        CancellationToken cancellationToken = default)
    {
        if (objectIds.Count == 0)
        {
            return (false, string.Empty);
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (long id in objectIds)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT summary FROM objects WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            string summary = (string?)await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? string.Empty;
            distinct.Add(summary);
            if (distinct.Count > 1)
            {
                return (true, string.Empty);
            }
        }

        return (false, distinct.FirstOrDefault() ?? string.Empty);
    }

    public async Task BatchUpdateSummaryAsync(
        IReadOnlyList<long> objectIds,
        string summary,
        CancellationToken cancellationToken = default)
    {
        if (objectIds.Count == 0)
        {
            return;
        }

        await _writeQueue.EnqueueDetailOnlyAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (long id in objectIds)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE objects SET summary = $summary, updated_at = $now WHERE id = $id;";
                cmd.Parameters.AddWithValue("$summary", summary ?? string.Empty);
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$id", id);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
    }

    public static bool TryParseScientificNumber(string? rawText, out double numberValue)
        => StrictNumericParser.TryParseDouble(rawText, out numberValue);

    internal static async Task UpsertFieldValueAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long objectId,
        FieldValueSaveInput input,
        long now,
        CancellationToken ct)
    {
        double? resolvedNumber = input.NumberValue;
        if (resolvedNumber is null && TryParseScientificNumber(input.RawText, out double parsed))
        {
            resolvedNumber = parsed;
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO field_values (object_id, field_id, text_value, raw_text, number_value, number_max_value, unit_text, bool_value, date_value, choice_id, updated_at)
                VALUES ($objId, $fid, $text, $raw, $num, $numMax, $unit, $bool, $date, $choice, $now)
                ON CONFLICT(object_id, field_id) DO UPDATE SET
                    text_value = excluded.text_value,
                    raw_text = excluded.raw_text,
                    number_value = excluded.number_value,
                    number_max_value = excluded.number_max_value,
                    unit_text = excluded.unit_text,
                    bool_value = excluded.bool_value,
                    date_value = excluded.date_value,
                    choice_id = excluded.choice_id,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$objId", objectId);
            cmd.Parameters.AddWithValue("$fid", input.FieldId);
            cmd.Parameters.AddWithValue("$text", (object?)input.TextValue ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$raw", (object?)input.RawText ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$num", (object?)resolvedNumber ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$numMax", (object?)input.NumberMaxValue ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$unit", (object?)input.UnitText ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$bool", input.BoolValue is bool b ? (b ? 1 : 0) : DBNull.Value);
            cmd.Parameters.AddWithValue("$date", (object?)input.DateValue ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$choice", (object?)input.ChoiceId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (input.MultiChoiceIds is not null)
        {
            await using (var delMc = conn.CreateCommand())
            {
                delMc.Transaction = tx;
                delMc.CommandText = "DELETE FROM field_value_choices WHERE object_id = $objId AND field_id = $fid;";
                delMc.Parameters.AddWithValue("$objId", objectId);
                delMc.Parameters.AddWithValue("$fid", input.FieldId);
                await delMc.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            foreach (long cid in input.MultiChoiceIds.Distinct())
            {
                await using var insMc = conn.CreateCommand();
                insMc.Transaction = tx;
                insMc.CommandText = """
                    INSERT INTO field_value_choices (object_id, field_id, choice_id)
                    VALUES ($objId, $fid, $cid);
                    """;
                insMc.Parameters.AddWithValue("$objId", objectId);
                insMc.Parameters.AddWithValue("$fid", input.FieldId);
                insMc.Parameters.AddWithValue("$cid", cid);
                await insMc.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        if (input.ObjectRefTargetIds is not null)
        {
            long[] distinctTargets = input.ObjectRefTargetIds.Where(id => id != objectId).Distinct().ToArray();

            if (distinctTargets.Length > 0)
            {
                string? cfgJson = null;
                await using (var cfgCmd = conn.CreateCommand())
                {
                    cfgCmd.Transaction = tx;
                    cfgCmd.CommandText = "SELECT format_config_json FROM field_definitions WHERE id = $fid;";
                    cfgCmd.Parameters.AddWithValue("$fid", input.FieldId);
                    cfgJson = await cfgCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
                }

                ObjectRefFieldConfig cfg = ParseObjectRefConfig(cfgJson);
                if (!cfg.AllowMultiple && distinctTargets.Length > 1)
                {
                    distinctTargets = [distinctTargets[0]];
                }

                if (cfg.AllowedKinds is { Count: > 0 })
                {
                    HashSet<ObjectKind> allowed = cfg.AllowedKinds.ToHashSet();
                    await using var kindCmd = conn.CreateCommand();
                    kindCmd.Transaction = tx;
                    kindCmd.CommandText = "SELECT id, kind FROM objects WHERE id IN (SELECT value FROM json_each($ids));";
                    kindCmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(distinctTargets));
                    await using var kr = await kindCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                    while (await kr.ReadAsync(ct).ConfigureAwait(false))
                    {
                        ObjectKind targetKind = ObjectKindHelper.Parse(kr.GetString(1));
                        if (!allowed.Contains(targetKind))
                        {
                            throw new InvalidOperationException(
                                $"这个属性不能选择“{ObjectKindHelper.ToDisplayLabel(targetKind)}”记录。");
                        }
                    }
                }
            }

            await using (var delRefs = conn.CreateCommand())
            {
                delRefs.Transaction = tx;
                delRefs.CommandText = "DELETE FROM object_field_refs WHERE object_id = $objId AND field_id = $fid;";
                delRefs.Parameters.AddWithValue("$objId", objectId);
                delRefs.Parameters.AddWithValue("$fid", input.FieldId);
                await delRefs.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            for (int order = 0; order < distinctTargets.Length; order++)
            {
                await using var insRef = conn.CreateCommand();
                insRef.Transaction = tx;
                insRef.CommandText = """
                    INSERT INTO object_field_refs (object_id, field_id, target_object_id, sort_order)
                    VALUES ($objId, $fid, $targetId, $order);
                    """;
                insRef.Parameters.AddWithValue("$objId", objectId);
                insRef.Parameters.AddWithValue("$fid", input.FieldId);
                insRef.Parameters.AddWithValue("$targetId", distinctTargets[order]);
                insRef.Parameters.AddWithValue("$order", order);
                await insRef.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task<Dictionary<(long ObjId, long FieldId), List<ObjectRefTargetDto>>> LoadObjectRefTargetsMapAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        IReadOnlyList<long> objectIds,
        CancellationToken ct, IReadOnlyList<long>? fieldIds = null)
    {
        var map = new Dictionary<(long ObjId, long FieldId), List<ObjectRefTargetDto>>();
        if (objectIds.Count == 0)
        {
            return map;
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT ofr.object_id, ofr.field_id, o.id, o.guid, o.kind,
                   COALESCE(f.name, e.title, '#' || CAST(o.id AS TEXT)) AS display_name,
                   COALESCE(f.display_path, e.code, '') AS sub_text,
                   o.record_status
            FROM object_field_refs ofr
            INNER JOIN objects o ON o.id = ofr.target_object_id
            LEFT JOIN files f ON f.object_id = o.id
            LEFT JOIN entities e ON e.object_id = o.id
            WHERE ofr.object_id IN (SELECT value FROM json_each($ids))
              AND ($visible IS NULL OR ofr.field_id IN (SELECT value FROM json_each($visible)))
            ORDER BY ofr.object_id ASC, ofr.field_id ASC, ofr.sort_order ASC, ofr.target_object_id ASC;
            """;
        cmd.Parameters.AddWithValue("$visible", fieldIds is { Count: > 0 } ? JsonSerializer.Serialize(fieldIds) : DBNull.Value);
        cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(objectIds));

        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = (r.GetInt64(0), r.GetInt64(1));
            if (!map.TryGetValue(key, out var list))
            {
                list = new List<ObjectRefTargetDto>();
                map[key] = list;
            }

            RecordStatus status = r.GetString(7) switch
            {
                "archived" => RecordStatus.Archived,
                "trashed" => RecordStatus.Trashed,
                _ => RecordStatus.Active
            };

            list.Add(new ObjectRefTargetDto(
                r.GetInt64(2),
                r.GetString(3),
                ObjectKindHelper.Parse(r.GetString(4)),
                r.GetString(5),
                r.GetString(6),
                status));
        }

        return map;
    }

    public async Task<IReadOnlyList<ReverseReferenceView>> GetReverseReferencesAsync(
        long targetObjectId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await QueryReverseReferencesAsync(conn, targetObjectId, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<IReadOnlyList<ReverseReferenceView>> QueryReverseReferencesAsync(
        SqliteConnection conn,
        long targetObjectId,
        CancellationToken ct)
    {
        var results = new List<ReverseReferenceView>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT src.id, src.guid, src.kind,
                   COALESCE(f.name, e.title, '#' || CAST(src.id AS TEXT)) AS src_name,
                   COALESCE(f.display_path, e.code, '') AS src_sub,
                   src.record_status,
                   fd.id,
                   fd.name
            FROM object_field_refs ofr
            INNER JOIN objects src ON src.id = ofr.object_id
            INNER JOIN field_definitions fd ON fd.id = ofr.field_id
            LEFT JOIN files f ON f.object_id = src.id
            LEFT JOIN entities e ON e.object_id = src.id
            WHERE ofr.target_object_id = $targetId
            ORDER BY fd.sort_order ASC, fd.id ASC, src_name ASC, src.id ASC;
            """;
        cmd.Parameters.AddWithValue("$targetId", targetObjectId);

        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            RecordStatus status = r.GetString(5) switch
            {
                "archived" => RecordStatus.Archived,
                "trashed" => RecordStatus.Trashed,
                _ => RecordStatus.Active
            };

            results.Add(new ReverseReferenceView(
                r.GetInt64(0),
                r.GetString(1),
                ObjectKindHelper.Parse(r.GetString(2)),
                r.GetString(3),
                r.GetString(4),
                status,
                r.GetInt64(6),
                r.GetString(7)));
        }

        return results;
    }

    private static FieldValueSaveInput ParseRangeCellInput(FieldDefinitionDto field, string trimmed, string? existingUnit)
    {
        int sepIdx = trimmed.IndexOf('~');
        if (sepIdx < 0)
        {
            throw new InvalidOperationException($"属性“{field.Name}”为数值范围类型，请按“下限 ~ 上限 [单位]”填写（例如 10 ~ 50 °C）。");
        }

        string minPart = trimmed[..sepIdx].Trim();
        string rest = trimmed[(sepIdx + 1)..].Trim();
        int unitSpace = rest.IndexOfAny(new[] { ' ', '\t' });
        string maxPart = unitSpace > 0 ? rest[..unitSpace].Trim() : rest;
        string? unitPart = unitSpace > 0 ? rest[(unitSpace + 1)..].Trim() : null;

        if (!StrictNumericParser.TryParseDouble(minPart, out double minVal) ||
            !StrictNumericParser.TryParseDouble(maxPart, out double maxVal))
        {
            throw new InvalidOperationException($"属性“{field.Name}”数值范围格式无效，仅允许数字或科学计数法。");
        }

        if (maxVal < minVal)
        {
            throw new InvalidOperationException($"属性“{field.Name}”范围上限须大于或等于下限。");
        }

        return new FieldValueSaveInput(
            field.Id,
            RawText: $"{minPart} ~ {maxPart}",
            NumberValue: minVal,
            NumberMaxValue: maxVal,
            UnitText: string.IsNullOrEmpty(unitPart) ? existingUnit : unitPart);
    }

    private static string? SerializeTemplateFieldDefault(TemplateFieldDefaultDto def)
        => IsEmptyTemplateDefault(def) ? null : JsonSerializer.Serialize(def);

    private static TemplateFieldDefaultDto? DeserializeTemplateFieldDefault(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }
        try
        {
            TemplateFieldDefaultDto? parsed = JsonSerializer.Deserialize<TemplateFieldDefaultDto>(json);
            return parsed is not null && !IsEmptyTemplateDefault(parsed) ? parsed : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsEmptyTemplateDefault(TemplateFieldDefaultDto def) =>
        string.IsNullOrWhiteSpace(def.TextValue) &&
        string.IsNullOrWhiteSpace(def.RawText) &&
        def.NumberValue is null &&
        def.NumberMaxValue is null &&
        string.IsNullOrWhiteSpace(def.UnitText) &&
        def.BoolValue is null &&
        string.IsNullOrWhiteSpace(def.DateValue) &&
        def.ChoiceId is null &&
        (def.MultiChoiceIds is null || def.MultiChoiceIds.Count == 0);

    private static string ToSqlDataType(FieldDataType type) => type switch
    {
        FieldDataType.Text => "text",
        FieldDataType.Number => "number",
        FieldDataType.NumberWithUnit => "number_with_unit",
        FieldDataType.NumberRange => "number_range",
        FieldDataType.Date => "date",
        FieldDataType.DateTime => "datetime",
        FieldDataType.Boolean => "boolean",
        FieldDataType.SingleSelect => "single_select",
        FieldDataType.MultiSelect => "multi_select",
        FieldDataType.Url => "url",
        FieldDataType.ObjectRef => "object_ref",
        _ => "text"
    };

    private static FieldDataType ParseDataType(string raw) => raw switch
    {
        "number" => FieldDataType.Number,
        "number_with_unit" => FieldDataType.NumberWithUnit,
        "number_range" => FieldDataType.NumberRange,
        "date" => FieldDataType.Date,
        "datetime" => FieldDataType.DateTime,
        "boolean" => FieldDataType.Boolean,
        "single_select" => FieldDataType.SingleSelect,
        "multi_select" => FieldDataType.MultiSelect,
        "url" => FieldDataType.Url,
        "object_ref" => FieldDataType.ObjectRef,
        _ => FieldDataType.Text
    };
}
