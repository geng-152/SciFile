using System.Collections.Concurrent;
using System.IO;
using SciFile.Core.Domain;
using SciFile.Core.Projects;

namespace SciFile.Core.Scanning;

/// <summary>文件夹内的变化。创建、移走和改名可能只通知顶层，须同时核对相应的子树。</summary>
public sealed record DirectoryChange(string Directory, IReadOnlySet<string> ChangedChildren,
    IReadOnlyDictionary<string, SaveEvidence> Evidence);

/// <summary>
/// 文件系统监听服务：每 250ms 按路径合并并交给扫描器，队列上限 10,000；支持断线目录定期探活重连与缓冲区溢出自动登记全量增量重扫。
/// </summary>
public sealed class WorkspaceWatcherService : IDisposable
{
    public const int MaxPendingPaths = 10_000;
    private static readonly TimeSpan DebounceWindow = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan OfflineProbeInterval = TimeSpan.FromSeconds(10);

    private readonly Dictionary<string, FileSystemWatcher> _watchers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ScanRootEntry> _desiredRoots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, byte> _offlineRootKeys = new(StringComparer.Ordinal);
    private sealed record PendingPath(string DisplayPath, bool Structural);
    private readonly ConcurrentDictionary<string, PendingPath> _pendingPaths = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ScanRootEntry> _pendingOverflowRescans = new(StringComparer.Ordinal);
    private readonly SafeSaveTracker _safeSaveTracker;
    private readonly Timer _flushTimer;
    private readonly Timer _probeTimer;
    private int _isFlushing;
    private int _isProbing;

    public event Func<DirectoryChange, Task>? DirectoryChanged;
    public event Action? ContinuityLost;
    public event Action<string>? WatcherOverflowed;
    public event Action<string>? WatcherUnavailable;
    public event Func<ScanRootEntry, Task>? OverflowRescanRequested;
    public event Func<ScanRootEntry, Task>? RootReconnected;

    private bool _disposed;
    public int ActiveWatcherCount { get { lock (_desiredRoots) return _watchers.Count; } }

    public int OfflineRootCount => _offlineRootKeys.Count;

    public WorkspaceWatcherService(SafeSaveTracker? safeSaveTracker = null)
    {
        _safeSaveTracker = safeSaveTracker ?? new SafeSaveTracker();
        _flushTimer = new Timer(_ => _ = FlushAsync(), null, DebounceWindow, DebounceWindow);
        _probeTimer = new Timer(_ => _ = ProbeOfflineRootsAsync(), null, OfflineProbeInterval, OfflineProbeInterval);
    }

    public void UpdateWatchedRoots(IEnumerable<ScanRootEntry> roots)
    {
        var enabledDirs = roots
            .Where(r => r.IsEnabled && r.EntryType == "dir")
            .ToDictionary(r => r.RootPathKey, r => r, StringComparer.Ordinal);

        lock (_desiredRoots)
        {
            if (_disposed) return;
            _desiredRoots.Clear();
            foreach (var kv in enabledDirs)
            {
                _desiredRoots[kv.Key] = kv.Value;
            }
            UpdateWatchers(enabledDirs);
        }
    }

    private void UpdateWatchers(Dictionary<string, ScanRootEntry> enabledDirs)
    {
        foreach (string offlineKey in _offlineRootKeys.Keys.ToArray())
        {
            if (!enabledDirs.ContainsKey(offlineKey))
            {
                _offlineRootKeys.TryRemove(offlineKey, out _);
            }
        }

        foreach (string existingKey in _watchers.Keys.ToList())
        {
            if (!enabledDirs.TryGetValue(existingKey, out ScanRootEntry? root) ||
                !Directory.Exists(PathNormalizer.ToLongPath(root.RootPath)))
            {
                _safeSaveTracker.ClearRoot(existingKey);
                ContinuityLost?.Invoke();
                _watchers[existingKey].Dispose();
                _watchers.Remove(existingKey);
                if (enabledDirs.ContainsKey(existingKey))
                {
                    _offlineRootKeys.TryAdd(existingKey, 0);
                    WatcherUnavailable?.Invoke(enabledDirs[existingKey].RootPath);
                }
            }
        }

        foreach ((string key, ScanRootEntry root) in enabledDirs)
        {
            if (!Directory.Exists(PathNormalizer.ToLongPath(root.RootPath)))
            {
                if (_offlineRootKeys.TryAdd(key, 0)) WatcherUnavailable?.Invoke(root.RootPath);
                continue;
            }

            if (TryAttachWatcher(key, root)) _offlineRootKeys.TryRemove(key, out _);
        }
    }

    private bool TryAttachWatcher(string key, ScanRootEntry root)
    {
        if (_watchers.TryGetValue(key, out FileSystemWatcher? existing))
        {
            if (existing.IncludeSubdirectories != root.IncludeSubdirs)
            {
                existing.IncludeSubdirectories = root.IncludeSubdirs;
            }
            return true;
        }

        FileSystemWatcher? watcher = null;
        try
        {
            string managementKey = PathNormalizer.ToPathKey(Path.Combine(root.RootPath, ProjectLayout.ManagementDirectoryName));
            watcher = new FileSystemWatcher(root.RootPath)
            {
                IncludeSubdirectories = root.IncludeSubdirs,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                InternalBufferSize = 64 * 1024
            };

            watcher.Created += (_, e) => EnqueueEvent(WatcherEventKind.Created, e.FullPath, null, managementKey);
            watcher.Changed += (_, e) => EnqueueEvent(WatcherEventKind.Changed, e.FullPath, null, managementKey);
            watcher.Deleted += (_, e) => EnqueueEvent(WatcherEventKind.Deleted, e.FullPath, null, managementKey);
            watcher.Renamed += (_, e) =>
            {
                EnqueueRenamed(e.OldFullPath, e.FullPath, managementKey);
            };
            watcher.Error += (_, error) =>
            {
                lock (_desiredRoots)
                {
                    if (!_watchers.TryGetValue(key, out var active) || active != watcher) return;
                    if (error.GetException() is InternalBufferOverflowException)
                        MarkOverflowForPath(root.RootPath);
                    else MarkOffline(root, watcher);
                }
            };

            _watchers[key] = watcher;
            watcher.EnableRaisingEvents = true;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
                                   or System.ComponentModel.Win32Exception)
        {
            MarkOffline(root, watcher);
            return false;
        }
    }

    private void MarkOffline(ScanRootEntry root, FileSystemWatcher? watcher)
    {
        _watchers.Remove(root.RootPathKey);
        watcher?.Dispose();
        _safeSaveTracker.ClearRoot(root.RootPathKey);
        ContinuityLost?.Invoke();
        if (_offlineRootKeys.TryAdd(root.RootPathKey, 0)) WatcherUnavailable?.Invoke(root.RootPath);
    }

    private void EnqueueEvent(WatcherEventKind kind, string fullPath, string? oldFullPath, string managementKey)
    {
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            return;
        }

        string key = PathNormalizer.ToPathKey(fullPath);
        if (IsUnderManagementDir(key, managementKey)) return;

        if (_pendingPaths.Count >= MaxPendingPaths)
        {
            MarkOverflowForPath(fullPath);
            return;
        }

        switch (kind)
        {
            case WatcherEventKind.Created:
                _safeSaveTracker.RecordCreated(key);
                break;
            case WatcherEventKind.Changed:
                _safeSaveTracker.RecordChanged(key);
                break;
            case WatcherEventKind.Deleted:
                _safeSaveTracker.RecordDeleted(key);
                break;
            case WatcherEventKind.Renamed when !string.IsNullOrWhiteSpace(oldFullPath):
                string oldKey = PathNormalizer.ToPathKey(oldFullPath);
                if (!IsUnderManagementDir(oldKey, managementKey))
                {
                    _safeSaveTracker.RecordRenamed(oldKey, key);
                }
                break;
        }

        // Continuous writes must not postpone the first scan indefinitely.
        var pending = new PendingPath(fullPath, kind != WatcherEventKind.Changed);
        _pendingPaths.AddOrUpdate(key, pending, (_, prior) => prior.Structural && !pending.Structural ? prior : pending);
    }

    private void EnqueueRenamed(string oldFullPath, string newFullPath, string managementKey)
    {
        if (!string.IsNullOrWhiteSpace(oldFullPath))
        {
            string oldKey = PathNormalizer.ToPathKey(oldFullPath);
            if (!IsUnderManagementDir(oldKey, managementKey))
            {
                if (_pendingPaths.Count >= MaxPendingPaths)
                {
                    MarkOverflowForPath(oldFullPath);
                    return;
                }
                _pendingPaths[oldKey] = new PendingPath(oldFullPath, true);
                if (IsUnderManagementDir(PathNormalizer.ToPathKey(newFullPath), managementKey))
                    _safeSaveTracker.RecordDeleted(oldKey);
            }
        }

        EnqueueEvent(WatcherEventKind.Renamed, newFullPath, oldFullPath, managementKey);
    }

    private static bool IsUnderManagementDir(string key, string managementKey) =>
        key.StartsWith(managementKey, StringComparison.Ordinal) &&
        (key.Length == managementKey.Length || key[managementKey.Length] == '\\');

    private void MarkOverflowForPath(string path)
    {
        ScanRootEntry? matchedRoot = ResolveOwningRoot(path);
        string reportPath = matchedRoot?.RootPath ?? PathNormalizer.NormalizeDisplayPath(path);
        string key = matchedRoot?.RootPathKey ?? PathNormalizer.ToPathKey(reportPath);
        _safeSaveTracker.ClearRoot(key);
        ContinuityLost?.Invoke();

        if (matchedRoot is not null)
        {
            _pendingOverflowRescans[key] = matchedRoot;
        }

        WatcherOverflowed?.Invoke(reportPath);
    }

    private ScanRootEntry? ResolveOwningRoot(string fullPath)
    {
        string key = PathNormalizer.ToPathKey(fullPath);
        lock (_desiredRoots)
        {
            ScanRootEntry? best = null;
            foreach (ScanRootEntry root in _desiredRoots.Values)
            {
                if (string.Equals(key, root.RootPathKey, StringComparison.Ordinal) ||
                    (key.StartsWith(root.RootPathKey.TrimEnd('\\') + "\\", StringComparison.Ordinal)))
                {
                    if (best is null || root.RootPathKey.Length > best.RootPathKey.Length)
                    {
                        best = root;
                    }
                }
            }
            return best;
        }
    }

    private async Task ProbeOfflineRootsAsync()
    {
        if (Interlocked.Exchange(ref _isProbing, 1) == 1)
        {
            return;
        }

        try
        {
            if (_offlineRootKeys.IsEmpty)
            {
                return;
            }

            List<ScanRootEntry> reconnected = new();
            lock (_desiredRoots)
            {
                foreach (string key in _offlineRootKeys.Keys.ToArray())
                {
                    if (_desiredRoots.TryGetValue(key, out ScanRootEntry? root) &&
                        Directory.Exists(PathNormalizer.ToLongPath(root.RootPath)))
                    {
                        if (TryAttachWatcher(key, root))
                        {
                            _offlineRootKeys.TryRemove(key, out _);
                            reconnected.Add(root);
                        }
                    }
                }
            }

            if (RootReconnected is not null)
            {
                foreach (ScanRootEntry root in reconnected)
                {
                    await RootReconnected.Invoke(root).ConfigureAwait(false);
                }
            }
        }
        catch
        {
        }
        finally
        {
            Interlocked.Exchange(ref _isProbing, 0);
        }
    }

    private async Task FlushAsync()
    {
        if (Interlocked.Exchange(ref _isFlushing, 1) == 1)
        {
            return;
        }

        try
        {
            var affectedDirs = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (string pathKey in _pendingPaths.Keys)
            {
                if (_pendingPaths.TryRemove(pathKey, out var pending))
                {
                    // 子项改名通常还产生多层目录时间戳通知，避免重复枚举上级目录。
                    if (!pending.Structural && Directory.Exists(PathNormalizer.ToLongPath(pending.DisplayPath))) continue;
                    string? parent = Path.GetDirectoryName(pending.DisplayPath);
                    if (!string.IsNullOrEmpty(parent))
                    {
                        if (!affectedDirs.TryGetValue(parent, out var children))
                            affectedDirs[parent] = children = new(StringComparer.Ordinal);
                        if (pending.Structural) children.Add(pathKey);
                    }
                }
            }

            if (DirectoryChanged is { } changed)
            {
                // 同一批的父级已覆盖整棵子树时，只扫一次。仍收集各层的保存证据。
                var batches = new Dictionary<string, Dictionary<string, SaveEvidence>>(StringComparer.OrdinalIgnoreCase);
                foreach (string dir in affectedDirs.Keys)
                {
                    string scope = dir;
                    for (string? path = dir; Path.GetDirectoryName(path) is { } parent; path = parent)
                        if (affectedDirs.TryGetValue(parent, out var keys) && keys.Contains(PathNormalizer.ToPathKey(path)))
                            scope = parent;
                    if (!batches.TryGetValue(scope, out var evidence))
                        batches[scope] = evidence = new(StringComparer.Ordinal);
                    foreach (var pair in _safeSaveTracker.Consume(dir)) evidence[pair.Key] = pair.Value;
                }
                foreach (var (dir, evidence) in batches)
                {
                    if (ResolveOwningRoot(dir)?.IncludeSubdirs == false) affectedDirs[dir].Clear();
                    await changed(new DirectoryChange(dir, affectedDirs[dir], evidence)).ConfigureAwait(false);
                }
            }

            foreach (string overflowKey in _pendingOverflowRescans.Keys.ToArray())
            {
                if (_pendingOverflowRescans.TryRemove(overflowKey, out ScanRootEntry? root) && OverflowRescanRequested is not null)
                {
                    await OverflowRescanRequested.Invoke(root).ConfigureAwait(false);
                }
            }
        }
        catch
        {
        }
        finally
        {
            Interlocked.Exchange(ref _isFlushing, 0);
        }
    }

    public void Dispose()
    {
        _flushTimer.Dispose();
        _probeTimer.Dispose();
        lock (_desiredRoots)
        {
            _disposed = true;
            _desiredRoots.Clear();
            foreach (FileSystemWatcher watcher in _watchers.Values) watcher.Dispose();
            _watchers.Clear();
        }
    }
}
