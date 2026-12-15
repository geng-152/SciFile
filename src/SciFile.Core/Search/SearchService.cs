using System.Text;
using Microsoft.Data.Sqlite;
using SciFile.Core.Data;
using SciFile.Core.Domain;

namespace SciFile.Core.Search;

public enum SearchMode
{
    TooShort,
    ShortLikeFallback,
    FtsTrigram
}

public sealed record SearchHit(
    long ObjectId,
    string Guid,
    string Name,
    string Extension,
    string DisplayPath,
    string Summary,
    long SizeBytes,
    FileAccessStatus FileStatus,
    long Revision,
    ObjectKind Kind = ObjectKind.File,
    string EntityCode = "",
    bool IsIdentityChanged = false);

public sealed record SearchResult(
    SearchMode Mode,
    IReadOnlyList<SearchHit> Hits,
    string? Message = null,
    bool HasMore = false);

/// <summary>
/// 全文检索服务：1 字符提示至少输入 2 字；2 字符走 search_documents LIKE 兜底；3+ 字符转义为 FTS5 字面短语。
/// </summary>
public sealed class SearchService
{
    private const string SearchColumns = """
        o.id, o.guid, sd.name, COALESCE(f.ext, ''), sd.display_path, sd.summary,
        COALESCE(f.size_bytes, 0), COALESCE(f.file_status, 'accessible'), COALESCE(f.revision, 1),
        o.kind, COALESCE(e.code, ''), COALESCE(f.identity_changed, 0)
        """;

    private readonly SqliteConnectionFactory _connectionFactory;

    public SearchService(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public static string EscapeFtsPhrase(string term)
    {
        string escaped = term.Replace("\"", "\"\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    public Task<SearchResult> SearchAsync(
        string? rawQuery,
        int limit = 200,
        CancellationToken cancellationToken = default,
        string? directoryPath = null,
        bool includeSubdirectories = true,
        long afterObjectId = 0,
        long? objectId = null,
        RecordStatus? recordStatus = null,
        bool onlyMissing = false)
    {
        var filter = new BrowseFilter(
            DirectoryKey: directoryPath,
            IncludeSubdirectories: includeSubdirectories,
            RecordStatus: recordStatus ?? RecordStatus.Active,
            OnlyMissing: onlyMissing,
            IncludeArchived: recordStatus is null);
        return SearchAsync(rawQuery, filter, limit, afterObjectId, objectId, cancellationToken);
    }

    public async Task<SearchResult> SearchAsync(
        string? rawQuery,
        BrowseFilter filter,
        int limit = 200,
        long afterObjectId = 0,
        long? objectId = null,
        CancellationToken cancellationToken = default)
    {
        string query = (rawQuery ?? string.Empty).Trim();
        if (query.Length < 2)
        {
            return new SearchResult(
                SearchMode.TooShort,
                Array.Empty<SearchHit>(),
                "请输入至少 2 个字符");
        }

        int safeLimit = Math.Clamp(limit, 1, 1000);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using var cmd = connection.CreateCommand();
        var sql = BuildMatchingQuery(SearchColumns, query, filter, cmd, objectId);
        FileSortSql.AppendAfter(sql, cmd, filter, afterObjectId);
        sql.AppendLine().AppendLine(FileSortSql.OrderBy(filter)).AppendLine("LIMIT $limit;");
        cmd.CommandText = sql.ToString();
        cmd.Parameters.AddWithValue("$limit", safeLimit + 1);
        var hits = await ReadHitsAsync(cmd, cancellationToken).ConfigureAwait(false);
        bool hasMore = hits.Count > safeLimit;
        if (hasMore) hits.RemoveAt(safeLimit);
        return new SearchResult(query.Length == 2 ? SearchMode.ShortLikeFallback : SearchMode.FtsTrigram,
            hits, HasMore: hasMore);
    }

    // Collect only ordered integer keys. Paging and anchor restoration then share
    // the same snapshot, even for a custom sort containing NULLs or unit groups.
    public async Task<long[]> ReadOrderedIdsAsync(string query, BrowseFilter filter, CancellationToken ct = default)
    {
        query = query.Trim();
        if (query.Length == 1) return [];
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = BuildMatchingQuery("o.id", query, filter, cmd)
            .AppendLine().Append(FileSortSql.OrderBy(filter)).ToString();
        var ids = new List<long>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            ids.Add(reader.GetInt64(0));
        }
        return ids.ToArray();
    }

    public async Task<IReadOnlyList<BrowseTreeKey>> ReadBrowseTreeKeysAsync(
        string query, BrowseFilter filter, CancellationToken cancellationToken = default)
    {
        query = query.Trim();
        if (query.Length == 1) return [];
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        var sql = BuildMatchingQuery(TreeColumns, query, filter, cmd);
        cmd.CommandText = sql.AppendLine().Append(FileSortSql.OrderBy(filter)).ToString();
        var keys = new List<BrowseTreeKey>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            keys.Add(new BrowseTreeKey(reader.GetInt64(0), ObjectKindHelper.Parse(reader.GetString(1)),
                reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        }
        return keys;
    }

    /// <summary>Explain the same tree query used by the workspace, including its bound filters and sort.</summary>
    public async Task<IReadOnlyList<string>> ExplainBrowseAsync(string query, BrowseFilter filter, CancellationToken ct = default)
    {
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        var sql = BuildMatchingQuery(TreeColumns, query.Trim(), filter, cmd);
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql.AppendLine().Append(FileSortSql.OrderBy(filter));
        var steps = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) steps.Add(reader.GetString(3));
        return steps;
    }

    // Keep the absolute path out of the sort and the managed result when the
    // tree already has a relative path. Visible rows load their full data by ID.
    private const string TreeColumns = """
        o.id, o.kind, f.project_rel_path,
        CASE WHEN f.project_rel_path IS NULL OR f.project_rel_path = '' THEN f.display_path END
        """;

    private static StringBuilder BuildMatchingQuery(
        string columns, string query, BrowseFilter filter, SqliteCommand cmd, long? objectId = null)
    {
        var sql = new StringBuilder("SELECT ").AppendLine(columns).AppendLine("FROM objects o");
        if (query.Length >= 2)
            sql.AppendLine("INNER JOIN search_documents sd ON sd.object_id = o.id");
        if (query.Length >= 3)
            sql.AppendLine("INNER JOIN objects_fts ON objects_fts.rowid = sd.object_id");
        sql.AppendLine("""
            LEFT JOIN files f ON f.object_id = o.id
            LEFT JOIN entities e ON e.object_id = o.id
            WHERE (o.kind != 'file' OR (f.object_id IS NOT NULL AND f.file_status != 'detached'))
            """);
        if (query.Length >= 3)
        {
            sql.AppendLine(" AND objects_fts MATCH $phrase");
            cmd.Parameters.AddWithValue("$phrase", EscapeFtsPhrase(query));
        }
        else if (query.Length == 2)
        {
            sql.AppendLine("""
                AND (
                    lower(sd.name) LIKE lower($pattern) ESCAPE '\'
                    OR lower(sd.display_path) LIKE lower($pattern) ESCAPE '\'
                    OR lower(sd.summary) LIKE lower($pattern) ESCAPE '\'
                    OR lower(sd.extra_text) LIKE lower($pattern) ESCAPE '\'
                )
                """);
            cmd.Parameters.AddWithValue("$pattern", $"%{FileQueryFilterBuilder.EscapeLikePattern(query)}%");
        }
        FileQueryFilterBuilder.AppendWhereClauses(sql, cmd, filter, objectId);
        return sql;
    }

    private static async Task<List<SearchHit>> ReadHitsAsync(SqliteCommand cmd, CancellationToken cancellationToken)
    {
        var results = new List<SearchHit>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            FileAccessStatus status = reader.GetString(7) switch
            {
                "changed" => FileAccessStatus.Changed,
                "missing" => FileAccessStatus.Missing,
                "read_failed" => FileAccessStatus.ReadFailed,
                "detached" => FileAccessStatus.Detached,
                _ => FileAccessStatus.Accessible
            };

            results.Add(new SearchHit(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetInt64(6),
                status,
                reader.GetInt64(8),
                ObjectKindHelper.Parse(reader.GetString(9)),
                reader.GetString(10),
                reader.GetInt64(11) != 0));
        }

        return results;
    }
}
