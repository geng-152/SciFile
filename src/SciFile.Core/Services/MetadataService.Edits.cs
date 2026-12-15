using Microsoft.Data.Sqlite;
using SciFile.Core.Domain;
using SciFile.Core.Search;

namespace SciFile.Core.Services;

public sealed record MetadataChange(ObjectMetadataSnapshot Before, ObjectMetadataSnapshot After, long UpdatedAt)
{
    public bool Changed => !ReferenceEquals(Before, After);
}

public sealed class MetadataConflictException(ObjectMetadataSnapshot current, bool summary, long[] fields)
    : InvalidOperationException("这条记录已有其他修改，请核对后再保存。")
{
    public ObjectMetadataSnapshot Current { get; } = current;
    public bool SummaryChanged { get; } = summary;
    public IReadOnlyList<long> FieldIds { get; } = fields;
}

public sealed partial class MetadataService
{
    private async Task ChangeObjectAsync(long id, Action<MetadataChange>? onCommitted,
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask> action, CancellationToken cancellationToken)
    {
        if (onCommitted is null)
        {
            await _writeQueue.EnqueueHighAsync(action, cancellationToken).ConfigureAwait(false);
            return;
        }

        MetadataChange? change = null;
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            async Task<ObjectMetadataSnapshot> Read() =>
                (await SessionUndoService.ReadAsync(conn, tx, [id], ct).ConfigureAwait(false)).SingleOrDefault()
                ?? throw new InvalidOperationException("这条记录已不存在。");
            var before = await Read().ConfigureAwait(false);
            await action(conn, tx, ct).ConfigureAwait(false);
            change = new(before, await Read().ConfigureAwait(false), DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }, cancellationToken).ConfigureAwait(false);
        onCommitted(change!);
    }

    public async Task<IReadOnlyDictionary<long, ObjectMetadataSnapshot>> ReadEditBasesAsync(
        IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(ct).ConfigureAwait(false);
        using var tx = conn.BeginTransaction(deferred: true);
        return (await SessionUndoService.ReadAsync(conn, tx, ids, ct).ConfigureAwait(false)).ToDictionary(s => s.ObjectId);
    }

    // Multi-select is a set. Object references retain their presentation order.
    public static bool SameValue(FieldValueSaveInput? a, FieldValueSaveInput? b)
    {
        if (a is null || b is null) return a == b;
        return a with { MultiChoiceIds = null, ObjectRefTargetIds = null } ==
               b with { MultiChoiceIds = null, ObjectRefTargetIds = null } &&
               (a.MultiChoiceIds ?? []).Order().SequenceEqual((b.MultiChoiceIds ?? []).Order()) &&
               (a.ObjectRefTargetIds ?? []).SequenceEqual(b.ObjectRefTargetIds ?? []);
    }

    private static FieldValueSaveInput Normalize(FieldValueSaveInput value) =>
        value.NumberValue is null && TryParseScientificNumber(value.RawText, out double n)
            ? value with { NumberValue = n } : value;

    private static void CheckEdit(ObjectMetadataSnapshot expected, ObjectMetadataSnapshot current,
        string? summary, IReadOnlyList<FieldValueSaveInput> inputs)
    {
        if (current.ObjectId != expected.ObjectId || current.Guid != expected.Guid)
            throw new InvalidOperationException("记录身份已改变，请重新打开记录。");

        bool conflict = summary is not null && summary != current.Summary && current.Summary != expected.Summary;
        var fields = inputs.Where(v =>
        {
            var saved = current.Field(v.FieldId);
            return !SameValue(saved, expected.Field(v.FieldId)) && !SameValue(saved, Normalize(v));
        }).Select(v => v.FieldId).ToArray();
        if (conflict || fields.Length != 0) throw new MetadataConflictException(current, conflict, fields);
    }

    // Null summary means untouched, while an empty string explicitly clears the note.
    public async Task<MetadataChange> SaveEditAsync(ObjectMetadataSnapshot expected,
        string? summary, IReadOnlyList<FieldValueSaveInput> fields, CancellationToken cancellationToken = default)
    {
        MetadataChange? change = null;
        long id = expected.ObjectId;
        await _writeQueue.EnqueueDetailOnlyAsync(async (conn, tx, ct) =>
        {
            var before = (await SessionUndoService.ReadAsync(conn, tx, [id], ct).ConfigureAwait(false)).SingleOrDefault()
                ?? throw new InvalidOperationException("记录已不存在。");
            CheckEdit(expected, before, summary, fields);
            var writes = fields.Select(Normalize).Where(v => !SameValue(before.Field(v.FieldId), v)).ToArray();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if ((summary is null || summary == before.Summary) && writes.Length == 0)
            {
                change = new(before, before, now);
                return;
            }

            await using var command = conn.CreateCommand();
            command.Transaction = tx;
            command.CommandText = """
                UPDATE objects SET summary = COALESCE($summary, summary), updated_at = $now
                WHERE id = $id AND guid = $guid AND record_status != 'trashed';
                """;
            command.Parameters.AddWithValue("$id", id);
            command.Parameters.AddWithValue("$guid", expected.Guid);
            command.Parameters.AddWithValue("$summary", (object?)summary ?? DBNull.Value);
            command.Parameters.AddWithValue("$now", now);
            if (await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false) != 1)
                throw new InvalidOperationException("记录已不可编辑。");
            foreach (var field in writes)
                await UpsertFieldValueAsync(conn, tx, id, field, now, ct).ConfigureAwait(false);
            await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, id, ct).ConfigureAwait(false);
            var after = (await SessionUndoService.ReadAsync(conn, tx, [id], ct).ConfigureAwait(false)).Single();
            change = new(before, after, now);
        }, cancellationToken).ConfigureAwait(false);
        return change!;
    }
}
