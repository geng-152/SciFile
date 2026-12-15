using Microsoft.Data.Sqlite;
using SciFile.Core.Data;
using SciFile.Core.Domain;

namespace SciFile.Core.Services;

/// <summary>
/// 文件间普通双向链接服务：强制 object_a_id &lt; object_b_id 防重复与自连，并按端点分别记录已核对的对方 revision。
/// </summary>
public sealed class FileLinkService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteWriteQueue _writeQueue;

    public FileLinkService(SqliteConnectionFactory connectionFactory, SqliteWriteQueue writeQueue)
    {
        _connectionFactory = connectionFactory;
        _writeQueue = writeQueue;
    }

    public Task AddFileLinkAsync(long objectId1, long objectId2, string note = "",
        CancellationToken cancellationToken = default) =>
        AddFileLinksAsync(objectId1, [objectId2], note, cancellationToken);

    public async Task<int> AddFileLinksAsync(long objectId, IReadOnlyList<long> peers, string note = "",
        CancellationToken cancellationToken = default)
    {
        long[] targets = peers.Distinct().ToArray();
        if (targets.Contains(objectId)) throw new InvalidOperationException("不能把文件与它自己关联。");
        if (targets.Length == 0) return 0;

        int added = 0;
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            added = await InsertLinksAsync(conn, tx, objectId, targets, note, ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
        return added;
    }

    public async Task<int> AddDroppedRelationsAsync(
        IReadOnlyList<RelationEndpoint> sources,
        RelationEndpoint target,
        RelationDropKind kind,
        CancellationToken cancellationToken = default)
    {
        RelationEndpoint[] peers = sources.Where(source => source.ObjectId != target.ObjectId).Distinct().ToArray();
        if (peers.Length == 0) return 0;

        int added = 0;
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var validate = conn.CreateCommand();
            validate.Transaction = tx;
            validate.CommandText = """
                SELECT 1 FROM objects o
                LEFT JOIN files f ON f.object_id = o.id
                WHERE o.id = $id AND o.guid = $guid AND o.record_status != 'trashed'
                  AND (o.kind != 'file' OR (f.object_id IS NOT NULL AND f.file_status != 'detached'));
                """;
            var id = validate.Parameters.Add("$id", SqliteType.Integer);
            var guid = validate.Parameters.Add("$guid", SqliteType.Text);
            foreach (var endpoint in peers.Prepend(target))
            {
                id.Value = endpoint.ObjectId;
                guid.Value = endpoint.Guid;
                if (await validate.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
                    throw new InvalidOperationException("有参与记录已失效或已移入回收站，本次未建立关系。");
            }

            if (kind == RelationDropKind.Ordinary)
            {
                added = await InsertLinksAsync(conn, tx, target.ObjectId, peers.Select(peer => peer.ObjectId),
                    string.Empty, ct).ConfigureAwait(false);
                return;
            }

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (var peer in peers)
            {
                var (src, dst) = kind switch
                {
                    RelationDropKind.SourceToTarget => (peer.ObjectId, target.ObjectId),
                    RelationDropKind.TargetToSource => (target.ObjectId, peer.ObjectId),
                    _ => throw new ArgumentOutOfRangeException(nameof(kind))
                };
                added += await DerivationService.InsertEdgeAsync(conn, tx, src, dst, now, ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
        return added;
    }

    private static async Task<int> InsertLinksAsync(
        SqliteConnection conn, SqliteTransaction tx, long objectId, IEnumerable<long> targets,
        string note, CancellationToken ct)
    {
            int added = 0;
            long revision = await GetFileRevisionAsync(conn, tx, objectId, ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO file_links (
                    guid, object_a_id, object_b_id, note,
                    a_reviewed_b_revision, b_reviewed_a_revision, created_at
                )
                VALUES ($guid, $a, $b, $note, $revB, $revA, $now)
                ON CONFLICT(object_a_id, object_b_id) DO NOTHING;
                """;
            cmd.Parameters.AddWithValue("$note", note ?? string.Empty);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            SqliteParameter guid = cmd.Parameters.Add("$guid", SqliteType.Text);
            SqliteParameter a = cmd.Parameters.Add("$a", SqliteType.Integer);
            SqliteParameter b = cmd.Parameters.Add("$b", SqliteType.Integer);
            SqliteParameter revA = cmd.Parameters.Add("$revA", SqliteType.Integer);
            SqliteParameter revB = cmd.Parameters.Add("$revB", SqliteType.Integer);

            foreach (long peer in targets)
            {
                long peerRevision = await GetFileRevisionAsync(conn, tx, peer, ct).ConfigureAwait(false);
                bool currentIsA = objectId < peer;
                guid.Value = Guid.CreateVersion7().ToString();
                a.Value = Math.Min(objectId, peer);
                b.Value = Math.Max(objectId, peer);
                revA.Value = currentIsA ? revision : peerRevision;
                revB.Value = currentIsA ? peerRevision : revision;
                added += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        return added;
    }

    public async Task<IReadOnlyList<FileLinkView>> GetLinksForObjectAsync(
        long objectId,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await QueryLinksAsync(conn, objectId, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<FileLinkView>> QueryLinksAsync(
        SqliteConnection conn,
        long objectId,
        CancellationToken cancellationToken)
    {
        var results = new List<FileLinkView>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                fl.id,
                fl.guid,
                CASE WHEN fl.object_a_id = $id THEN fl.object_b_id ELSE fl.object_a_id END AS peer_id,
                o.guid AS peer_guid,
                COALESCE(f.name, e.title, '#' || CAST(o.id AS TEXT)) AS peer_name,
                COALESCE(f.display_path, e.code, '') AS peer_path,
                COALESCE(f.revision, 1) AS peer_revision,
                CASE WHEN fl.object_a_id = $id THEN fl.a_reviewed_b_revision ELSE fl.b_reviewed_a_revision END AS reviewed_revision,
                fl.note
            FROM file_links fl
            INNER JOIN objects o ON o.id = CASE WHEN fl.object_a_id = $id THEN fl.object_b_id ELSE fl.object_a_id END
            LEFT JOIN files f ON f.object_id = o.id
            LEFT JOIN entities e ON e.object_id = o.id
            WHERE (fl.object_a_id = $id OR fl.object_b_id = $id)
              AND o.record_status != 'trashed'
            ORDER BY fl.id ASC;
            """;
        cmd.Parameters.AddWithValue("$id", objectId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new FileLinkView(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetInt64(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetInt64(6),
                reader.GetInt64(7),
                reader.GetString(8)));
        }

        return results;
    }

    /// <summary>
    /// 确认对方文件变更时，仅提交界面实际看到的 seenPeerRevision，防止确认旧变更时误清并发产生的新保存提醒。
    /// </summary>
    public async Task AcknowledgeLinkChangeAsync(
        long linkId,
        long viewerObjectId,
        long seenPeerRevision,
        CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE file_links
                SET a_reviewed_b_revision = CASE
                        WHEN object_a_id = $viewer AND $seen > a_reviewed_b_revision THEN $seen
                        ELSE a_reviewed_b_revision
                    END,
                    b_reviewed_a_revision = CASE
                        WHEN object_b_id = $viewer AND $seen > b_reviewed_a_revision THEN $seen
                        ELSE b_reviewed_a_revision
                    END
                WHERE id = $linkId;
                """;
            cmd.Parameters.AddWithValue("$viewer", viewerObjectId);
            cmd.Parameters.AddWithValue("$seen", seenPeerRevision);
            cmd.Parameters.AddWithValue("$linkId", linkId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task RemoveFileLinkAsync(long linkId, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM file_links WHERE id = $linkId;";
            cmd.Parameters.AddWithValue("$linkId", linkId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<long> GetFileRevisionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long objectId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT revision FROM files WHERE object_id = $id;";
        cmd.Parameters.AddWithValue("$id", objectId);
        object? result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is long rev ? rev : 1L;
    }
}
