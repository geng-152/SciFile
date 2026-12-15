using Microsoft.Data.Sqlite;
using SciFile.Core.Domain;
using SciFile.Core.Projects;

namespace SciFile.Core.Services;

/// <summary>用独立的只读连接读取当前项目的关系图，不依赖浏览列表的分页与筛选。</summary>
public sealed class RelationGraphService
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(2);
    private const int CheckInterval = 256;
    private readonly ProjectLayout _layout;
    private readonly TimeProvider _timeProvider;
    private readonly string _connectionString;

    public RelationGraphService(ProjectLayout layout) : this(layout, TimeProvider.System) { }

    internal RelationGraphService(ProjectLayout layout, TimeProvider timeProvider)
    {
        _layout = layout;
        _timeProvider = timeProvider;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = layout.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
            DefaultTimeout = 1
        }.ToString();
    }

    public Task<RelationGraphSnapshot> ReadSnapshotAsync(CancellationToken cancellationToken = default,
        RelationGraphSnapshot? previous = null)
    {
        // Microsoft.Data.Sqlite 的异步读取仍在调用线程执行。
        return Task.Run(() => ReadSnapshot(cancellationToken, previous), cancellationToken);
    }

    private RelationGraphSnapshot ReadSnapshot(CancellationToken cancellationToken, RelationGraphSnapshot? previous)
    {
        long start = _timeProvider.GetTimestamp();
        void CheckBudget()
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_timeProvider.GetElapsedTime(start) >= ReadBudget)
            {
                throw new TimeoutException("读取关系图超过 2 秒，请重试。");
            }
        }

        var nodes = new Dictionary<long, RelationGraphNode>();
        var edges = new List<RelationGraphEdge>();
        try
        {
            CheckBudget();
            using var connection = new SqliteConnection(_connectionString);
            connection.Open();
            using var transaction = connection.BeginTransaction(deferred: true);
            ReadNodes(connection, transaction, nodes, CheckBudget);
            ReadEdges(connection, transaction, nodes, edges, CheckBudget);
            CheckBudget();
        }
        catch (SqliteException)
        {
            CheckBudget();
            throw;
        }

        // 建立邻接索引时已离开读事务，避免占用 WAL 的读快照。
        cancellationToken.ThrowIfCancellationRequested();
        // 两次查询均按固定顺序返回。笔记、标签等写入不需要重建索引和画布布局。
        if (previous is not null && previous.Nodes.Count == nodes.Count && previous.Edges.Count == edges.Count &&
            previous.Nodes.SequenceEqual(nodes) && previous.Edges.SequenceEqual(edges))
        {
            cancellationToken.ThrowIfCancellationRequested();
            return previous;
        }
        return new RelationGraphSnapshot(nodes, edges, cancellationToken);
    }

    private void ReadNodes(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Dictionary<long, RelationGraphNode> nodes,
        Action checkBudget)
    {
        checkBudget();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT o.id, o.guid, o.kind, o.record_status,
                   COALESCE(f.name, e.title), f.project_rel_path, f.display_path, e.code, f.file_status
            FROM objects o
            LEFT JOIN files f ON f.object_id = o.id
            LEFT JOIN entities e ON e.object_id = o.id
            WHERE o.record_status IN ('active', 'archived')
              AND (f.object_id IS NOT NULL OR e.object_id IS NOT NULL)
            ORDER BY o.id;
            """;
        using var reader = command.ExecuteReader();
        int rows = 0;
        while (reader.Read())
        {
            if (++rows % CheckInterval == 0)
            {
                checkBudget();
            }

            long id = reader.GetInt64(0);
            string? path = null;
            if (!reader.IsDBNull(6))
            {
                string displayPath = reader.GetString(6);
                string? relativePath = reader.IsDBNull(5) ? null : reader.GetString(5);
                path = string.IsNullOrEmpty(relativePath)
                    ? _layout.TryGetRelativePath(displayPath) ?? displayPath
                    : relativePath;
            }

            nodes.Add(id, new RelationGraphNode(
                id,
                reader.GetString(1),
                ObjectKindHelper.Parse(reader.GetString(2)),
                reader.GetString(4),
                path,
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetString(3) == "archived" ? RecordStatus.Archived : RecordStatus.Active,
                reader.IsDBNull(8) ? null : ParseFileStatus(reader.GetString(8))));
        }
    }

    private static void ReadEdges(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Dictionary<long, RelationGraphNode> nodes,
        List<RelationGraphEdge> edges,
        Action checkBudget)
    {
        checkBudget();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT 0 AS kind, id, object_a_id, object_b_id FROM file_links
            UNION ALL
            SELECT 1, id, source_object_id, target_object_id FROM object_derivations
            ORDER BY kind, id;
            """;
        using var reader = command.ExecuteReader();
        int rows = 0;
        while (reader.Read())
        {
            if (++rows % CheckInterval == 0)
            {
                checkBudget();
            }

            long from = reader.GetInt64(2);
            long to = reader.GetInt64(3);
            if (nodes.ContainsKey(from) && nodes.ContainsKey(to))
            {
                var kind = (RelationGraphEdgeKind)reader.GetInt32(0);
                edges.Add(new RelationGraphEdge(kind, reader.GetInt64(1), from, to));
            }
        }
    }

    private static FileAccessStatus ParseFileStatus(string status) => status == "read_failed"
        ? FileAccessStatus.ReadFailed
        : Enum.Parse<FileAccessStatus>(status, ignoreCase: true);
}
