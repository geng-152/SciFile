using Microsoft.Data.Sqlite;

namespace SciFile.Core.Scanning;

/// <summary>
/// files 保留原文件身份。待确认的磁盘身份仅随单写连接暂存，与对应扫描事务一起回滚。
/// 重开后由扫描重新观测，不能根据文件名或大小猜测身份。
/// </summary>
internal static class ReplacementObservation
{
    internal static async Task EnsureAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TEMP TABLE IF NOT EXISTS observed_replacements(
                object_id INTEGER PRIMARY KEY, revision INTEGER NOT NULL, identity TEXT NOT NULL);
            """;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal static async Task<string?> ReadAsync(SqliteConnection conn, SqliteTransaction tx,
        long id, long revision, CancellationToken ct)
    {
        await EnsureAsync(conn, tx, ct).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT identity FROM temp.observed_replacements WHERE object_id=$id AND revision=$revision;
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$revision", revision);
        return await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
    }

    internal static async Task SaveAsync(SqliteConnection conn, SqliteTransaction tx,
        long id, long revision, string identity, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR REPLACE INTO temp.observed_replacements(object_id, revision, identity)
            VALUES ($id, $revision, $identity);
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$revision", revision);
        cmd.Parameters.AddWithValue("$identity", identity);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
