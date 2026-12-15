using Microsoft.Data.Sqlite;
using SciFile.Core.Search;

namespace SciFile.Core.Services;

public sealed partial class MetadataService
{
    public Task DeleteFieldDefinitionsAsync(IEnumerable<long> ids, CancellationToken cancellationToken = default)
        => DeleteDefinitionsAsync(ids, "field_definitions", cancellationToken);

    public Task DeleteTagsAsync(IEnumerable<long> ids, CancellationToken cancellationToken = default)
        => DeleteDefinitionsAsync(ids, "tags", cancellationToken);

    public Task DeleteTemplatesAsync(IEnumerable<long> ids, CancellationToken cancellationToken = default)
        => DeleteDefinitionsAsync(ids, "templates", cancellationToken);

    // One user operation is one queue request and one transaction, including FTS updates.
    private async Task DeleteDefinitionsAsync(IEnumerable<long> selectedIds, string table, CancellationToken cancellationToken)
    {
        long[] ids = selectedIds.Distinct().ToArray();
        if (ids.Length == 0) return;
        if (ids.Any(id => id <= 0)) throw new ArgumentOutOfRangeException(nameof(selectedIds));
        try
        {
            await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
            {
                foreach (long id in ids)
                {
                    await using var exists = conn.CreateCommand();
                    exists.Transaction = tx;
                    exists.CommandText = $"SELECT 1 FROM {table} WHERE id = $id;";
                    exists.Parameters.AddWithValue("$id", id);
                    if (await exists.ExecuteScalarAsync(ct).ConfigureAwait(false) is null)
                        throw new InvalidOperationException("所选内容已发生变化，请刷新后重新选择；本次未删除任何内容。");
                }

                var affected = new HashSet<long>();
                foreach (long id in ids)
                {
                    string? query = table switch
                    {
                        "field_definitions" => "SELECT object_id FROM field_values WHERE field_id = $id;",
                        "tags" => """
                            WITH RECURSIVE branch(id) AS (
                                SELECT id FROM tags WHERE id = $id
                                UNION SELECT t.id FROM tags t JOIN branch b ON t.parent_id = b.id
                            ) SELECT DISTINCT object_id FROM object_tags WHERE tag_id IN (SELECT id FROM branch);
                            """,
                        _ => null
                    };
                    if (query is not null)
                        affected.UnionWith(await QueryAffectedObjectIdsAsync(conn, tx, query, id, ct).ConfigureAwait(false));
                }

                // Delete selected children before selected parents; unselected children survive as roots.
                if (table == "tags")
                {
                    var depths = new Dictionary<long, int>();
                    await using var depthCmd = conn.CreateCommand();
                    depthCmd.Transaction = tx;
                    depthCmd.CommandText = """
                        WITH RECURSIVE tree(id, depth) AS (
                            SELECT id, 0 FROM tags WHERE parent_id IS NULL
                            UNION ALL SELECT t.id, tree.depth + 1 FROM tags t JOIN tree ON t.parent_id = tree.id
                        ) SELECT id, depth FROM tree;
                        """;
                    await using (var reader = await depthCmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                        while (await reader.ReadAsync(ct).ConfigureAwait(false)) depths[reader.GetInt64(0)] = reader.GetInt32(1);
                    ids = ids.OrderByDescending(id => depths.GetValueOrDefault(id)).ToArray();
                }

                foreach (long id in ids)
                {
                    ct.ThrowIfCancellationRequested();
                    string[] commands = table == "field_definitions"
                        ? ["DELETE FROM object_field_refs WHERE field_id = $id;", "DELETE FROM field_value_choices WHERE field_id = $id;",
                           "DELETE FROM field_values WHERE field_id = $id;", "DELETE FROM template_fields WHERE field_id = $id;",
                           "DELETE FROM field_definitions WHERE id = $id;"]
                        : [$"DELETE FROM {table} WHERE id = $id;"];
                    foreach (string sql in commands)
                    {
                        await using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = sql;
                        cmd.Parameters.AddWithValue("$id", id);
                        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }
                foreach (long id in affected)
                    await SearchDocumentSync.RefreshExtraTextAsync(conn, tx, id, ct).ConfigureAwait(false);
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException ex) when (table == "tags" && ex.SqliteErrorCode == 19)
        {
            throw new InvalidOperationException("保留的子标签移到最外层后会重名。没有删除任何标签，请先移动或重命名子标签。", ex);
        }
    }
}
