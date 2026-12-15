using System.Security.Cryptography;
using SciFile.Core.Data;

namespace SciFile.Core.Projects;

internal static class ProjectIntegrity
{
    // FTS5 的外部内容一致性指令需要可写连接，只在隔离管理库上执行。
    internal static async Task VerifyAsync(string database, string covers, CancellationToken token)
    {
        await using var queue = new SqliteWriteQueue(new SqliteConnectionFactory(database, false, false));
        await queue.EnqueueHighAsync(async (db, tx, ct) =>
        {
            await using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO objects_fts(objects_fts,rank) VALUES('integrity-check',1);";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            cmd.CommandText = """
                SELECT o.id FROM objects o LEFT JOIN files f ON f.object_id=o.id
                LEFT JOIN search_documents s ON s.object_id=o.id
                WHERE s.object_id IS NULL OR s.summary<>o.summary OR
                      (o.kind='file' AND (f.object_id IS NULL OR s.name<>f.name OR s.display_path<>f.display_path))
                LIMIT 1;
                """;
            if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is long id)
                throw new InvalidDataException($"第 {id} 条记录的搜索结果与保存的内容不一致。");
            cmd.CommandText = """
                SELECT DISTINCT a.rel_path,a.sha256,a.size_bytes FROM cover_assets a
                JOIN object_covers c ON c.cover_id=a.id;
                """;
            await using var rows = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await rows.ReadAsync(ct).ConfigureAwait(false))
            {
                string file = rows.GetString(0);
                if (Path.GetFileName(file) != file || !ProjectLocationPlan.ValidRelative(file))
                    throw new InvalidDataException("封面位置无效。");
                string path = Path.Combine(covers, file);
                if (!File.Exists(path)) throw new InvalidDataException($"缺少自定义封面 {file}");
                await using var stream = File.OpenRead(path);
                if (stream.Length != rows.GetInt64(2) || !string.Equals(rows.GetString(1),
                    Convert.ToHexString(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false)), StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"自定义封面检查未通过 {file}");
            }
        }, token).ConfigureAwait(false);
    }
}
