namespace SciFile.Core.Scanning;

/// <summary>
/// 编辑期连续更新跟踪：勾选后按 30 分钟滑动有效期自动沿用原记录；支持手动结束，并在关闭、移走、缺失或冲突时自动结束。
/// </summary>
public sealed class EditingSessionTracker
{
    public static readonly TimeSpan DefaultDuration = TimeSpan.FromMinutes(30);

    private readonly Func<DateTimeOffset> _clock;
    private readonly TimeSpan _duration;
    private readonly object _gate = new();
    private readonly Dictionary<long, DateTimeOffset> _expirations = new();

    public EditingSessionTracker(Func<DateTimeOffset>? clock = null, TimeSpan? duration = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _duration = duration ?? DefaultDuration;
    }

    public void Enable(IEnumerable<long> objectIds)
    {
        lock (_gate)
        {
            DateTimeOffset expiresAt = _clock() + _duration;
            foreach (long id in objectIds)
            {
                if (id > 0) _expirations[id] = expiresAt;
            }
        }
    }

    public void Disable(IEnumerable<long> objectIds)
    {
        lock (_gate)
        {
            foreach (long id in objectIds)
            {
                _expirations.Remove(id);
            }
        }
    }

    public bool IsActive(long objectId)
    {
        lock (_gate)
        {
            return IsActiveLocked(objectId, _clock());
        }
    }

    public int CountActive(IEnumerable<long> objectIds)
    {
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            int count = 0;
            foreach (long id in objectIds.Distinct())
            {
                if (IsActiveLocked(id, now)) count++;
            }
            return count;
        }
    }

    public bool Renew(long objectId)
    {
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            if (!IsActiveLocked(objectId, now)) return false;
            _expirations[objectId] = now + _duration;
            return true;
        }
    }

    public void End(long objectId)
    {
        lock (_gate)
        {
            _expirations.Remove(objectId);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _expirations.Clear();
        }
    }

    private bool IsActiveLocked(long objectId, DateTimeOffset now)
    {
        if (!_expirations.TryGetValue(objectId, out DateTimeOffset expiresAt)) return false;
        if (expiresAt <= now)
        {
            _expirations.Remove(objectId);
            return false;
        }
        return true;
    }
}
