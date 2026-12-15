using Microsoft.Data.Sqlite;
using SciFile.Core.Domain;
using SciFile.Core.Scanning;

namespace SciFile.Core.Services;

public sealed partial class FileLifecycleService
{
    private const string ReviewAgain = "文件已变化、无法读取或已处理。请刷新后重新核对。";

    public async Task ResolveIdentityChangedAsOriginalAsync(long objectId, CancellationToken cancellationToken = default,
        long? expectedRevision = null)
    {
        var result = await ResolveReplacementsAsync([(objectId, expectedRevision)], false, cancellationToken).ConfigureAwait(false);
        if (result.Count != 1) throw new InvalidOperationException(ReviewAgain);
    }

    public async Task<int> ResolveIdentityChangedAsOriginalBatchAsync(IReadOnlyCollection<long> objectIds,
        CancellationToken cancellationToken = default, IReadOnlyDictionary<long, long>? expectedRevisions = null)
    {
        var choices = objectIds.Distinct().Select(id => (id, (long?)expectedRevisions?.GetValueOrDefault(id))).ToArray();
        return (await ResolveReplacementsAsync(choices, false, cancellationToken).ConfigureAwait(false)).Count;
    }

    public async Task<string?> ResolveIdentityChangedAsNewFileAsync(long objectId, CancellationToken cancellationToken = default,
        long? expectedRevision = null)
    {
        var result = await ResolveReplacementsAsync([(objectId, expectedRevision)], true, cancellationToken).ConfigureAwait(false);
        return result.Count == 1 ? result[0] : throw new InvalidOperationException(ReviewAgain);
    }

    private async Task<List<string>> ResolveReplacementsAsync((long Id, long? Revision)[] choices,
        bool split, CancellationToken cancellationToken)
    {
        var resolved = new List<string>();
        foreach (var batch in choices.Chunk(250))
        {
            await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
            {
                await ReplacementObservation.EnsureAsync(conn, tx, ct).ConfigureAwait(false);
                foreach (var (id, revision) in batch)
                {
                    ct.ThrowIfCancellationRequested();
                    if (await TryResolveAsync(conn, tx, id, revision, split, ct).ConfigureAwait(false) is { } path)
                        resolved.Add(path);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        return resolved;
    }

    private async Task<string?> TryResolveAsync(SqliteConnection conn, SqliteTransaction tx,
        long id, long? revision, bool split, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT f.display_path, f.size_bytes, f.mtime_utc_ticks, r.identity
            FROM files f JOIN objects o ON o.id = f.object_id
            JOIN temp.observed_replacements r ON r.object_id = f.object_id AND r.revision = f.revision
            WHERE f.object_id = $id AND f.identity_changed = 1 AND f.path_key IS NOT NULL
              AND f.file_status IN ('accessible', 'changed') AND o.record_status != 'trashed'
              AND ($seen IS NULL OR f.revision = $seen);
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$seen", (object?)revision ?? DBNull.Value);
        string path, identity;
        long size, ticks;
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            if (!await reader.ReadAsync(ct).ConfigureAwait(false) || reader.IsDBNull(1) || reader.IsDBNull(2)) return null;
            path = reader.GetString(0);
            size = reader.GetInt64(1);
            ticks = reader.GetInt64(2);
            identity = reader.GetString(3);
        }

        string? failure = null;
        using var handle = OpenForReview();
        if (handle is not null)
        {
            var current = FileIdentity.ReadMetadata(handle);
            if (current.Identity != identity || current.Length != size || current.LastWrite.Ticks != ticks)
                failure = "changed";
            else
            {
                cmd.CommandText = split
                    ? """
                      UPDATE files SET path_key = NULL, identity_changed = 0, file_status = 'missing', revision = revision + 1
                      WHERE object_id = $id;
                      """
                    : """
                      UPDATE files SET file_identity = $identity, identity_changed = 0, file_status = 'accessible'
                      WHERE object_id = $id;
                      """;
                cmd.Parameters.AddWithValue("$identity", identity);
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                cmd.CommandText = "DELETE FROM temp.observed_replacements WHERE object_id = $id;";
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                return path;
            }
        }
        cmd.CommandText = "UPDATE files SET file_status = $status WHERE object_id = $id;";
        cmd.Parameters.AddWithValue("$status", failure);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return null;

        Microsoft.Win32.SafeHandles.SafeFileHandle? OpenForReview()
        {
            try
            {
                _layout?.RequireResearchFile(path);
                return File.OpenHandle(PathNormalizer.ToLongPath(path), FileMode.Open, FileAccess.Read, FileShare.Read);
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { failure = "missing"; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                failure = "read_failed";
            }
            return null;
        }
    }
}
