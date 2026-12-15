using Microsoft.Data.Sqlite;
using SciFile.Core.Domain;

namespace SciFile.Core.Projects;

internal static class ProjectDatabasePaths
{
    internal static async ValueTask EnsureScanRootAsync(SqliteConnection conn, SqliteTransaction tx, string root, CancellationToken ct)
    {
        string display = PathNormalizer.NormalizeDisplayPath(root);
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM scan_roots WHERE id <> (
                SELECT id FROM scan_roots ORDER BY (root_path_key = $key) DESC, (entry_type = 'dir') DESC, id LIMIT 1
            );
            UPDATE scan_roots
            SET entry_type = 'dir', root_path = $path, root_path_key = $key, include_subdirs = 1, is_enabled = 1
            WHERE root_path <> $path OR root_path_key <> $key OR entry_type <> 'dir' OR include_subdirs <> 1 OR is_enabled <> 1;
            INSERT INTO scan_roots (guid, entry_type, root_path, root_path_key, include_subdirs, is_enabled, created_at)
            SELECT $guid, 'dir', $path, $key, 1, 1, $now WHERE NOT EXISTS (SELECT 1 FROM scan_roots);
            """;
        cmd.Parameters.AddWithValue("$path", display);
        cmd.Parameters.AddWithValue("$key", PathNormalizer.ToPathKey(display));
        cmd.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
        cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal static async Task RewriteIgnoreRulesAsync(SqliteConnection conn, SqliteTransaction tx, string oldRoot,
        string newRoot, CancellationToken ct)
    {
        string oldKey = PathNormalizer.ToPathKey(oldRoot);
        if (oldKey == PathNormalizer.ToPathKey(newRoot)) return;
        string oldPrefix = oldKey.TrimEnd('\\') + "\\";
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE ignore_rules SET rule_key = $newPrefix || substr(rule_key, length($oldPrefix) + 1)
            WHERE rule_type = 'exact_path' AND substr(rule_key, 1, length($oldPrefix)) = $oldPrefix;
            """;
        cmd.Parameters.AddWithValue("$oldPrefix", oldPrefix);
        cmd.Parameters.AddWithValue("$newPrefix", PathNormalizer.ToPathKey(newRoot).TrimEnd('\\') + "\\");
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
