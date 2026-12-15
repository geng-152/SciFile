using Microsoft.Data.Sqlite;

namespace SciFile.Core.Data;

/// <summary>
/// SQLite 连接工厂，统一启用外键约束、WAL 模式与繁忙等待超时。
/// </summary>
public sealed class SqliteConnectionFactory
{
    private readonly string _connectionString;
    private readonly bool _createIfMissing;

    public SqliteConnectionFactory(string databasePath, bool pooling = true, bool createIfMissing = true, bool readOnly = false, bool immutable = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        DatabasePath = Path.GetFullPath(databasePath);
        _createIfMissing = !readOnly && createIfMissing;
        _readOnly = readOnly;

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = immutable && readOnly ? new Uri(DatabasePath).AbsoluteUri + "?immutable=1" : DatabasePath,
            Mode = readOnly ? SqliteOpenMode.ReadOnly : createIfMissing ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Pooling = pooling
        };
        _connectionString = builder.ToString();
    }

    private readonly bool _readOnly;
    internal bool CanCreate => _createIfMissing;
    public string DatabasePath { get; }
    public Projects.ProjectStorageGuard? StorageGuard { get; init; }

    public void ClearPool()
    {
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
    }

    public async Task<SqliteConnection> CreateOpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        StorageGuard?.RequireCurrent();
        string? dir = Path.GetDirectoryName(DatabasePath);
        if (_createIfMissing && !string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            if (_readOnly) return connection;
            await using var pragmaCmd = connection.CreateCommand();
            pragmaCmd.CommandText = """
                PRAGMA foreign_keys = ON;
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = FULL;
                PRAGMA busy_timeout = 5000;
                """;
            await pragmaCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            // 打开成功后，初始化也可能被取消。尚未交给调用方的连接由工厂负责释放。
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
