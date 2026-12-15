using System.IO;
using SciFile.Core.Domain;

namespace SciFile.Core.Scanning;

public enum WatcherEventKind
{
    Created,
    Changed,
    Deleted,
    Renamed
}

/// <summary>只授权本轮观测。后续路径事件、超时、断线或溢出立即撤销该证据。</summary>
public sealed class SaveEvidence
{
    private readonly Func<DateTimeOffset> _clock;
    private volatile bool _invalid;
    internal SaveEvidence(long sequence, DateTimeOffset at, bool complete, bool continuous, Func<DateTimeOffset> clock)
    {
        Sequence = sequence;
        At = at;
        Complete = complete;
        Continuous = continuous;
        _clock = clock;
    }

    public long Sequence { get; }
    public DateTimeOffset At { get; }
    public bool Complete { get; }
    public bool Continuous { get; }
    internal void Invalidate() => _invalid = true;

    public bool Allows(bool editing)
    {
        TimeSpan age = _clock() - At;
        return !_invalid && age >= TimeSpan.Zero && age <= SafeSaveTracker.SafeSaveWindow &&
               (Complete || (Continuous && editing));
    }
}

public sealed class SafeSaveTracker
{
    public static readonly TimeSpan SafeSaveWindow = TimeSpan.FromSeconds(1);
    private readonly Func<DateTimeOffset> _clock;
    private readonly object _gate = new();
    private readonly List<EventEntry> _events = [];
    private readonly Dictionary<string, SaveEvidence> _issued = new(StringComparer.Ordinal);
    private long _sequence;
    private DateTimeOffset _nextPrune;

    private sealed record EventEntry(WatcherEventKind Kind, string Path, string? Old, DateTimeOffset At, long Sequence);

    public SafeSaveTracker(Func<DateTimeOffset>? clock = null)
        => _clock = clock ?? (() => DateTimeOffset.UtcNow);

    public void RecordCreated(string path) => Record(WatcherEventKind.Created, path, null);
    public void RecordChanged(string path) => Record(WatcherEventKind.Changed, path, null);
    public void RecordDeleted(string path) => Record(WatcherEventKind.Deleted, path, null);
    public void RecordRenamed(string oldPath, string path) => Record(WatcherEventKind.Renamed, path, oldPath);

    // A gap invalidates all outstanding observations. A tracker belongs to one workspace.
    public void ClearRoot(string rootKey)
    {
        lock (_gate)
        {
            foreach (var proof in _issued.Values) proof.Invalidate();
            _issued.Clear();
            _events.Clear();
            _delivered.Clear();
        }
    }

    private readonly Dictionary<string, long> _delivered = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, SaveEvidence> Consume(string directory)
    {
        string dir = PathNormalizer.ToPathKey(directory);
        var result = new Dictionary<string, SaveEvidence>(StringComparer.Ordinal);
        lock (_gate)
        {
            Prune(_clock());
            var interrupted = new HashSet<string>(StringComparer.Ordinal);
            foreach (EventEntry entry in _events)
            {
                if (entry.Old is not null) interrupted.Add(entry.Old);
                if (entry.Kind == WatcherEventKind.Deleted) interrupted.Add(entry.Path);
            }
            // Windows 移走整目录时可能不逐一报告子文件移走。
            for (string? ancestor = dir; ancestor is not null; ancestor = Path.GetDirectoryName(ancestor))
                if (interrupted.Contains(ancestor)) return result;
            foreach (var group in _events.Where(e => PathNormalizer.ToParentDirKey(e.Path) == dir)
                         .GroupBy(e => e.Path, StringComparer.Ordinal))
            {
                string target = group.Key;
                EventEntry last = group.Last();
                if (_delivered.GetValueOrDefault(target) >= last.Sequence) continue;
                _delivered[target] = last.Sequence;
                var rename = group.LastOrDefault(e => e.Kind == WatcherEventKind.Renamed);
                bool continuous = !interrupted.Contains(target);
                bool complete = rename is not null && IsComplete(rename);
                if (!complete && !continuous) continue;
                var proof = new SaveEvidence(last.Sequence, last.At, complete, continuous, _clock);
                _issued[target] = result[target] = proof;
            }
        }
        return result;
    }

    private bool IsComplete(EventEntry rename)
    {
        string target = rename.Path;
        if (rename.Old is not { } temp || temp == target ||
            PathNormalizer.ToParentDirKey(temp) != PathNormalizer.ToParentDirKey(target)) return false;

        // Arrival order is significant even when all callbacks have the same timestamp.
        EventEntry? created = null, written = null, departure = null;
        foreach (EventEntry e in _events)
        {
            if (e == rename) continue;
            if (e.Path == target || e.Old == target)
            {
                if (e.Kind == WatcherEventKind.Changed) continue;
                if (e.Sequence > rename.Sequence || written is null || departure is not null) return false;
                if (e.Kind == WatcherEventKind.Deleted || e.Old == target) departure = e;
                else return false;
            }
            if (e.Sequence >= rename.Sequence) continue;
            if (e.Old == temp || e.Path == temp && e.Kind != WatcherEventKind.Changed)
            {
                created = e.Kind == WatcherEventKind.Created ? e : null;
                written = null;
            }
            else if (e.Path == temp && created is not null) written = e;
        }
        if (written is null || departure is not null && written.Sequence > departure.Sequence) return false;
        if (departure is null)
        {
            // A bare rename of an unrelated newly written document is not a replace operation.
            return temp.StartsWith(target + ".", StringComparison.Ordinal) &&
                   Path.GetExtension(temp) is ".tmp" or ".temp";
        }
        if (departure.Kind == WatcherEventKind.Deleted) return true;
        return PathNormalizer.ToParentDirKey(departure.Path) == PathNormalizer.ToParentDirKey(target) &&
               _events.Any(e => e.Sequence > rename.Sequence && e.Path == departure.Path &&
                                e.Kind == WatcherEventKind.Deleted);
    }

    private void Record(WatcherEventKind kind, string path, string? old)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string key = PathNormalizer.ToPathKey(path);
        string? oldKey = string.IsNullOrWhiteSpace(old) ? null : PathNormalizer.ToPathKey(old);
        lock (_gate)
        {
            DateTimeOffset now = _clock();
            if (now >= _nextPrune) Prune(now);
            if (_issued.Remove(key, out var proof)) proof.Invalidate();
            if (oldKey is not null && _issued.Remove(oldKey, out proof)) proof.Invalidate();
            string? departed = kind == WatcherEventKind.Deleted ? key : oldKey;
            if (departed is not null)
            {
                string prefix = departed + Path.DirectorySeparatorChar;
                foreach (var pair in _issued)
                    if (pair.Key.StartsWith(prefix, StringComparison.Ordinal)) pair.Value.Invalidate();
            }
            _events.Add(new(kind, key, oldKey, now, ++_sequence));
        }
    }

    private void Prune(DateTimeOffset now)
    {
        DateTimeOffset cutoff = now - SafeSaveWindow;
        _nextPrune = now.AddMilliseconds(250);
        _events.RemoveAll(e =>
        {
            if (e.At >= cutoff) return false;
            if (_delivered.GetValueOrDefault(e.Path) == e.Sequence)
            {
                _delivered.Remove(e.Path);
                _issued.Remove(e.Path);
            }
            return true;
        });
    }
}
