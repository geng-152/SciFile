using System.Text.Json;
using Microsoft.Data.Sqlite;
using SciFile.Core.Data;
using SciFile.Core.Domain;
using SciFile.Core.Search;

namespace SciFile.Core.Services;

public sealed record ObjectMetadataSnapshot(
    long ObjectId,
    string Summary,
    IReadOnlyList<FieldValueSaveInput> PreviousFieldValues,
    IReadOnlyList<long> PreviousAttachedFieldIds,
    IReadOnlyList<long> PreviousTagIds,
    string Guid)
{
    public static ObjectMetadataSnapshot FromDetail(ObjectDetailDto detail) =>
        new(detail.ObjectId, detail.Summary, detail.FieldValues.Select(Input).ToArray(),
            detail.FieldValues.Select(v => v.FieldId).ToArray(), detail.Tags.Select(t => t.Id).ToArray(), detail.Guid);

    public static FieldValueSaveInput Input(FieldValueDto v) =>
        new(v.FieldId, v.TextValue, v.RawText, v.NumberValue, v.UnitText, v.BoolValue, v.DateValue,
            v.ChoiceId, v.MultiChoiceIds, v.ObjectRefs?.Select(r => r.ObjectId).ToArray(), v.NumberMaxValue);

    public FieldValueSaveInput? Field(long id) => PreviousFieldValues.FirstOrDefault(v => v.FieldId == id);
}

public sealed record CollectionMembershipDelta(
    long CollectionId,
    IReadOnlyList<long> AddedObjectIds,
    IReadOnlyList<long> RemovedObjectIds);

public sealed record MetadataDelta(long Id, string Guid, string? OldNote, string? NewNote,
    IReadOnlyList<MetadataDelta.FieldChange> Fields, long[] AddedTags, long[] RemovedTags)
{
    public sealed record FieldChange(long Id, FieldValueSaveInput? Before, FieldValueSaveInput? After);

    public static MetadataDelta? From(MetadataChange change)
    {
        var (before, after, _) = change;
        if (before.Guid != after.Guid || before.ObjectId != after.ObjectId)
            throw new ArgumentException("撤销前后记录身份不一致。", nameof(change));
        var fields = before.PreviousAttachedFieldIds.Union(after.PreviousAttachedFieldIds)
            .Select(id => new FieldChange(id, before.Field(id), after.Field(id)))
            .Where(v => !MetadataService.SameValue(v.Before, v.After)).ToArray();
        var added = after.PreviousTagIds.Except(before.PreviousTagIds).ToArray();
        var removed = before.PreviousTagIds.Except(after.PreviousTagIds).ToArray();
        bool note = before.Summary != after.Summary;
        if (!note && fields.Length == 0 && added.Length == 0 && removed.Length == 0) return null;
        return new(before.ObjectId, before.Guid, note ? before.Summary : null, note ? after.Summary : null,
            fields, added, removed);
    }

    internal bool Matches(ObjectMetadataSnapshot current) =>
        Guid == current.Guid && (NewNote is null || current.Summary == NewNote) &&
        Fields.All(v => MetadataService.SameValue(v.After, current.Field(v.Id))) &&
        AddedTags.All(current.PreviousTagIds.Contains) && !RemovedTags.Any(current.PreviousTagIds.Contains);
}

public sealed record SessionUndoEntry(
    string Description,
    IReadOnlyList<MetadataDelta>? Deltas = null,
    CollectionMembershipDelta? CollectionDelta = null,
    bool IsMetadataEdit = true,
    TagMembershipDelta? TagDelta = null);

public sealed record TagMembershipDelta(long TagId, IReadOnlyList<long> AddedObjectIds);

/// <summary>
/// 仅限本次会话的常规元数据与集合撤销栈（覆盖属性、简介、标签与集合/工作区成员增删；不涉及链接、衍生边与文件重定位）。
/// </summary>
public sealed class SessionUndoService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteWriteQueue _writeQueue;
    private readonly Stack<SessionUndoEntry> _undoStack = new();
    private const int MaxUndoDepth = 50;

    public SessionUndoService(SqliteConnectionFactory connectionFactory, SqliteWriteQueue writeQueue)
    {
        _connectionFactory = connectionFactory;
        _writeQueue = writeQueue;
    }

    public bool CanUndo => _undoStack.Count > 0;
    public int Count => _undoStack.Count;
    public string? PeekDescription => _undoStack.TryPeek(out var entry) ? entry.Description : null;

    public void Clear() => _undoStack.Clear();

    public async Task<IReadOnlyList<ObjectMetadataSnapshot>> CaptureMetadataSnapshotsAsync(
        IReadOnlyList<long> objectIds,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var tx = conn.BeginTransaction(deferred: true);
        return await ReadAsync(conn, tx, objectIds, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IReadOnlyList<ObjectMetadataSnapshot>> ReadAsync(
        SqliteConnection conn, SqliteTransaction tx, IReadOnlyList<long> objectIds, CancellationToken cancellationToken)
    {
        long[] ids = objectIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return Array.Empty<ObjectMetadataSnapshot>();
        }

        var guids = new Dictionary<long, string>();
        string idsJson = JsonSerializer.Serialize(ids);

        var summaries = new Dictionary<long, string>();
        await using (var objCmd = conn.CreateCommand())
        {
            objCmd.Transaction = tx;
            objCmd.CommandText = "SELECT id, summary, guid FROM objects WHERE record_status <> 'trashed' AND id IN (SELECT value FROM json_each($ids));";
            objCmd.Parameters.AddWithValue("$ids", idsJson);
            await using var r = await objCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                guids[r.GetInt64(0)] = r.GetString(2);
                summaries[r.GetInt64(0)] = r.GetString(1);
            }
        }

        var attachedByObj = new Dictionary<long, List<long>>();
        var multiChoices = new Dictionary<(long ObjId, long FieldId), List<long>>();
        await using (var mcCmd = conn.CreateCommand())
        {
            mcCmd.Transaction = tx;
            mcCmd.CommandText = """
                SELECT object_id, field_id, choice_id
                FROM field_value_choices
                WHERE object_id IN (SELECT value FROM json_each($ids));
                """;
            mcCmd.Parameters.AddWithValue("$ids", idsJson);
            await using var r = await mcCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var key = (r.GetInt64(0), r.GetInt64(1));
                if (!multiChoices.TryGetValue(key, out var list))
                {
                    list = new List<long>();
                    multiChoices[key] = list;
                }
                list.Add(r.GetInt64(2));
            }
        }

        var objectRefs = new Dictionary<(long ObjId, long FieldId), List<long>>();
        await using (var refCmd = conn.CreateCommand())
        {
            refCmd.Transaction = tx;
            refCmd.CommandText = """
                SELECT object_id, field_id, target_object_id
                FROM object_field_refs
                WHERE object_id IN (SELECT value FROM json_each($ids))
                ORDER BY sort_order ASC, target_object_id ASC;
                """;
            refCmd.Parameters.AddWithValue("$ids", idsJson);
            await using var r = await refCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var key = (r.GetInt64(0), r.GetInt64(1));
                if (!objectRefs.TryGetValue(key, out var list))
                {
                    list = new List<long>();
                    objectRefs[key] = list;
                }
                list.Add(r.GetInt64(2));
            }
        }

        var valuesByObj = new Dictionary<long, List<FieldValueSaveInput>>();
        await using (var fvCmd = conn.CreateCommand())
        {
            fvCmd.Transaction = tx;
            fvCmd.CommandText = """
                SELECT fv.object_id, fv.field_id, fd.data_type,
                       fv.text_value, fv.raw_text, fv.number_value, fv.unit_text, fv.bool_value, fv.date_value, fv.choice_id, fv.number_max_value
                FROM field_values fv
                INNER JOIN field_definitions fd ON fd.id = fv.field_id
                WHERE fv.object_id IN (SELECT value FROM json_each($ids));
                """;
            fvCmd.Parameters.AddWithValue("$ids", idsJson);
            await using var r = await fvCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long oid = r.GetInt64(0);
                long fid = r.GetInt64(1);
                string dataType = r.GetString(2);

                if (!attachedByObj.TryGetValue(oid, out var attList))
                {
                    attList = new List<long>();
                    attachedByObj[oid] = attList;
                }
                attList.Add(fid);

                if (!valuesByObj.TryGetValue(oid, out var vlist))
                {
                    vlist = new List<FieldValueSaveInput>();
                    valuesByObj[oid] = vlist;
                }

                vlist.Add(new FieldValueSaveInput(
                    fid,
                    r.IsDBNull(3) ? null : r.GetString(3),
                    r.IsDBNull(4) ? null : r.GetString(4),
                    r.IsDBNull(5) ? null : r.GetDouble(5),
                    r.IsDBNull(6) ? null : r.GetString(6),
                    r.IsDBNull(7) ? null : r.GetInt64(7) == 1,
                    r.IsDBNull(8) ? null : r.GetString(8),
                    r.IsDBNull(9) ? null : r.GetInt64(9),
                    dataType == "multi_select"
                        ? (multiChoices.TryGetValue((oid, fid), out var mc) ? mc.ToArray() : Array.Empty<long>())
                        : null,
                    dataType == "object_ref"
                        ? (objectRefs.TryGetValue((oid, fid), out var refs) ? refs.ToArray() : Array.Empty<long>())
                          : null,
                    r.IsDBNull(10) ? null : r.GetDouble(10)));
            }
        }

        var tagsByObj = new Dictionary<long, List<long>>();
        await using (var tagCmd = conn.CreateCommand())
        {
            tagCmd.Transaction = tx;
            tagCmd.CommandText = """
                SELECT object_id, tag_id FROM object_tags
                WHERE object_id IN (SELECT value FROM json_each($ids));
                """;
            tagCmd.Parameters.AddWithValue("$ids", idsJson);
            await using var r = await tagCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long oid = r.GetInt64(0);
                if (!tagsByObj.TryGetValue(oid, out var tlist))
                {
                    tlist = new List<long>();
                    tagsByObj[oid] = tlist;
                }
                tlist.Add(r.GetInt64(1));
            }
        }

        return ids
            .Where(summaries.ContainsKey)
            .Select(oid => new ObjectMetadataSnapshot(
                oid,
                summaries[oid],
                valuesByObj.TryGetValue(oid, out var fv) ? fv : Array.Empty<FieldValueSaveInput>(),
                attachedByObj.TryGetValue(oid, out var af) ? af : Array.Empty<long>(),
                tagsByObj.TryGetValue(oid, out var tg) ? tg : Array.Empty<long>(), guids[oid]))
            .ToArray();
    }

    public void Record(string description, params IReadOnlyList<MetadataChange> changes)
    {
        var deltas = changes.Select(MetadataDelta.From).OfType<MetadataDelta>().ToArray();
        if (deltas.Length != 0) PushEntry(new(description, deltas));
    }

    public const int MaxBatchSize = 500;

    public void RecordBatch(BatchCommitReport report, IReadOnlyList<MetadataChange>? changes,
        IReadOnlyList<long> targets, bool summary, IReadOnlyList<BatchFieldEditItem> edits)
    {
        if (report.CommittedCount == 0) return;
        if (report.TotalTargets <= MaxBatchSize && report.CommittedCount == report.TotalTargets &&
            changes?.Count == report.TotalTargets)
        {
            Record($"批量编辑 {report.CommittedCount} 项属性", changes);
            return;
        }

        // Even if a later batch writes the same value again, old overlapping entries are obsolete.
        var committed = targets.Except(report.FailedObjectIds).ToHashSet();
        var fields = edits.Where(e => e.Mode != BatchFieldEditMode.Keep).Select(e => e.FieldId).ToHashSet();
        var kept = _undoStack.Where(e => e.Deltas?.Any(d => committed.Contains(d.Id) &&
            ((summary && d.NewNote is not null) || d.Fields.Any(f => fields.Contains(f.Id)))) != true).Reverse().ToArray();
        _undoStack.Clear();
        foreach (var item in kept) _undoStack.Push(item);
    }

    private sealed class StaleUndoException() : InvalidOperationException(
        "原操作涉及的内容已改变，已跳过这次撤销。其他内容保持不变。");

    private static async Task RestoreAsync(SqliteConnection conn, SqliteTransaction tx,
        MetadataDelta change, long now, CancellationToken ct)
    {
        await using var command = conn.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "UPDATE objects SET summary = COALESCE($note, summary), updated_at = $now WHERE id = $id;";
        command.Parameters.AddWithValue("$id", change.Id);
        command.Parameters.AddWithValue("$note", (object?)change.OldNote ?? DBNull.Value);
        command.Parameters.AddWithValue("$now", now);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        var key = command.Parameters.Add("$key", SqliteType.Integer);
        foreach (var field in change.Fields)
        {
            if (field.Before is { } value)
            {
                await MetadataService.UpsertFieldValueAsync(conn, tx, change.Id, value, now, ct).ConfigureAwait(false);
                continue;
            }
            key.Value = field.Id;
            command.CommandText = """
                DELETE FROM object_field_refs WHERE object_id = $id AND field_id = $key;
                DELETE FROM field_value_choices WHERE object_id = $id AND field_id = $key;
                DELETE FROM field_values WHERE object_id = $id AND field_id = $key;
                """;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        foreach (long tagId in change.AddedTags.Concat(change.RemovedTags))
        {
            key.Value = tagId;
            command.CommandText = change.AddedTags.Contains(tagId)
                ? "DELETE FROM object_tags WHERE object_id = $id AND tag_id = $key;"
                : "INSERT INTO object_tags (object_id, tag_id, created_at) VALUES ($id, $key, $now);";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, change.Id, ct).ConfigureAwait(false);
    }

    public void PushEntry(SessionUndoEntry entry)
    {
        if (_undoStack.Count >= MaxUndoDepth)
        {
            SessionUndoEntry[] kept = _undoStack.Take(MaxUndoDepth - 1).Reverse().ToArray();
            _undoStack.Clear();
            foreach (SessionUndoEntry item in kept)
            {
                _undoStack.Push(item);
            }
        }
        _undoStack.Push(entry);
    }

    public async Task<string?> UndoAsync(CancellationToken cancellationToken = default)
    {
        if (!_undoStack.TryPop(out SessionUndoEntry? entry))
        {
            return null;
        }

        try
        {
            await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

                if (entry.TagDelta is { } tags)
                {
                    await using var remove = conn.CreateCommand();
                    remove.Transaction = tx;
                    remove.CommandText = """
                        DELETE FROM object_tags
                        WHERE tag_id = $tag AND object_id IN (SELECT value FROM json_each($ids))
                        RETURNING object_id;
                        """;
                    remove.Parameters.AddWithValue("$tag", tags.TagId);
                    remove.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(tags.AddedObjectIds));
                    var changed = new List<long>();
                    await using (var rows = await remove.ExecuteReaderAsync(ct).ConfigureAwait(false))
                        while (await rows.ReadAsync(ct).ConfigureAwait(false)) changed.Add(rows.GetInt64(0));
                    if (changed.Count != tags.AddedObjectIds.Distinct().Count()) throw new StaleUndoException();
                    foreach (long id in changed)
                        await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, id, ct).ConfigureAwait(false);
                }

                if (entry.Deltas is { Count: > 0 } deltas)
                {
                    var current = (await ReadAsync(conn, tx, deltas.Select(d => d.Id).ToArray(), ct)
                        .ConfigureAwait(false)).ToDictionary(s => s.ObjectId);
                    if (deltas.Any(d => !current.TryGetValue(d.Id, out var row) || !d.Matches(row)))
                        throw new StaleUndoException();
                    foreach (var deltaItem in deltas)
                        await RestoreAsync(conn, tx, deltaItem, now, ct).ConfigureAwait(false);
                }

                if (entry.CollectionDelta is { } delta)
                {
                    if (delta.AddedObjectIds.Count > 0)
                    {
                        await using var delCol = conn.CreateCommand();
                        delCol.Transaction = tx;
                        delCol.CommandText = """
                            DELETE FROM collection_items
                            WHERE collection_id = $cid
                              AND object_id IN (SELECT value FROM json_each($ids));
                            """;
                        delCol.Parameters.AddWithValue("$cid", delta.CollectionId);
                        delCol.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(delta.AddedObjectIds));
                        if (await delCol.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != delta.AddedObjectIds.Distinct().Count())
                            throw new StaleUndoException();
                    }

                    foreach (long removedId in delta.RemovedObjectIds.Distinct())
                    {
                        await using var addCol = conn.CreateCommand();
                        addCol.Transaction = tx;
                        addCol.CommandText = """
                            INSERT OR IGNORE INTO collection_items (collection_id, object_id, sort_order, added_at)
                            SELECT $cid, o.id, 0, $now
                            FROM collections c
                            INNER JOIN objects o ON o.id = $oid
                            WHERE c.id = $cid;
                            """;
                        addCol.Parameters.AddWithValue("$cid", delta.CollectionId);
                        addCol.Parameters.AddWithValue("$oid", removedId);
                        addCol.Parameters.AddWithValue("$now", now);
                        if (await addCol.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1) throw new StaleUndoException();
                    }
                }
            }, cancellationToken);

            return entry.Description;
        }
        catch (StaleUndoException) { throw; }
        catch (SqliteException ex) when (ex.SqliteErrorCode == 19)
        {
            throw new StaleUndoException();
        }
        catch
        {
            PushEntry(entry);
            throw;
        }
    }
}
