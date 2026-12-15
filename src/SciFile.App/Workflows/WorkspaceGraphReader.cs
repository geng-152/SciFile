using SciFile.Core.Domain;

namespace SciFile.App.Workflows;

// 由工作区的 UI 线程调度。所有视口共享一次读取，切换选区只取消显示请求。
internal sealed class WorkspaceGraphReader(
    Func<long> committedRevision, Func<Task<RelationGraphSnapshot>> read, TimeProvider clock)
{
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromMilliseconds(500);
    private long _startedAt;
    private long _revision;

    public Task<RelationGraphSnapshot>? Current { get; private set; }

    // 失败也记住本次版本，避免在同一错误上不断重试。手动刷新可随时重试。
    public bool HasChanges => _revision != committedRevision();
    public bool IsDue => Current is null || (Current.IsCompleted && HasChanges &&
        clock.GetElapsedTime(_startedAt) >= MinimumInterval);

    public Task<RelationGraphSnapshot> ReadAsync(bool refresh)
    {
        if (Current is not null && (!Current.IsCompleted || (!refresh && !IsDue))) return Current;

        // 只认读开始前的提交。读取期间的新提交由下一次检查统一补读。
        _revision = committedRevision();
        _startedAt = clock.GetTimestamp();
        return Current = read();
    }
}
