using System.Threading.Channels;
using Microsoft.Data.Sqlite;

namespace SciFile.Core.Data;

/// <summary>
/// 双优先级单写队列。每项写入使用独立事务，关闭时处理完已经接收的写入。
/// </summary>
public sealed class SqliteWriteQueue : IAsyncDisposable
{
    private sealed record WriteWorkItem(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask> Action,
        TaskCompletionSource Completion,
        CancellationToken CancellationToken, bool MayChangeGraph);

    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly Channel<WriteWorkItem> _highPriority = CreateQueue();
    private readonly Channel<WriteWorkItem> _lowPriority = CreateQueue();
    private readonly Channel<byte> _wake = Channel.CreateBounded<byte>(1);
    private readonly Task _workerTask;
    private readonly TimeSpan _highCoalesceWindow;
    private int _pending;
    private long _committedRevision;
    private long _graphRevision;
    public long GraphRevision => Interlocked.Read(ref _graphRevision);
    private volatile bool _readOnly;
    private volatile bool _pauseUserWrites;
    internal bool UserWritesPaused => _pauseUserWrites;
    public void PauseUserWrites(bool value) => _pauseUserWrites = value;

    public SqliteWriteQueue(SqliteConnectionFactory connectionFactory, TimeSpan? highCoalesceWindow = null)
    {
        _connectionFactory = connectionFactory;
        _highCoalesceWindow = highCoalesceWindow ?? TimeSpan.Zero;
        _workerTask = Task.Run(ProcessLoopAsync);
    }

    private static Channel<WriteWorkItem> CreateQueue() =>
        Channel.CreateUnbounded<WriteWorkItem>(new UnboundedChannelOptions { SingleReader = true });

    /// <summary>
    /// 队列是否已排空且没有正在执行的事务。
    /// 因此这里同时计入「已取出但尚未提交完」的那一项，避免把正在跑的扫描当成空闲。
    /// </summary>
    public bool IsIdle => Volatile.Read(ref _pending) == 0;

    /// <summary>当前项目队列成功提交的事务数。仅用于会话内检测变更。</summary>
    public long CommittedRevision => Interlocked.Read(ref _committedRevision);

    /// <summary>归档项目以只读打开：拒绝一切写库，扫描和自动核对也会被挡下。</summary>
    public bool IsReadOnly => _readOnly;

    public void SetReadOnly(bool readOnly) => _readOnly = readOnly;

    public Task EnqueueHighAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask> action,
        CancellationToken cancellationToken = default)
        => EnqueueAsync(_highPriority, action, cancellationToken);

    // Only for fields and notes excluded from RelationGraphService. All other writes
    // remain graph-relevant, including unknown operations at either priority.
    internal Task EnqueueDetailOnlyAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask> action,
        CancellationToken cancellationToken = default)
        => EnqueueAsync(_highPriority, action, cancellationToken, mayChangeGraph: false);

    public Task EnqueueLowAsync(
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask> action,
        CancellationToken cancellationToken = default)
        => EnqueueAsync(_lowPriority, action, cancellationToken);

    private Task EnqueueAsync(
        Channel<WriteWorkItem> queue,
        Func<SqliteConnection, SqliteTransaction, CancellationToken, ValueTask> action,
        CancellationToken ct, bool mayChangeGraph = true)
    {
        if (ct.IsCancellationRequested)
        {
            return Task.FromCanceled(ct);
        }

        if (_readOnly)
        {
            return Task.FromException(new SciFile.Core.Projects.ProjectReadOnlyException());
        }

        if (_pauseUserWrites && ReferenceEquals(queue, _highPriority))
            return Task.FromException(new InvalidOperationException("正在核对项目，暂时无法编辑。"));

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // 无界通道的 Reader.Count 不受支持，排队量只能用显式计数跟踪：入队即计数，
        // 执行完（或被关闭丢弃）才销账，IsIdle 因此能覆盖「已取出但尚未提交完」的那一项。
        Interlocked.Increment(ref _pending);
        if (!queue.Writer.TryWrite(new WriteWorkItem(action, completion, ct, mayChangeGraph)))
        {
            Interlocked.Decrement(ref _pending);
            return Task.FromException(queue.Reader.Completion.Exception?.InnerException ?? new ChannelClosedException());
        }

        _wake.Writer.TryWrite(0);
        return completion.Task;
    }

    private async Task ProcessLoopAsync()
    {
        try
        {
            await using var connection = await _connectionFactory.CreateOpenConnectionAsync().ConfigureAwait(false);
            while (true)
            {
                if (_highPriority.Reader.TryPeek(out _))
                {
                    if (_highCoalesceWindow > TimeSpan.Zero)
                    {
                        await Task.Delay(_highCoalesceWindow).ConfigureAwait(false);
                    }

                    while (_highPriority.Reader.TryRead(out var high))
                    {
                        await ExecuteAsync(connection, high).ConfigureAwait(false);
                    }
                    continue;
                }

                if (_lowPriority.Reader.TryRead(out var low))
                {
                    await ExecuteAsync(connection, low).ConfigureAwait(false);
                    if (!_highPriority.Reader.TryPeek(out _) && !_lowPriority.Reader.TryPeek(out _))
                    {
                        await CheckpointWalIfNeededAsync(connection).ConfigureAwait(false);
                    }
                    continue;
                }

                if (_highPriority.Reader.Completion.IsCompleted && _lowPriority.Reader.Completion.IsCompleted)
                {
                    return;
                }

                await _wake.Reader.ReadAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _highPriority.Writer.TryComplete(ex);
            _lowPriority.Writer.TryComplete(ex);
            FailPending(_highPriority.Reader, ex);
            FailPending(_lowPriority.Reader, ex);
        }
    }

    private void FailPending(ChannelReader<WriteWorkItem> reader, Exception ex)
    {
        while (reader.TryRead(out var item))
        {
            Interlocked.Decrement(ref _pending);
            item.Completion.TrySetException(ex);
        }
    }

    private async Task ExecuteAsync(SqliteConnection connection, WriteWorkItem item)
    {
        CancellationToken ct = item.CancellationToken;
        try
        {
            ct.ThrowIfCancellationRequested();
            _connectionFactory.StorageGuard?.RequireCurrent();
            await using (var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false))
            {
                await item.Action(connection, transaction, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                _connectionFactory.StorageGuard?.RequireCurrent();
                // 提交开始后按实际数据库结果报告成功或失败。
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
                if (item.MayChangeGraph) Interlocked.Increment(ref _graphRevision);
                Interlocked.Increment(ref _committedRevision);
            }
            item.Completion.TrySetResult();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            item.Completion.TrySetCanceled(ct);
        }
        catch (Exception ex)
        {
            item.Completion.TrySetException(ex);
        }
        finally
        {
            Interlocked.Decrement(ref _pending);
        }
    }

    private async Task CheckpointWalIfNeededAsync(SqliteConnection connection)
    {
        try
        {
            if (_connectionFactory.StorageGuard?.IsCurrent() == false) return;
            var wal = new FileInfo(_connectionFactory.DatabasePath + "-wal");
            if (wal.Exists && wal.Length >= 4 * 1024 * 1024)
            {
                await using var cmd = connection.CreateCommand();
                cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
        }
        catch (IOException) { }
        catch (SqliteException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _highPriority.Writer.TryComplete();
        _lowPriority.Writer.TryComplete();
        _wake.Writer.TryWrite(0);
        await _workerTask.ConfigureAwait(false);
    }
}
