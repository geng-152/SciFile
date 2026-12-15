using Microsoft.Data.Sqlite;
using SciFile.Core.Data;
using SciFile.Core.Domain;

namespace SciFile.Core.Services;

public sealed record DerivationEdgeView(
    long DerivationId,
    string DerivationGuid,
    bool IsUpstream,
    long PeerObjectId,
    string PeerGuid,
    ObjectKind PeerKind,
    string PeerName,
    string PeerSubText,
    RecordStatus PeerRecordStatus,
    long PeerFileRevision,
    long ReviewedSourceRevision,
    long UpdatedAt,
    long SourceFileRevision = 1,
    bool AutoAcknowledged = false,
    bool IsTargetNewerThanSource = false,
    bool SourceIsFile = false,
    bool SourceIsTrashed = false)
{
    public bool IsPeerTrashed => PeerRecordStatus == RecordStatus.Trashed;

    public bool HasUnreviewedSourceChange =>
        IsUpstream
        && PeerKind == ObjectKind.File
        && !IsPeerTrashed
        && PeerFileRevision > ReviewedSourceRevision;

    public bool IsDownstreamPendingReview =>
        !IsUpstream
        && SourceIsFile
        && !SourceIsTrashed
        && !IsPeerTrashed
        && SourceFileRevision > ReviewedSourceRevision;

    public bool IsAutoAcknowledged =>
        AutoAcknowledged &&
        (IsUpstream
            ? PeerKind == ObjectKind.File && !IsPeerTrashed && PeerFileRevision <= ReviewedSourceRevision
            : SourceIsFile && !SourceIsTrashed && !IsPeerTrashed && SourceFileRevision <= ReviewedSourceRevision);

    public bool ShowTargetMaybeRegenerated => HasUnreviewedSourceChange && IsTargetNewerThanSource;
}

public sealed record PendingDownstreamSummary(
    int PendingEdgeCount,
    IReadOnlyDictionary<long, long> ObservedSourceRevisions);

public sealed record ChangedTargetObservation(
    long TargetObjectId,
    long PreviousMtimeTicks,
    long NewMtimeTicks);

public sealed record ObjectLineageDto(
    IReadOnlyList<DerivationEdgeView> UpstreamInputs,
    IReadOnlyList<DerivationEdgeView> DownstreamOutputs);

/// <summary>
/// 有向科研衍生溯源服务：支持多对多 DAG、建边防环校验、上下游安全遍历、以及直接下游按边逐项变更核对。
/// </summary>
public sealed class DerivationService
{
    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteWriteQueue _writeQueue;

    public DerivationService(SqliteConnectionFactory connectionFactory, SqliteWriteQueue writeQueue)
    {
        _connectionFactory = connectionFactory;
        _writeQueue = writeQueue;
    }

    public Task AddDerivationAsync(
        long sourceObjectId,
        long targetObjectId,
        CancellationToken cancellationToken = default)
        => BatchAddDerivationsAsync([sourceObjectId], [targetObjectId], cancellationToken);

    public async Task<int> BatchAddDerivationsAsync(
        IReadOnlyList<long> sourceObjectIds,
        IReadOnlyList<long> targetObjectIds,
        CancellationToken cancellationToken = default)
    {
        long[] sources = sourceObjectIds.Distinct().ToArray();
        long[] targets = targetObjectIds.Distinct().ToArray();
        if (sources.Length == 0 || targets.Length == 0)
        {
            return 0;
        }

        int createdCount = 0;
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (long src in sources)
            {
                foreach (long dst in targets)
                {
                    createdCount += await InsertEdgeAsync(conn, tx, src, dst, now, ct).ConfigureAwait(false);
                }
            }
        }, cancellationToken).ConfigureAwait(false);

        return createdCount;
    }

    internal static async Task<int> InsertEdgeAsync(
        SqliteConnection conn, SqliteTransaction tx, long src, long dst, long now, CancellationToken ct)
    {
        if (src == dst)
            throw new InvalidOperationException("一条记录不能作为自己的来源或产出。");

        if (await CanReachAsync(conn, tx, dst, src, ct).ConfigureAwait(false))
            throw new InvalidOperationException("这样会让一条记录成为自己的来源，未添加关系。请检查来源和产出是否选反。");

        long srcRevision = await GetCurrentFileRevisionAsync(conn, tx, src, ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO object_derivations (
                guid, source_object_id, target_object_id,
                reviewed_source_revision, created_at, updated_at
            ) VALUES ($guid, $src, $dst, $rev, $now, $now)
            ON CONFLICT(source_object_id, target_object_id) DO NOTHING;
            """;
        cmd.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
        cmd.Parameters.AddWithValue("$src", src);
        cmd.Parameters.AddWithValue("$dst", dst);
        cmd.Parameters.AddWithValue("$rev", srcRevision);
        cmd.Parameters.AddWithValue("$now", now);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public async Task<ObjectLineageDto> GetLineageAsync(long objectId, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        return await QueryLineageAsync(conn, objectId, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<ObjectLineageDto> QueryLineageAsync(
        SqliteConnection conn,
        long objectId,
        CancellationToken ct)
    {
        var upstreams = await QuerySideAsync(conn, objectId, upstream: true, ct).ConfigureAwait(false);
        var downstreams = await QuerySideAsync(conn, objectId, upstream: false, ct).ConfigureAwait(false);
        return new ObjectLineageDto(upstreams, downstreams);
    }

    private static string EffectiveTicksSql(string alias) =>
        $"COALESCE({alias}.mtime_utc_ticks, {alias}.mtime_utc * 10000000 + 621355968000000000)";

    private static async Task<IReadOnlyList<DerivationEdgeView>> QuerySideAsync(
        SqliteConnection conn,
        long objectId,
        bool upstream,
        CancellationToken ct)
    {
        var list = new List<DerivationEdgeView>();
        await using var cmd = conn.CreateCommand();
        string peerJoin = upstream
            ? "INNER JOIN objects peer_o ON peer_o.id = d.source_object_id"
            : "INNER JOIN objects peer_o ON peer_o.id = d.target_object_id";
        string whereClause = upstream ? "WHERE d.target_object_id = $id" : "WHERE d.source_object_id = $id";
        cmd.CommandText = $"""
            SELECT d.id, d.guid, peer_o.id, peer_o.guid, peer_o.kind,
                   COALESCE(peer_f.name, peer_e.title, '#' || CAST(peer_o.id AS TEXT)) AS peer_name,
                   COALESCE(peer_f.display_path, peer_e.code, '') AS peer_sub,
                   peer_o.record_status,
                   COALESCE(peer_f.revision, 1) AS peer_rev,
                   d.reviewed_source_revision,
                   d.updated_at,
                   COALESCE(src_f.revision, 1) AS src_rev,
                   d.auto_acknowledged,
                   CASE WHEN src_o.kind = 'file' AND dst_o.kind = 'file'
                             AND src_o.record_status != 'trashed' AND dst_o.record_status != 'trashed'
                             AND src_f.file_status IN ('accessible', 'changed')
                             AND dst_f.file_status IN ('accessible', 'changed')
                             AND src_f.identity_changed = 0 AND dst_f.identity_changed = 0
                             AND src_f.path_key IS NOT NULL AND dst_f.path_key IS NOT NULL
                             AND {EffectiveTicksSql("dst_f")} > {EffectiveTicksSql("src_f")}
                        THEN 1 ELSE 0 END AS target_newer,
                   CASE WHEN src_o.kind = 'file' THEN 1 ELSE 0 END AS src_is_file,
                   CASE WHEN src_o.record_status = 'trashed' THEN 1 ELSE 0 END AS src_is_trashed
            FROM object_derivations d
            INNER JOIN objects src_o ON src_o.id = d.source_object_id
            LEFT JOIN files src_f ON src_f.object_id = src_o.id
            INNER JOIN objects dst_o ON dst_o.id = d.target_object_id
            LEFT JOIN files dst_f ON dst_f.object_id = dst_o.id
            {peerJoin}
            LEFT JOIN files peer_f ON peer_f.object_id = peer_o.id
            LEFT JOIN entities peer_e ON peer_e.object_id = peer_o.id
            {whereClause}
            ORDER BY d.id ASC;
            """;
        cmd.Parameters.AddWithValue("$id", objectId);

        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            RecordStatus status = r.GetString(7) switch
            {
                "archived" => RecordStatus.Archived,
                "trashed" => RecordStatus.Trashed,
                _ => RecordStatus.Active
            };

            list.Add(new DerivationEdgeView(
                r.GetInt64(0),
                r.GetString(1),
                upstream,
                r.GetInt64(2),
                r.GetString(3),
                ObjectKindHelper.Parse(r.GetString(4)),
                r.GetString(5),
                r.GetString(6),
                status,
                r.GetInt64(8),
                r.GetInt64(9),
                r.GetInt64(10),
                r.GetInt64(11),
                r.GetInt64(12) != 0,
                r.GetInt64(13) != 0,
                r.GetInt64(14) != 0,
                r.GetInt64(15) != 0));
        }

        return list;
    }

    public async Task AcknowledgeSourceChangeAsync(
        long derivationId,
        long seenSourceRevision,
        CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE object_derivations
                SET reviewed_source_revision = $seen,
                    auto_acknowledged = 0,
                    updated_at = $now
                WHERE id = $id AND $seen > reviewed_source_revision;
                """;
            cmd.Parameters.AddWithValue("$seen", seenSourceRevision);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            cmd.Parameters.AddWithValue("$id", derivationId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<PendingDownstreamSummary> GetPendingDownstreamsBySourcesAsync(
        IReadOnlyCollection<long> sourceObjectIds,
        CancellationToken cancellationToken = default)
    {
        long[] ids = sourceObjectIds.Distinct().ToArray();
        if (ids.Length == 0)
        {
            return new PendingDownstreamSummary(0, new Dictionary<long, long>());
        }

        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var observed = new Dictionary<long, long>();
        int pendingCount = 0;
        foreach (long[] batch in ids.Chunk(250))
        {
            await using var cmd = conn.CreateCommand();
            string[] names = batch.Select((id, index) =>
            {
                string name = $"$s{index}";
                cmd.Parameters.AddWithValue(name, id);
                return name;
            }).ToArray();
            cmd.CommandText = $"""
                SELECT d.source_object_id, src_f.revision, COUNT(1)
                FROM object_derivations d
                INNER JOIN objects src_o ON src_o.id = d.source_object_id
                INNER JOIN files src_f ON src_f.object_id = src_o.id
                INNER JOIN objects dst_o ON dst_o.id = d.target_object_id
                WHERE d.source_object_id IN ({string.Join(", ", names)})
                  AND src_o.kind = 'file'
                  AND src_o.record_status != 'trashed'
                  AND src_f.file_status != 'detached'
                  AND dst_o.record_status != 'trashed'
                  AND src_f.revision > d.reviewed_source_revision
                GROUP BY d.source_object_id, src_f.revision;
                """;
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long srcId = r.GetInt64(0);
                long srcRev = r.GetInt64(1);
                int count = r.GetInt32(2);
                observed[srcId] = srcRev;
                pendingCount += count;
            }
        }

        return new PendingDownstreamSummary(pendingCount, observed);
    }

    public async Task<int> AcknowledgeBySourcesAsync(
        IReadOnlyDictionary<long, long> observedSourceRevisions,
        CancellationToken cancellationToken = default)
    {
        if (observedSourceRevisions.Count == 0) return 0;

        int acknowledged = 0;
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach ((long sourceId, long seenRevision) in observedSourceRevisions)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE object_derivations
                    SET reviewed_source_revision = $seen,
                        auto_acknowledged = 0,
                        updated_at = $now
                    WHERE source_object_id = $sourceId
                      AND $seen > reviewed_source_revision
                      AND EXISTS (
                          SELECT 1 FROM objects dst_o
                          WHERE dst_o.id = object_derivations.target_object_id
                            AND dst_o.record_status != 'trashed'
                      );
                    """;
                cmd.Parameters.AddWithValue("$seen", seenRevision);
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$sourceId", sourceId);
                acknowledged += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
        return acknowledged;
    }

    public async Task<int> AutoAcknowledgeUpdatedDownstreamsAsync(
        IReadOnlyCollection<ChangedTargetObservation> changedTargets,
        CancellationToken cancellationToken = default)
    {
        ChangedTargetObservation[] valid = changedTargets
            .Where(item => item.NewMtimeTicks > item.PreviousMtimeTicks)
            .GroupBy(item => item.TargetObjectId)
            .Select(group => group.OrderByDescending(x => x.NewMtimeTicks).First())
            .ToArray();
        if (valid.Length == 0) return 0;

        int updated = 0;
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            foreach (ChangedTargetObservation target in valid)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"""
                    UPDATE object_derivations
                    SET reviewed_source_revision = (
                            SELECT src_f.revision
                            FROM files src_f
                            WHERE src_f.object_id = object_derivations.source_object_id
                        ),
                        auto_acknowledged = 1,
                        updated_at = $now
                    WHERE target_object_id = $targetId
                      AND EXISTS (
                          SELECT 1
                          FROM objects dst_o
                          INNER JOIN files dst_f ON dst_f.object_id = dst_o.id
                          WHERE dst_o.id = $targetId
                            AND dst_o.kind = 'file'
                            AND dst_o.record_status != 'trashed'
                            AND dst_f.file_status IN ('accessible', 'changed')
                            AND dst_f.identity_changed = 0
                            AND dst_f.path_key IS NOT NULL
                            AND {EffectiveTicksSql("dst_f")} = $newTicks
                      )
                      AND EXISTS (
                          SELECT 1
                          FROM objects src_o
                          INNER JOIN files src_f ON src_f.object_id = src_o.id
                          WHERE src_o.id = object_derivations.source_object_id
                            AND src_o.kind = 'file'
                            AND src_o.record_status != 'trashed'
                            AND src_f.file_status IN ('accessible', 'changed')
                            AND src_f.identity_changed = 0
                            AND src_f.path_key IS NOT NULL
                            AND src_f.revision > object_derivations.reviewed_source_revision
                            AND $newTicks > {EffectiveTicksSql("src_f")}
                      );
                    """;
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$targetId", target.TargetObjectId);
                cmd.Parameters.AddWithValue("$newTicks", target.NewMtimeTicks);
                updated += await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task RemoveDerivationAsync(long derivationId, CancellationToken cancellationToken = default)
    {
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM object_derivations WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", derivationId);
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<long>> TraverseAncestorIdsAsync(
        long startObjectId,
        int maxDepth = 32,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        var result = new List<long>();
        var visited = new HashSet<long> { startObjectId };
        var queue = new Queue<(long Id, int Depth)>();
        queue.Enqueue((startObjectId, 0));

        while (queue.Count > 0)
        {
            (long current, int depth) = queue.Dequeue();
            if (depth >= maxDepth)
            {
                continue;
            }

            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT source_object_id FROM object_derivations WHERE target_object_id = $id ORDER BY id ASC;";
            cmd.Parameters.AddWithValue("$id", current);
            await using var r = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await r.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long next = r.GetInt64(0);
                if (visited.Add(next))
                {
                    result.Add(next);
                    queue.Enqueue((next, depth + 1));
                }
            }
        }

        return result;
    }

    private static async Task<bool> CanReachAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long fromObjectId,
        long targetObjectId,
        CancellationToken ct)
    {
        var visited = new HashSet<long> { fromObjectId };
        var queue = new Queue<long>();
        queue.Enqueue(fromObjectId);

        while (queue.Count > 0)
        {
            long current = queue.Dequeue();
            if (current == targetObjectId)
            {
                return true;
            }

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT target_object_id FROM object_derivations WHERE source_object_id = $id;";
            cmd.Parameters.AddWithValue("$id", current);
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                long next = r.GetInt64(0);
                if (next == targetObjectId)
                {
                    return true;
                }
                if (visited.Add(next))
                {
                    queue.Enqueue(next);
                }
            }
        }

        return false;
    }

    private static async Task<long> GetCurrentFileRevisionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long objectId,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT revision FROM files WHERE object_id = $id AND file_status != 'detached';";
        cmd.Parameters.AddWithValue("$id", objectId);
        object? rev = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return rev is long v ? v : 1L;
    }
}
