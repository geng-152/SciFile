using System.Text.Json;
using Microsoft.Data.Sqlite;
using SciFile.Core.Data;

namespace SciFile.Core.Services;

public sealed record ExternalAppConfig(
    string Name,
    string ExecutablePath,
    string ArgumentsTemplate = "\"{path}\"",
    string Extensions = "*");

/// <summary>
/// 应用设置服务：持久化主题、窗口布局、排序、外部应用、表格列与最近备份导出目录等运行配置（随数据库备份一同保存）。
/// 旧的 backup_mirror_dir / auto_backup_* 键自 2026-12 备份 zip 化起不再读写，残留在库中无害。
/// </summary>
public sealed class SettingsService
{
    public const string ThemeModeKey = "theme_mode";
    public const string WindowLayoutKey = "window_layout";
    public const string BrowseSortKey = "browse_sort";
    public const string BackupLastExportDirKey = "backup_last_export_dir";
    public const string ExternalAppsKey = "external_apps";
    public const string TableColumnFieldIdsKey = "table_column_field_ids";
    public const string TableOptionalColumnsKey = "table_optional_columns";

    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteWriteQueue _writeQueue;

    public SettingsService(SqliteConnectionFactory connectionFactory, SqliteWriteQueue writeQueue)
    {
        _connectionFactory = connectionFactory;
        _writeQueue = writeQueue;
    }

    public Task<string?> GetStringAsync(string key, CancellationToken cancellationToken = default)
        => GetJsonAsync<string?>(key, cancellationToken);

    public Task SetStringAsync(string key, string? value, CancellationToken cancellationToken = default)
        => SetJsonAsync(key, value, cancellationToken);

    public async Task<T?> GetJsonAsync<T>(string key, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value_json FROM settings WHERE key = $key;";
        cmd.Parameters.AddWithValue("$key", key);
        string? json = (string?)await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrEmpty(json))
        {
            return default;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(json);
        }
        catch
        {
            return default;
        }
    }

    public async Task SetJsonAsync<T>(string key, T value, CancellationToken cancellationToken = default)
    {
        if (_writeQueue.UserWritesPaused) return;
        string json = JsonSerializer.Serialize(value);
        await _writeQueue.EnqueueHighAsync(async (conn, tx, ct) =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO settings (key, value_json, updated_at)
                VALUES ($key, $val, $now)
                ON CONFLICT(key) DO UPDATE SET
                    value_json = excluded.value_json,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$key", key);
            cmd.Parameters.AddWithValue("$val", json);
            cmd.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }, cancellationToken).ConfigureAwait(false);
    }
}
