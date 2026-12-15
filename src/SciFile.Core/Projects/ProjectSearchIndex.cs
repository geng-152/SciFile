using Microsoft.Data.Sqlite;
using SciFile.Core.Data;
using SciFile.Core.Search;

namespace SciFile.Core.Projects;

public enum SearchDamage { Documents, FullText }

public sealed record SearchRepairRequest(ProjectUpgradeRequest Project, SearchDamage Damage);

public sealed class SearchRepairRequiredException(SearchRepairRequest request) : InvalidOperationException(
    $"「{request.Project.ProjectName}」的{(request.Damage == SearchDamage.Documents ? "搜索文档与记录不一致" : "全文索引异常")}，搜索可能漏掉记录。\n" +
    $"{request.Project.RootPath}\n\n将保留原管理数据，在副本中重建并检查搜索索引。不会修改科研文件。取消将停止打开。")
{
    public SearchRepairRequest Request { get; } = request;
}

internal static class ProjectSearchIndex
{
    // 在位置迁移之前比较保护副本和重建结果，拒绝任何越过搜索表的副作用。
    internal static async Task VerifyUnchangedAsync(string original, string rebuilt, CancellationToken ct)
    {
        var factory = new SqliteConnectionFactory(rebuilt, pooling: false, readOnly: true);
        await using var db = await factory.CreateOpenConnectionAsync(ct).ConfigureAwait(false);
        await using var cmd = db.CreateCommand();
        cmd.CommandText = "ATTACH DATABASE $original AS prior;";
        cmd.Parameters.AddWithValue("$original", original);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        cmd.CommandText = """
            SELECT name FROM prior.sqlite_schema WHERE type='table'
                AND name NOT IN ('search_documents','objects_fts','objects_fts_data','objects_fts_idx',
                                 'objects_fts_docsize','objects_fts_config');
            """;
        var tables = new List<string>();
        await using (var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            while (await reader.ReadAsync(ct).ConfigureAwait(false)) tables.Add(reader.GetString(0));
        foreach (string table in tables)
        {
            ct.ThrowIfCancellationRequested();
            string name = "\"" + table.Replace("\"", "\"\"") + "\"";
            cmd.CommandText = $"""
                SELECT EXISTS(SELECT * FROM prior.{name} EXCEPT SELECT * FROM main.{name})
                    OR EXISTS(SELECT * FROM main.{name} EXCEPT SELECT * FROM prior.{name});
                """;
            if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not 0L)
                throw new InvalidDataException("重建前后的整理信息不一致，已停止替换并保留原项目。");
        }
    }

    // FTS5 的一致性检查是写指令，只对隔离快照执行。
    internal static async Task<SearchDamage?> DiagnoseAsync(ProjectSource source, CancellationToken ct)
    {
        var folder = Directory.CreateTempSubdirectory("SciFile-search-");
        try
        {
            string path = Path.Combine(folder.FullName, "check.db");
            if (source.Immutable)
            {
                // No pending WAL, journal or concurrent writer. Copy only into the disposable
                // diagnostic folder. Backup, upgrade and repair publication still use SQLite.
                await using var input = File.OpenRead(source.View.DatabasePath);
                await using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output, ct).ConfigureAwait(false);
            }
            else await source.SnapshotAsync(path, ct).ConfigureAwait(false);
            return await CheckCopyAsync(path, false, ct).ConfigureAwait(false);
        }
        finally { folder.Delete(true); }
    }

    internal static async Task<SearchDamage?> CheckCopyAsync(string path, bool repair, CancellationToken token)
    {
        SearchDamage? result = null;
        await using var queue = new SqliteWriteQueue(new SqliteConnectionFactory(path, false, false));
        await queue.EnqueueHighAsync(async (db, tx, ct) =>
        {
            result = await InspectAsync(db, tx, ct).ConfigureAwait(false);
            if (!repair || result is null) return;
            await using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            if (result == SearchDamage.Documents)
            {
                cmd.CommandText = """
                    DELETE FROM search_documents;
                    INSERT INTO search_documents(object_id,name,display_path,summary,extra_text)
                    SELECT o.id,COALESCE(f.name,e.title),COALESCE(f.display_path,e.code),o.summary,''
                    FROM objects o LEFT JOIN files f ON f.object_id=o.id LEFT JOIN entities e ON e.object_id=o.id;
                    """;
                await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            // 先用基础列恢复 FTS，再让正常的 extra_text 更新触发器增量同步。
            cmd.CommandText = "INSERT INTO objects_fts(objects_fts) VALUES('rebuild');";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            if (result == SearchDamage.Documents)
            {
                foreach (var row in await ExtraRowsAsync(db, tx, ct).ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    await SearchDocumentSync.RefreshExtraTextAsync(db, tx, row.Id, ct).ConfigureAwait(false);
                }
            }
            if (await InspectAsync(db, tx, ct).ConfigureAwait(false) is not null)
                throw new InvalidDataException("重建后搜索检查仍未通过，已停止替换。");
        }, token).ConfigureAwait(false);
        return result;
    }

    internal static async Task<SearchDamage?> InspectAsync(SqliteConnection db, SqliteTransaction tx, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT o.id FROM objects o LEFT JOIN files f ON f.object_id=o.id
            LEFT JOIN entities e ON e.object_id=o.id
            WHERE (o.kind='file') != (f.object_id IS NOT NULL)
               OR (o.kind='file') = (e.object_id IS NOT NULL) LIMIT 1;
            """;
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is long broken)
            throw new InvalidDataException($"第 {broken} 条记录的原始整理信息不完整，无法重建搜索。请保留项目并检查备份。");
        cmd.CommandText = """
            SELECT o.id FROM objects o LEFT JOIN files f ON f.object_id=o.id
            LEFT JOIN entities e ON e.object_id=o.id LEFT JOIN search_documents s ON s.object_id=o.id
            WHERE s.object_id IS NULL OR s.summary IS NOT o.summary OR s.name IS NOT COALESCE(f.name,e.title)
               OR s.display_path IS NOT COALESCE(f.display_path,e.code) LIMIT 1;
            """;
        if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null) return SearchDamage.Documents;
        foreach (var row in await ExtraRowsAsync(db, tx, ct).ConfigureAwait(false))
        {
            ct.ThrowIfCancellationRequested();
            if (row.Text != await SearchDocumentSync.BuildExtraTextAsync(db, tx, row.Id, ct).ConfigureAwait(false))
                return SearchDamage.Documents;
        }
        cmd.CommandText = "INSERT INTO objects_fts(objects_fts,rank) VALUES('integrity-check',1);";
        try { await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false); }
        catch (SqliteException ex) when (ex.SqliteExtendedErrorCode == 267) { return SearchDamage.FullText; }
        return null;
    }

    private static async Task<List<(long Id, string Text)>> ExtraRowsAsync(
        SqliteConnection db, SqliteTransaction tx, CancellationToken ct)
    {
        await using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT object_id, extra_text FROM search_documents WHERE extra_text<>'' OR object_id IN (
                SELECT object_id FROM object_tags UNION ALL SELECT object_id FROM field_values
                UNION ALL SELECT object_id FROM field_value_choices UNION ALL SELECT object_id FROM comments
                UNION ALL SELECT object_id FROM object_field_refs);
            """;
        var rows = new List<(long, string)>();
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false)) rows.Add((reader.GetInt64(0), reader.GetString(1)));
        return rows;
    }
}
