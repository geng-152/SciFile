using Microsoft.Data.Sqlite;

namespace SciFile.Core.Data;

public sealed partial class DatabaseMigrator
{
    // 只读打开现有库，不运行创建语句或切换日志模式。返回是否有待执行的合法升级。
    public static Task<bool> InspectAsync(string path, CancellationToken ct = default, bool full = false, bool immutable = false)
        => InspectCoreAsync(path, ct, full, immutable, null);

    internal static async Task<bool> InspectCoreAsync(string path, CancellationToken ct, bool full, bool immutable,
        Func<Task>? inspectCurrentSnapshot)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Length == 0 || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException($"项目的整理信息缺失、为空或指向了其他位置，已停止打开。\n{path}");

        try
        {
            var factory = new SqliteConnectionFactory(path, pooling: false, readOnly: true, immutable: immutable);
            await using var db = await factory.CreateOpenConnectionAsync(ct).ConfigureAwait(false);
            await using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT version FROM schema_migrations ORDER BY version;";
            string[] expected = [InitialMigrationId, .. UpgradeMigrations];
            int count = 0;
            await using (var rows = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
            {
                while (await rows.ReadAsync(ct).ConfigureAwait(false))
                {
                    string version = rows.IsDBNull(0) ? "" : rows.GetString(0);
                    if (version.Length >= 3 && int.TryParse(version.Split('_')[0], out int number) && number > expected.Length)
                        throw new InvalidDataException($"此项目由较新版本保存，请先更新 SciFile 后再打开。\n{path}");
                    if (count == expected.Length || version != expected[count++])
                        throw new InvalidDataException($"项目的升级记录不完整或顺序异常，请保留原项目并检查备份。\n{path}");
                }
            }
            if (count == 0) throw new InvalidDataException($"项目缺少升级记录，请检查项目文件夹是否完整。\n{path}");

            string[] required = [
                "app_meta", "objects", "files", "scan_roots", "ignore_rules", "settings", "field_definitions",
                "field_choices", "field_values", "field_value_choices", "templates", "template_fields", "tags",
                "object_tags", "comments", "file_links", "cover_assets", "object_covers", "search_documents",
                "objects_fts", "trg_objects_bd", "trg_objects_ai", "trg_objects_au", "trg_files_ai", "trg_files_au",
                "trg_search_documents_extra_bu", "trg_search_documents_extra_au", "ux_files_active_path"
            ];
            if (count >= 3) required = [.. required, "entities", "object_field_refs", "object_derivations",
                "collections", "collection_items", "trg_entities_ai", "trg_entities_au"];

            cmd.CommandText = "SELECT name FROM sqlite_schema;";
            var names = new HashSet<string>(StringComparer.Ordinal);
            await using (var rows = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                while (await rows.ReadAsync(ct).ConfigureAwait(false)) names.Add(rows.GetString(0));
            var missing = required.Except(names).ToArray();
            if (missing.Length > 0)
                throw new InvalidDataException($"项目的整理信息不完整。请检查项目文件夹是否复制完整，或从备份打开。\n{path}");

            string columns = "object_id,display_path,path_key,parent_dir_key,name,name_key,ext,size_bytes,mtime_utc,file_status,revision";
            if (count >= 2) columns += ",mtime_utc_ticks";
            if (count >= 6) columns += ",project_rel_path";
            if (count >= 7) columns += ",file_identity,identity_changed";
            cmd.CommandText = $"SELECT {columns} FROM files LIMIT 0; SELECT id,guid,kind,summary,record_status FROM objects LIMIT 0;";
            if (count >= 9) cmd.CommandText += " SELECT auto_acknowledged FROM object_derivations LIMIT 0;";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            // Only a locked, current-format database can be read by both checks.
            // Wait for both even on failure so the caller can safely release the source.
            if (immutable && count == expected.Length && inspectCurrentSnapshot != null)
            {
                var snapshot = Task.Run(inspectCurrentSnapshot, ct);
                await Task.WhenAll(CheckIntegrityAsync(), snapshot).ConfigureAwait(false);
            }
            else await CheckIntegrityAsync().ConfigureAwait(false);
            return count < expected.Length;

            async Task CheckIntegrityAsync()
            {
                cmd.CommandText = full ? "PRAGMA integrity_check;" : "PRAGMA quick_check(1);";
                if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not "ok")
                    throw new InvalidDataException($"项目的整理信息可能已损坏，无法通过检查。\n{path}");
                cmd.CommandText = "PRAGMA foreign_key_check;";
                if (await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null)
                    throw new InvalidDataException($"部分整理信息指向了不存在的记录。\n{path}");
            }
        }
        catch (SqliteException ex)
        {
            throw new InvalidDataException($"无法读取整理信息，文件可能已损坏或不完整。请保留原文件夹，尝试打开解压后的备份。\n{path}", ex);
        }
    }
}
