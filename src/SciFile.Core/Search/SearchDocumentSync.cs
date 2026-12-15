using System.Text;
using Microsoft.Data.Sqlite;

namespace SciFile.Core.Search;

/// <summary>
/// 在单写队列事务内聚合对象的标签、自定义属性值与批注，刷新 search_documents.extra_text（由触发器同步至 objects_fts）。
/// </summary>
public static class SearchDocumentSync
{
    internal static async Task<string> BuildExtraTextAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long objectId,
        CancellationToken cancellationToken)
    {
        var parts = new List<string>();

        await using (var tagCmd = conn.CreateCommand())
        {
            tagCmd.Transaction = tx;
            tagCmd.CommandText = """
                SELECT t.name
                FROM object_tags ot
                INNER JOIN tags t ON t.id = ot.tag_id
                WHERE ot.object_id = $id
                ORDER BY t.name ASC;
                """;
            tagCmd.Parameters.AddWithValue("$id", objectId);
            await using var reader = await tagCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                parts.Add(reader.GetString(0));
            }
        }

        await using (var valCmd = conn.CreateCommand())
        {
            valCmd.Transaction = tx;
            valCmd.CommandText = """
                SELECT COALESCE(fv.text_value, ''), COALESCE(fv.raw_text, ''), COALESCE(fv.unit_text, ''),
                       COALESCE(fv.date_value, ''), COALESCE(fc.label, '')
                FROM field_values fv
                LEFT JOIN field_choices fc ON fc.field_id = fv.field_id AND fc.id = fv.choice_id
                WHERE fv.object_id = $id;
                """;
            valCmd.Parameters.AddWithValue("$id", objectId);
            await using var reader = await valCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                for (int i = 0; i < 5; i++)
                {
                    string val = reader.GetString(i);
                    if (!string.IsNullOrWhiteSpace(val))
                    {
                        parts.Add(val);
                    }
                }
            }
        }

        await using (var multiCmd = conn.CreateCommand())
        {
            multiCmd.Transaction = tx;
            multiCmd.CommandText = """
                SELECT fc.label
                FROM field_value_choices fvc
                INNER JOIN field_choices fc ON fc.field_id = fvc.field_id AND fc.id = fvc.choice_id
                WHERE fvc.object_id = $id;
                """;
            multiCmd.Parameters.AddWithValue("$id", objectId);
            await using var reader = await multiCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string label = reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(label))
                {
                    parts.Add(label);
                }
            }
        }

        await using (var cmtCmd = conn.CreateCommand())
        {
            cmtCmd.Transaction = tx;
            cmtCmd.CommandText = "SELECT content FROM comments WHERE object_id = $id;";
            cmtCmd.Parameters.AddWithValue("$id", objectId);
            await using var reader = await cmtCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string content = reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(content))
                {
                    parts.Add(content);
                }
            }
        }

        await using (var refCmd = conn.CreateCommand())
        {
            refCmd.Transaction = tx;
            refCmd.CommandText = """
                SELECT COALESCE(f.name, e.title, ''), COALESCE(e.code, '')
                FROM object_field_refs ofr
                INNER JOIN objects target ON target.id = ofr.target_object_id
                LEFT JOIN files f ON f.object_id = target.id
                LEFT JOIN entities e ON e.object_id = target.id
                WHERE ofr.object_id = $id
                  AND target.record_status != 'trashed';
                """;
            refCmd.Parameters.AddWithValue("$id", objectId);
            await using var reader = await refCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                string targetName = reader.GetString(0);
                if (!string.IsNullOrWhiteSpace(targetName))
                {
                    parts.Add(targetName);
                }

                string targetCode = reader.GetString(1);
                if (!string.IsNullOrWhiteSpace(targetCode))
                {
                    parts.Add(targetCode);
                }
            }
        }

        return string.Join(' ', parts);
    }

    public static async Task RefreshExtraTextAsync(SqliteConnection conn, SqliteTransaction tx,
        long objectId, CancellationToken cancellationToken)
    {
        string extraText = await BuildExtraTextAsync(conn, tx, objectId, cancellationToken).ConfigureAwait(false);
        await using var updCmd = conn.CreateCommand();
        updCmd.Transaction = tx;
        updCmd.CommandText = """
            UPDATE search_documents
            SET extra_text = $extraText
            WHERE object_id = $id;
            """;
        updCmd.Parameters.AddWithValue("$extraText", extraText);
        updCmd.Parameters.AddWithValue("$id", objectId);
        await updCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task RefreshReferrerExtraTextsAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        long targetObjectId,
        CancellationToken cancellationToken)
    {
        var referrerIds = new List<long>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT DISTINCT object_id
                FROM object_field_refs
                WHERE target_object_id = $targetId;
                """;
            cmd.Parameters.AddWithValue("$targetId", targetObjectId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                referrerIds.Add(reader.GetInt64(0));
            }
        }

        foreach (long referrerId in referrerIds)
        {
            await RefreshExtraTextAsync(conn, tx, referrerId, cancellationToken).ConfigureAwait(false);
        }
    }
}
