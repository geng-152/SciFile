using System.Reflection;
using Microsoft.Data.Sqlite;

namespace SciFile.Core.Data;

/// <summary>
/// 按编号执行内嵌 SQLite 建表与迁移脚本，保证幂等与失败回滚。
/// </summary>
public sealed partial class DatabaseMigrator
{
    private const string InitialMigrationId = "001_init";
    private const string FileMtimeMigrationId = "002_file_mtime_precision";
    private const string Phase2CoreMigrationId = "003_phase2_core";
    private const string FieldTypesAndRangesMigrationId = "004_field_types_and_ranges";
    private const string DefaultIgnoreRulesV2MigrationId = "005_default_ignore_rules_v2";
    private const string ProjectRelPathMigrationId = "006_project_rel_path";
    private const string FileIdentityMigrationId = "007_file_identity";
    private const string CharacterizationKindMigrationId = "008_characterization_kind";
    private const string DerivationAutoAckMigrationId = "009_derivation_auto_ack";
    private static readonly string[] UpgradeMigrations = [FileMtimeMigrationId, Phase2CoreMigrationId, FieldTypesAndRangesMigrationId, DefaultIgnoreRulesV2MigrationId, ProjectRelPathMigrationId, FileIdentityMigrationId, CharacterizationKindMigrationId, DerivationAutoAckMigrationId];

    private readonly SqliteConnectionFactory _connectionFactory;

    public DatabaseMigrator(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task MigrateAsync(CancellationToken cancellationToken = default, bool keepUpgradeCopy = true)
    {
        if (!_connectionFactory.CanCreate && !await InspectAsync(_connectionFactory.DatabasePath, cancellationToken).ConfigureAwait(false)) return;
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        await using (var createMigrationsCmd = connection.CreateCommand())
        {
            createMigrationsCmd.CommandText = """
                CREATE TABLE IF NOT EXISTS schema_migrations (
                    version TEXT PRIMARY KEY,
                    applied_at INTEGER NOT NULL
                );
                """;
            await createMigrationsCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        bool existingLibrary = await HasMigrationAsync(connection, InitialMigrationId, cancellationToken).ConfigureAwait(false);
        if (!existingLibrary)
        {
            if (!_connectionFactory.CanCreate) throw new InvalidDataException("项目的整理信息不完整，无法继续打开。");
            await RunMigrationAsync(connection, InitialMigrationId, disableForeignKeysDuringMigration: false, cancellationToken).ConfigureAwait(false);
        }

        var pending = new List<string>();
        foreach (string version in UpgradeMigrations)
        {
            if (!await HasMigrationAsync(connection, version, cancellationToken).ConfigureAwait(false))
            {
                pending.Add(version);
            }
        }

        if (pending.Count == 0)
        {
            return;
        }

        if (existingLibrary && keepUpgradeCopy)
        {
            string backupPath = $"{_connectionFactory.DatabasePath}.pre-upgrade-{Guid.NewGuid():N}";
            await using var backup = new SqliteConnection(
                new SqliteConnectionStringBuilder { DataSource = backupPath, Pooling = false }.ToString());
            await backup.OpenAsync(cancellationToken).ConfigureAwait(false);
            connection.BackupDatabase(backup);
            await using var journal = backup.CreateCommand();
            journal.CommandText = "PRAGMA journal_mode = DELETE;";
            await journal.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (string version in pending)
        {
            bool rebuildsTables = version is Phase2CoreMigrationId or FieldTypesAndRangesMigrationId or CharacterizationKindMigrationId;
            await RunMigrationAsync(connection, version, rebuildsTables, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<bool> HasMigrationAsync(SqliteConnection connection, string version, CancellationToken ct)
    {
        await using var check = connection.CreateCommand();
        check.CommandText = "SELECT 1 FROM schema_migrations WHERE version = $version;";
        check.Parameters.AddWithValue("$version", version);
        return await check.ExecuteScalarAsync(ct).ConfigureAwait(false) is long;
    }

    private static async Task RunMigrationAsync(
        SqliteConnection connection,
        string version,
        bool disableForeignKeysDuringMigration,
        CancellationToken cancellationToken)
    {
        string rawSql = await LoadEmbeddedSqlAsync($"SciFile.Core.Data.Migrations.{version}.sql").ConfigureAwait(false);
        // PRAGMA synchronous/journal_mode cannot be changed inside a transaction; SqliteConnectionFactory sets them on open.
        string sql = string.Join('\n', rawSql
            .Split('\n')
            .Where(line => !line.TrimStart().StartsWith("PRAGMA ", StringComparison.OrdinalIgnoreCase)));

        if (disableForeignKeysDuringMigration)
        {
            await using var fkOff = connection.CreateCommand();
            fkOff.CommandText = "PRAGMA foreign_keys = OFF;";
            await fkOff.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        try
        {
            await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await using var execCmd = connection.CreateCommand();
                execCmd.Transaction = transaction;
                execCmd.CommandText = sql;
                await using (var reader = await execCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false))
                    {
                    }
                }

                if (version == InitialMigrationId)
                {
                    await SeedDefaultIgnoreRulesAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                }
                else if (version == Phase2CoreMigrationId)
                {
                    await SeedDefaultFavoriteCollectionAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                }

                await using (var fkCheck = connection.CreateCommand())
                {
                    fkCheck.Transaction = transaction;
                    fkCheck.CommandText = "PRAGMA foreign_key_check;";
                    await using var fkReader = await fkCheck.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    if (await fkReader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        throw new InvalidOperationException("项目升级时发现部分信息指向了不存在的记录。已停止升级，请保留原项目并检查备份。");
                    }
                }

                await using var recordCmd = connection.CreateCommand();
                recordCmd.Transaction = transaction;
                recordCmd.CommandText = "INSERT INTO schema_migrations (version, applied_at) VALUES ($version, $appliedAt);";
                recordCmd.Parameters.AddWithValue("$version", version);
                recordCmd.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                await recordCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                await transaction.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            if (disableForeignKeysDuringMigration)
            {
                await using var fkOn = connection.CreateCommand();
                fkOn.CommandText = "PRAGMA foreign_keys = ON;";
                await fkOn.ExecuteNonQueryAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    private static async Task SeedDefaultFavoriteCollectionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT OR IGNORE INTO collections (guid, kind, parent_id, name, description, sort_order, created_at, updated_at)
            VALUES ($guid, 'favorite', NULL, '收藏夹', '个人收藏快捷清单', 0, $now, $now);
            """;
        cmd.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
        cmd.Parameters.AddWithValue("$now", now);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task SeedDefaultIgnoreRulesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        string[] defaults =
        [
            ".git",
            "node_modules",
            "__pycache__",
            ".venv",
            "venv",
            "$RECYCLE.BIN",
            "System Volume Information",
            "~$*",
            "*.tmp"
        ];

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (string rule in defaults)
        {
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                INSERT OR IGNORE INTO ignore_rules (rule_type, rule_key, note, is_enabled, created_at)
                VALUES ('default', $key, 'Built-in default ignore rule', 1, $now);
                """;
            cmd.Parameters.AddWithValue("$key", rule);
            cmd.Parameters.AddWithValue("$now", now);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task<string> LoadEmbeddedSqlAsync(string resourceName)
    {
        Assembly assembly = typeof(DatabaseMigrator).Assembly;
        await using Stream stream = assembly.GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException("安装文件不完整，无法升级项目。请重新安装 SciFile。");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync().ConfigureAwait(false);
    }
}
