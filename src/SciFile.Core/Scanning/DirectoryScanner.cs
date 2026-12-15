using System.Globalization;
using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SciFile.Core.Data;
using SciFile.Core.Domain;
using SciFile.Core.Projects;
using SciFile.Core.Search;
using SciFile.Core.Services;

namespace SciFile.Core.Scanning;

public sealed record ScanProgressReport(
    int ScannedFiles,
    int AddedCount,
    int UpdatedCount,
    int ReadFailedCount,
    int SkippedReparseCount,
    string CurrentDirectory,
    int SkippedNestedProjectsCount = 0);

/// <summary>在后台核对目录和登记的单个文件，按短事务提交实际观测到的变化。</summary>
public sealed class DirectoryScanner
{
    private sealed record DiskSnapshot(string DisplayPath, string PathKey, long? Size, DateTime? LastWrite, FileAccessStatus Status, string? RelPath = null, string? Identity = null);

    private sealed record KnownFile(
        long Id, string PathKey, long? Size, long? Seconds, long? Ticks, string Status, string RecordStatus, long Revision,
        string? Identity, bool IdentityChanged, string DisplayPath);

    private sealed record PendingUpdate(KnownFile File, DiskSnapshot? Disk, string Status, bool Changed,
        bool Moved = false, bool IdentityChanged = false, SaveEvidence? Adoption = null);

    private readonly SqliteConnectionFactory _connectionFactory;
    private readonly SqliteWriteQueue _writeQueue;
    private readonly ProjectLayout? _layout;
    private readonly IReadOnlyList<string> _selfExcludedDirs;
    private readonly string? _projectRoot;
    private readonly int _batchSize;
    internal WindowsVolume? ScanVolume { get; init; }
    private readonly EditingSessionTracker? _editingSessions;
    private readonly DerivationService? _derivationService;
    internal Func<DirectoryInfo, IEnumerable<FileSystemInfo>> EnumerateEntries { get; init; } =
        directory => directory.EnumerateFileSystemInfos();

    private readonly SemaphoreSlim _scanGate = new(1);

    public DirectoryScanner(
        SqliteConnectionFactory connectionFactory,
        SqliteWriteQueue writeQueue,
        IEnumerable<string>? selfExcludedDirs = null,
        int batchSize = 250,
        string? projectRoot = null,
        EditingSessionTracker? editingSessions = null,
        DerivationService? derivationService = null)
    {
        _connectionFactory = connectionFactory;
        _writeQueue = writeQueue;
        _selfExcludedDirs = selfExcludedDirs?.ToArray() ?? [];
        _batchSize = Math.Clamp(batchSize, 50, 500);
        _projectRoot = string.IsNullOrWhiteSpace(projectRoot)
            ? null
            : PathNormalizer.NormalizeDisplayPath(projectRoot);
        ScanVolume = FileIdentity.ScanVolume(_projectRoot);
        _editingSessions = editingSessions;
        _layout = _projectRoot is null ? null : ProjectLayout.ForRoot(_projectRoot);
        _derivationService = derivationService;
    }

    public Task<RefreshSummary> RefreshDirectoryAsync(string directoryPath, bool includeSubdirectories = true,
        bool highPriority = false, bool clearChangedStatus = false, CancellationToken cancellationToken = default,
        IProgress<ScanProgressReport>? progress = null, IReadOnlyDictionary<string, SaveEvidence>? evidence = null,
        bool allowAutoAcknowledge = true) =>
        RunScanAsync((result, ct) => ScanDirectoryAsync(directoryPath, includeSubdirectories, highPriority,
            clearChangedStatus, result, progress, evidence, ct), cancellationToken, allowAutoAcknowledge);

    public Task<RefreshSummary> RefreshSingleFilesAsync(IReadOnlyList<string> filePaths,
        bool highPriority = false, bool clearChangedStatus = false, CancellationToken cancellationToken = default) =>
        RunScanAsync((result, ct) => ScanSinglesAsync(filePaths, highPriority, clearChangedStatus, result, ct), cancellationToken);

    public async Task<RefreshSummary> RefreshChangesAsync(DirectoryChange change, CancellationToken cancellationToken = default)
    {
        Task<RefreshSummary> ScanAsync() => RunScanAsync((result, ct) => ScanDirectoryAsync(change.Directory,
            false, false, false, result, null, change.Evidence, ct, change.ChangedChildren), cancellationToken);

        var result = await ScanAsync().ConfigureAwait(false);
        if (!result.IsCancelled && result.FailedDirectory is { } failed && _projectRoot is not null &&
            !failed.Equals(_projectRoot, StringComparison.OrdinalIgnoreCase) && IsConfirmedMissing(failed))
        {
            // 枚举期间又有移动，只重试一次，权限错误不按缺失处理。
            var retry = await ScanAsync().ConfigureAwait(false);
            return retry with
            {
                AddedCount = result.AddedCount + retry.AddedCount,
                UpdatedCount = result.UpdatedCount + retry.UpdatedCount,
                MissingCount = result.MissingCount + retry.MissingCount,
                IgnoredCleanedCount = result.IgnoredCleanedCount + retry.IgnoredCleanedCount
            };
        }
        return result;
    }

    private sealed class ScanProgress
    {
        public bool AllowAutoAcknowledge;
        public int ScannedFiles;
        public int Added;
        public int Updated;
        public int Missing;
        public int SkippedTrashed;
        public int ReadFailed;
        public int SkippedReparse;
        public int SkippedNestedProjects;
        public int IgnoredCleaned;
        public int IgnoredKept;
        public bool EnumerationCompleted = true;
        public string? FailedDirectory;
        public int FailedDirectoryCount;
        public string? FirstFailedFile;

        public void DirectoryFailed(string path)
        {
            FailedDirectory ??= path;
            FailedDirectoryCount++;
            EnumerationCompleted = false;
        }
    }

    private async Task<RefreshSummary> RunScanAsync(Func<ScanProgress, CancellationToken, Task> scan, CancellationToken ct, bool allowAutoAcknowledge = true)
    {
        var result = new ScanProgress { AllowAutoAcknowledge = allowAutoAcknowledge };
        bool cancelled = false;
        try
        {
            await _scanGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await Task.Run(() => scan(result, ct), ct).ConfigureAwait(false);
            }
            finally
            {
                _scanGate.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            cancelled = true;
        }

        return new RefreshSummary(result.Added, result.Updated, result.Missing, result.SkippedTrashed, result.ReadFailed,
            result.EnumerationCompleted && !cancelled, cancelled, result.SkippedReparse, result.IgnoredCleaned, result.IgnoredKept,
            result.SkippedNestedProjects, result.FailedDirectory, result.FailedDirectoryCount, result.FirstFailedFile);
    }

    private async Task ScanDirectoryAsync(string directoryPath, bool includeSubdirectories, bool highPriority,
        bool clearChangedStatus, ScanProgress result, IProgress<ScanProgressReport>? progress,
        IReadOnlyDictionary<string, SaveEvidence>? evidence, CancellationToken ct, IReadOnlySet<string>? changedChildren = null)
    {
        string root = PathNormalizer.NormalizeDisplayPath(directoryPath);
        if (changedChildren is not null && _projectRoot is not null)
        {
            // 上一次的子目录通知可能迟于整目录移出。改从可枚举的父级核实缺失。
            while (!root.Equals(_projectRoot, StringComparison.OrdinalIgnoreCase) &&
                   IsInProjectScope(root) && IsConfirmedMissing(root))
            {
                changedChildren = new HashSet<string>(StringComparer.Ordinal) { PathNormalizer.ToPathKey(root) };
                root = Path.GetDirectoryName(root)!;
            }
        }
        if (!IsInProjectScope(root))
            throw new InvalidOperationException($"扫描位置不在项目的科研文件范围内：{root}");
        string rootKey = PathNormalizer.ToPathKey(root);
        ScanIgnoreMatcher ignore;
        Dictionary<string, KnownFile> known;
        bool rootIgnored;
        await using (var connection = await _connectionFactory.CreateOpenConnectionAsync(ct).ConfigureAwait(false))
        {
            ignore = await ScanIgnoreMatcher.LoadAsync(connection, _selfExcludedDirs, ct).ConfigureAwait(false);
            if (!CanScanDirectory(root, ignore, result)) return;
            // 目录移出后无法再从磁盘判断原类型。对创建、删除和改名两端按路径索引
            // 取子树原有记录，普通写入仍然只查父目录。SQLite BINARY 中 ] 紧跟 \。
            const string changedScope = """
                (f.parent_dir_key = $scope OR f.object_id IN (
                    SELECT child.object_id FROM json_each($children) AS c CROSS JOIN files child
                    WHERE child.path_key >= c.value || '\' AND child.path_key < c.value || ']'
                      AND child.file_status != 'detached' AND child.path_key IS NOT NULL))
                """;
            await using var query = CreateKnownFilesQuery(connection, includeSubdirectories
                ? "(f.parent_dir_key = $scope OR f.parent_dir_key LIKE $prefix ESCAPE '\\')"
                : changedChildren is { Count: > 0 } ? changedScope : "f.parent_dir_key = $scope", rootKey);
            if (includeSubdirectories)
            {
                query.Parameters.AddWithValue("$prefix", FileQueryFilterBuilder.BuildDirPrefixLikePattern(rootKey));
            }
            else if (changedChildren is { Count: > 0 })
            {
                if (changedChildren.Any(key => PathNormalizer.ToParentDirKey(key) != rootKey))
                    throw new ArgumentException("监测范围与文件夹不一致。", nameof(changedChildren));
                query.Parameters.AddWithValue("$children", JsonSerializer.Serialize(changedChildren));
            }
            known = await ReadKnownFilesAsync(query, ct).ConfigureAwait(false);
            rootIgnored = ignore.ShouldIgnoreDirectory(rootKey, Path.GetFileName(root));
        }

        if (_editingSessions is not null && changedChildren is { Count: > 0 })
        {
            // 移出又移回可能落在同一批。即使最终路径和身份未变，目录内的编辑期也已中断。
            foreach (KnownFile file in known.Values)
            {
                if (!_editingSessions.IsActive(file.Id)) continue;
                if (Path.GetDirectoryName(file.PathKey) != rootKey ||
                    (changedChildren.Contains(file.PathKey) && evidence?.ContainsKey(file.PathKey) != true))
                    _editingSessions.End(file.Id);
            }
        }

        if (rootIgnored)
        {
            // 根目录本身命中忽略规则：不枚举磁盘，范围内已有记录直接按忽略清理语义处置。
            await CleanupIgnoredRecordsAsync(
                known.Values.Where(file => file.RecordStatus != "trashed").ToList(), result, ct).ConfigureAwait(false);
            return;
        }

        var seen = new HashSet<string>(known.Count, StringComparer.Ordinal);
        string moveScope = _projectRoot ?? root;
        var skippedDirs = new List<string>();
        var ignoredDirs = new List<string>();
        var inserts = new List<DiskSnapshot>();
        var updates = new List<PendingUpdate>();
        var stack = new Stack<string>();
        // Batch only the independent disk reads of a full reconciliation.
        // Consumption, editing evidence, missing checks and all writes stay ordered.
        var pending = new List<(string Display, string Key, FileInfo? Entry)>(128);
        var snapshots = new DiskSnapshot[128];
        var options = new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct };
        bool batchReads = known.Count >= 2000 && includeSubdirectories && changedChildren is null && evidence is null;
        stack.Push(root);
        while (stack.TryPop(out string? current))
        {
            ct.ThrowIfCancellationRequested();
            string longDirectory = PathNormalizer.ToLongPath(current);
            try
            {
                FileAttributes attributes = File.GetAttributes(longDirectory);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    skippedDirs.Add(PathNormalizer.ToPathKey(current));
                    result.SkippedReparse++;
                    continue;
                }
                if ((attributes & FileAttributes.Directory) == 0)
                {
                    continue;
                }

                foreach (FileSystemInfo entry in EnumerateEntries(new DirectoryInfo(longDirectory)))
                {
                    ct.ThrowIfCancellationRequested();
                    string display = PathNormalizer.NormalizeDisplayPath(entry.FullName);
                    string key = display.ToLowerInvariant();
                    if (entry is DirectoryInfo)
                    {
                        if (!includeSubdirectories && current == root && changedChildren?.Contains(key) != true)
                        {
                            continue;
                        }
                        if (ignore.ShouldIgnoreDirectory(key, entry.Name))
                        {
                            skippedDirs.Add(key);
                            ignoredDirs.Add(key);
                        }
                        else if (ScanIgnoreMatcher.IsReparsePoint(entry))
                        {
                            skippedDirs.Add(key);
                            result.SkippedReparse++;
                        }
                        else if (ProjectLayout.HasManagementDirectory(display))
                        {
                            // 子目录本身是一个项目：不纳入外层项目，也不把它标记成缺失或忽略。
                            skippedDirs.Add(key);
                            result.SkippedNestedProjects++;
                        }
                        else
                        {
                            stack.Push(display);
                        }
                        continue;
                    }

                    if (ScanIgnoreMatcher.IsReparsePoint(entry))
                    {
                        result.SkippedReparse++;
                        seen.Add(key);
                        continue;
                    }

                    if (ignore.ShouldIgnoreFile(key, entry.Name))
                    {
                        seen.Add(key);
                        continue;
                    }

                    seen.Add(key);
                    pending.Add((display, key, entry as FileInfo));
                    if (!batchReads || pending.Count == snapshots.Length) await ReadPendingAsync().ConfigureAwait(false);
                }
            }
            catch (FileNotFoundException) when (_projectRoot is null) { }
            catch (DirectoryNotFoundException) when (_projectRoot is null) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result.DirectoryFailed(current);
            }
            await ReadPendingAsync().ConfigureAwait(false);

            async Task ReadPendingAsync()
            {
                int count = pending.Count;
                if (count == 0) return;
                void Read(int i)
                {
                    var entry = pending[i];
                    snapshots[i] = ReadDiskFile(entry.Display, entry.Key, entry.Entry, RelativePathFor(entry.Display));
                }
                if (count >= 16) Parallel.For(0, count, options, Read);
                else for (int i = 0; i < count; i++) Read(i);
                pending.Clear();
                for (int i = 0; i < count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var disk = snapshots[i];
                    result.ScannedFiles++;
                    known.TryGetValue(disk.PathKey, out KnownFile? file);
                    CollectObservation(disk, file, inserts, updates, result, clearChangedStatus, evidence, _editingSessions);
                    if (inserts.Count + updates.Count >= _batchSize)
                    {
                        await FlushAsync(inserts, updates, highPriority, result, ct, moveScope).ConfigureAwait(false);
                        progress?.Report(new ScanProgressReport(result.ScannedFiles, result.Added, result.Updated, result.ReadFailed, result.SkippedReparse, current, result.SkippedNestedProjects));
                    }
                    else if (result.ScannedFiles % 100 == 0)
                    {
                        progress?.Report(new ScanProgressReport(result.ScannedFiles, result.Added, result.Updated, result.ReadFailed, result.SkippedReparse, current, result.SkippedNestedProjects));
                    }
                }
            }
        }

        if (_projectRoot is not null && result.FailedDirectory != root && !Directory.Exists(PathNormalizer.ToLongPath(root)))
        {
            result.DirectoryFailed(root);
        }
        var ignoredKnown = new List<KnownFile>();
        if (result.EnumerationCompleted)
        {
            foreach (KnownFile file in known.Values)
            {
                ct.ThrowIfCancellationRequested();
                bool matchesIgnore = ignore.ShouldIgnoreFile(file.PathKey, Path.GetFileName(file.PathKey)) ||
                    ignoredDirs.Any(dir => file.PathKey.StartsWith(dir.TrimEnd('\\') + "\\", StringComparison.Ordinal));
                if (matchesIgnore)
                {
                    if (file.RecordStatus != "trashed")
                    {
                        ignoredKnown.Add(file);
                    }
                    continue;
                }

                if (!seen.Contains(file.PathKey) &&
                    !skippedDirs.Any(dir => file.PathKey.StartsWith(dir.TrimEnd('\\') + "\\", StringComparison.Ordinal)))
                {
                    CollectMissing(file, updates);
                    if (inserts.Count + updates.Count >= _batchSize)
                    {
                        await FlushAsync(inserts, updates, highPriority, result, ct, moveScope).ConfigureAwait(false);
                    }
                }
            }
        }

        await FlushAsync(inserts, updates, highPriority, result, ct, moveScope).ConfigureAwait(false);
        await CleanupIgnoredRecordsAsync(ignoredKnown, result, ct).ConfigureAwait(false);
        progress?.Report(new ScanProgressReport(result.ScannedFiles, result.Added, result.Updated, result.ReadFailed, result.SkippedReparse, root, result.SkippedNestedProjects));
    }

    private async Task ScanSinglesAsync(IReadOnlyList<string> paths, bool highPriority, bool clearChangedStatus,
        ScanProgress result, CancellationToken ct)
    {
        if (_projectRoot is not null && !Directory.Exists(PathNormalizer.ToLongPath(_projectRoot)))
        {
            result.DirectoryFailed(_projectRoot);
            return;
        }
        var updates = new List<PendingUpdate>();
        var inserts = new List<DiskSnapshot>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        await using var connection = await _connectionFactory.CreateOpenConnectionAsync(ct).ConfigureAwait(false);
        foreach (string raw in paths)
        {
            ct.ThrowIfCancellationRequested();
            string display = PathNormalizer.NormalizeDisplayPath(raw);
            if (!IsInProjectScope(display) || !CanScanDirectory(Path.GetDirectoryName(display)!, null, result)) continue;
            string key = PathNormalizer.ToPathKey(display);
            if (!seen.Add(key))
            {
                continue;
            }

            await using var query = CreateKnownFilesQuery(connection, "f.path_key = $scope", key);
            Dictionary<string, KnownFile> known = await ReadKnownFilesAsync(query, ct).ConfigureAwait(false);
            if (known.TryGetValue(key, out KnownFile? file))
            {
                CollectObservation(ReadDiskFile(display, key, relPath: RelativePathFor(display)), file, inserts, updates, result, clearChangedStatus, null, _editingSessions);
                if (updates.Count >= _batchSize)
                {
                    await FlushAsync(inserts, updates, highPriority, result, ct).ConfigureAwait(false);
                }
            }
        }

        await FlushAsync(inserts, updates, highPriority, result, ct).ConfigureAwait(false);
    }

    private DiskSnapshot ReadDiskFile(string display, string key, FileInfo? entry = null, string? relPath = null)
    {
        try
        {
            string path = PathNormalizer.ToLongPath(display);
            FileInfo info = entry ?? new FileInfo(path);
            const FileAttributes cloudPlaceholder = FileAttributes.Offline | (FileAttributes)0x00040000 | (FileAttributes)0x00400000;
            if ((info.Attributes & cloudPlaceholder) != 0)
            {
                string? observed = FileIdentity.TryRead(display);
                return observed is null ? new DiskSnapshot(display, key, null, null, FileAccessStatus.ReadFailed, relPath)
                    : new DiskSnapshot(display, key, info.Length, info.LastWriteTimeUtc, FileAccessStatus.Accessible, relPath, observed);
            }

            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var metadata = FileIdentity.ReadMetadata(handle, ScanVolume);
            if (OperatingSystem.IsWindows() && metadata.Identity == null)
                return new DiskSnapshot(display, key, null, null, FileAccessStatus.ReadFailed, relPath);
            return new DiskSnapshot(display, key, metadata.Length, metadata.LastWrite, FileAccessStatus.Accessible, relPath, metadata.Identity);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new DiskSnapshot(display, key, null, null, FileAccessStatus.Missing, relPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new DiskSnapshot(display, key, null, null, FileAccessStatus.ReadFailed, relPath);
        }
    }

    private bool IsInProjectScope(string path) =>
        _projectRoot is null || (ProjectNestingRules.IsSameOrInside(path, _projectRoot) &&
            !ProjectNestingRules.IsSameOrInside(path, Path.Combine(_projectRoot, ProjectLayout.ManagementDirectoryName)));

    // 监测可从任意深度进入，必须像从根扫描一样先检查上层目录。
    private bool CanScanDirectory(string directory, ScanIgnoreMatcher? ignore, ScanProgress? result)
    {
        if (_projectRoot is null) return true;
        string current = _projectRoot;
        foreach (string name in Path.GetRelativePath(_projectRoot, directory).Split(Path.DirectorySeparatorChar))
        {
            if (name == ".") continue;
            current = Path.Combine(current, name);
            if (ProjectNestingRules.IsManagementDirectoryName(name) ||
                (!current.Equals(directory, StringComparison.OrdinalIgnoreCase) &&
                 ignore?.ShouldIgnoreDirectory(PathNormalizer.ToPathKey(current), name) == true)) return false;
            try
            {
                if ((File.GetAttributes(PathNormalizer.ToLongPath(current)) & FileAttributes.ReparsePoint) != 0)
                {
                    if (result is not null) result.SkippedReparse++;
                    return false;
                }
            }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
            {
                // 同一文件移到新路径后，旧目录也可能不再存在。
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                result?.DirectoryFailed(current);
                return false;
            }
            if (ProjectLayout.HasManagementDirectory(current))
            {
                if (result is not null) result.SkippedNestedProjects++;
                return false;
            }
        }
        return true;
    }

    private string? RelativePathFor(string displayPath) =>
        _layout?.TryGetRelativePath(displayPath);

    private static void CollectObservation(DiskSnapshot disk, KnownFile? file, List<DiskSnapshot> inserts,
        List<PendingUpdate> updates, ScanProgress result, bool clearChangedStatus = false,
        IReadOnlyDictionary<string, SaveEvidence>? evidence = null, EditingSessionTracker? editingSessions = null)
    {
        if (file?.RecordStatus == "trashed")
        {
            result.SkippedTrashed++;
            return;
        }
        if (disk.Status == FileAccessStatus.Missing)
        {
            if (file is not null)
            {
                CollectMissing(file, updates);
            }
            return;
        }

        if (disk.Status == FileAccessStatus.ReadFailed)
        {
            result.ReadFailed++;
            result.FirstFailedFile ??= disk.DisplayPath;
            if (file is null)
            {
                inserts.Add(disk);
            }
            else if (file.Status != "read_failed")
            {
                updates.Add(new PendingUpdate(file, disk, "read_failed", Changed: false));
            }
            return;
        }

        if (file is null)
        {
            inserts.Add(disk);
            return;
        }

        long seconds = new DateTimeOffset(disk.LastWrite!.Value).ToUnixTimeSeconds();
        bool stable = FileIdentity.Reliable(disk.Identity) && FileIdentity.Reliable(file.Identity);
        bool firstReadable = file.Status == "read_failed" && file.Identity is null && file.Ticks is null;
        bool identityChanged = !firstReadable && (disk.Identity != file.Identity ||
            (!stable && (file.Status is "missing" or "read_failed" || file.Size != disk.Size || file.Ticks != disk.LastWrite.Value.Ticks)));
        SaveEvidence? proof = evidence?.GetValueOrDefault(file.PathKey);
        bool adoptIdentity = stable && identityChanged && !file.IdentityChanged &&
                             file.Status is "accessible" or "changed" &&
                             proof?.Allows(editingSessions?.IsActive(file.Id) == true) == true;
        bool markIdentityChanged = file.IdentityChanged || (identityChanged && !adoptIdentity);
        bool changed = (identityChanged && !file.IdentityChanged) || file.Size != disk.Size || file.Seconds != seconds ||
                       (file.Ticks is long prior && prior != disk.LastWrite.Value.Ticks);
        bool clearStaleChanged = clearChangedStatus && file.Status == "changed";
        if (changed || markIdentityChanged || file.Ticks is null || file.Status is "missing" or "read_failed" || clearStaleChanged ||
            file.DisplayPath != disk.DisplayPath)
        {
            string status = changed || markIdentityChanged || file.Status == "changed"
                ? (clearChangedStatus && !markIdentityChanged && !file.IdentityChanged ? "accessible" : "changed")
                : "accessible";
            updates.Add(new PendingUpdate(file, disk, status, changed, IdentityChanged: markIdentityChanged, Adoption: adoptIdentity ? proof : null));
        }
    }

    private static void CollectMissing(KnownFile file, List<PendingUpdate> updates)
    {
        if (file.RecordStatus != "trashed" && file.Status != "missing")
        {
            updates.Add(new PendingUpdate(file, null, "missing", Changed: false));
        }
    }

    /// <summary>
    /// 忽略规则命中处置：仅删除扫描自动产生、无任何用户数据（简介/属性值/标签/评论/关联/封面）的记录；
    /// 含用户数据的记录保留并由调用方计入提示。磁盘原文件一律不动。
    /// </summary>
    private async Task CleanupIgnoredRecordsAsync(List<KnownFile> candidates, ScanProgress result, CancellationToken ct)
    {
        foreach (KnownFile[] batch in candidates.Chunk(_batchSize))
        {
            ct.ThrowIfCancellationRequested();
            string[] keys = batch.Select(file => file.PathKey).ToArray();
            string[] names = keys.Select((_, index) => "$k" + index.ToString(CultureInfo.InvariantCulture)).ToArray();
            int deleted = 0;

            async ValueTask WriteAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken token)
            {
                await using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = $"""
                    DELETE FROM objects WHERE id IN (
                        SELECT f.object_id
                        FROM files f JOIN objects o ON o.id = f.object_id
                        WHERE f.path_key IN ({string.Join(", ", names)})
                          AND o.kind = 'file' AND o.record_status != 'trashed'
                          AND NOT ({FileRecordProtection.HasUserData})
                    ) RETURNING id;
                    """;
                for (int i = 0; i < keys.Length; i++)
                {
                    cmd.Parameters.AddWithValue(names[i], keys[i]);
                }

                await using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
                while (await reader.ReadAsync(token).ConfigureAwait(false))
                {
                    deleted++;
                }
            }

            await _writeQueue.EnqueueLowAsync(WriteAsync, ct).ConfigureAwait(false);
            result.IgnoredCleaned += deleted;
            result.IgnoredKept += keys.Length - deleted;
        }
    }

    private static SqliteCommand CreateKnownFilesQuery(SqliteConnection conn, string scopeCondition, string scope)
    {
        SqliteCommand cmd = conn.CreateCommand();
        cmd.CommandText = $"""
            SELECT f.object_id, f.path_key, f.size_bytes, f.mtime_utc, f.mtime_utc_ticks, f.file_status, o.record_status, f.revision,
                   f.file_identity, f.identity_changed, f.display_path
            FROM files f JOIN objects o ON o.id = f.object_id
            WHERE f.file_status != 'detached' AND f.path_key IS NOT NULL AND {scopeCondition};
            """;
        cmd.Parameters.AddWithValue("$scope", scope);
        return cmd;
    }

    private static async Task<Dictionary<string, KnownFile>> ReadKnownFilesAsync(SqliteCommand cmd, CancellationToken ct)
    {
        var known = new Dictionary<string, KnownFile>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            KnownFile file = ReadKnownFile(reader);
            known.Add(file.PathKey, file);
        }
        return known;
    }

    private static KnownFile ReadKnownFile(SqliteDataReader reader)
    {
        return new KnownFile(reader.GetInt64(0), reader.GetString(1), ReadOptional(2), ReadOptional(3), ReadOptional(4),
            reader.GetString(5), reader.GetString(6), reader.GetInt64(7), reader.IsDBNull(8) ? null : reader.GetString(8),
            reader.GetInt64(9) != 0, reader.GetString(10));

        long? ReadOptional(int index) => reader.IsDBNull(index) ? null : reader.GetInt64(index);
    }

    private async Task FlushAsync(List<DiskSnapshot> inserts, List<PendingUpdate> updates, bool highPriority,
        ScanProgress result, CancellationToken ct, string? moveScope = null)
    {
        if (inserts.Count + updates.Count == 0)
        {
            return;
        }

        int added = 0;
        int updated = 0;
        int missing = 0;
        var advancedTargets = _derivationService is null || !result.AllowAutoAcknowledge ? null : new List<ChangedTargetObservation>();
        async ValueTask WriteAsync(SqliteConnection conn, SqliteTransaction tx, CancellationToken token)
        {
            foreach (DiskSnapshot item in inserts)
            {
                if (moveScope is not null && await TryMoveKnownFileAsync(conn, tx, item, moveScope, token).ConfigureAwait(false))
                {
                    updated++;
                }
                else if (await InsertAsync(conn, tx, item, token).ConfigureAwait(false))
                {
                    added++;
                }
            }

            foreach (PendingUpdate update in updates)
            {
                (bool ok, bool finalIdentityChanged) = await UpdateAsync(conn, tx, update, token).ConfigureAwait(false);
                if (ok)
                {
                    if (update.Status == "missing")
                    {
                        missing++;
                    }
                    else
                    {
                        updated++;
                        if (advancedTargets is not null &&
                            !update.Moved &&
                            !finalIdentityChanged &&
                            !update.File.IdentityChanged &&
                            update.File.RecordStatus != "trashed" &&
                            update.Status is "accessible" or "changed" &&
                            update.File.Ticks is long priorTicks &&
                            update.Disk?.LastWrite is DateTime newWrite &&
                            newWrite.Ticks > priorTicks)
                        {
                            advancedTargets.Add(new ChangedTargetObservation(update.File.Id, priorTicks, newWrite.Ticks));
                        }
                    }
                }
            }
        }

        await (highPriority ? _writeQueue.EnqueueHighAsync(WriteAsync, ct) : _writeQueue.EnqueueLowAsync(WriteAsync, ct))
            .ConfigureAwait(false);
        if (advancedTargets is { Count: > 0 } && _derivationService is not null)
        {
            await _derivationService.AutoAcknowledgeUpdatedDownstreamsAsync(advancedTargets, ct).ConfigureAwait(false);
        }
        result.Added += added;
        result.Updated += updated;
        result.Missing += missing;
        inserts.Clear();
        updates.Clear();
    }

    private async Task<bool> TryMoveKnownFileAsync(SqliteConnection conn, SqliteTransaction tx, DiskSnapshot item,
        string moveScope, CancellationToken ct)
    {
        if (item.Identity is not { } identity || !FileIdentity.Reliable(identity)) return false;

        // 监测按目录核对。新位置入库前在项目范围内查身份，让先收到哪个目录的通知都不影响结果。
        KnownFile prior;
        await using (var query = CreateKnownFilesQuery(conn, "f.file_identity = $scope", identity))
        {
            query.Transaction = tx;
            await using var reader = await query.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false)) return false;
            prior = ReadKnownFile(reader);
            if (await reader.ReadAsync(ct).ConfigureAwait(false)) return false;
        }

        if (prior.PathKey == item.PathKey || prior.RecordStatus == "trashed" || prior.IdentityChanged ||
            !ProjectNestingRules.IsSameOrInside(prior.DisplayPath, moveScope) || !IsInProjectScope(prior.DisplayPath) ||
            !CanScanDirectory(Path.GetDirectoryName(prior.DisplayPath)!, null, null) ||
            !IsConfirmedMissing(prior.DisplayPath)) return false;

        return (await UpdateAsync(conn, tx, new PendingUpdate(prior, item, "accessible", Changed: true, Moved: true), ct)
            .ConfigureAwait(false)).Updated;
    }

    private static bool IsConfirmedMissing(string path)
    {
        try { _ = File.GetAttributes(PathNormalizer.ToLongPath(path)); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    private static async Task<bool> InsertAsync(SqliteConnection conn, SqliteTransaction tx, DiskSnapshot item, CancellationToken ct)
    {
        await using var obj = conn.CreateCommand();
        obj.Transaction = tx;
        obj.CommandText = """
            INSERT INTO objects (guid, kind, record_status, summary, created_at, updated_at)
            SELECT $guid, 'file', 'active', '', $now, $now
            WHERE NOT EXISTS (SELECT 1 FROM files WHERE path_key = $key AND file_status != 'detached')
              AND NOT EXISTS (SELECT 1 FROM ignore_rules WHERE rule_type = 'exact_path' AND rule_key = $key AND is_enabled = 1)
            RETURNING id;
            """;
        obj.Parameters.AddWithValue("$guid", Guid.CreateVersion7().ToString());
        obj.Parameters.AddWithValue("$now", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        obj.Parameters.AddWithValue("$key", item.PathKey);
        if (await obj.ExecuteScalarAsync(ct).ConfigureAwait(false) is not long id)
        {
            return false;
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO files (object_id, display_path, path_key, parent_dir_key, name, name_key, ext,
                               size_bytes, mtime_utc, mtime_utc_ticks, file_status, revision, project_rel_path, file_identity)
            VALUES ($id, $path, $key, $parent, $name, $nameKey, $ext, $size, $seconds, $ticks, $status, 1, $relPath, $identity);
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$path", item.DisplayPath);
        cmd.Parameters.AddWithValue("$key", item.PathKey);
        cmd.Parameters.AddWithValue("$parent", PathNormalizer.ToParentDirKey(item.DisplayPath));
        cmd.Parameters.AddWithValue("$relPath", (object?)item.RelPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$identity", (object?)item.Identity ?? DBNull.Value);
        string name = Path.GetFileName(item.DisplayPath);
        cmd.Parameters.AddWithValue("$name", name);
        cmd.Parameters.AddWithValue("$nameKey", name.ToLowerInvariant());
        cmd.Parameters.AddWithValue("$ext", Path.GetExtension(name).ToLowerInvariant());
        cmd.Parameters.AddWithValue("$status", item.Status == FileAccessStatus.ReadFailed ? "read_failed" : "accessible");
        BindObservation(cmd, item);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return true;
    }

    private async Task<(bool Updated, bool FinalIdentityChanged)> UpdateAsync(
        SqliteConnection conn, SqliteTransaction tx, PendingUpdate update, CancellationToken ct)
    {
        KnownFile prior = update.File;
        DiskSnapshot? disk = update.Disk;
        bool effectiveIdentityChanged = update.IdentityChanged;
        if (update.Adoption is { } proof && disk?.Identity is { Length: > 0 } incomingIdentity)
        {
            await using var conflictCmd = conn.CreateCommand();
            conflictCmd.Transaction = tx;
            conflictCmd.CommandText = """
                SELECT 1 FROM files
                WHERE file_identity = $identity AND object_id != $id AND file_status != 'detached'
                LIMIT 1;
                """;
            conflictCmd.Parameters.AddWithValue("$identity", incomingIdentity);
            conflictCmd.Parameters.AddWithValue("$id", prior.Id);
            if (await conflictCmd.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null ||
                FileIdentity.TryRead(disk.DisplayPath) != incomingIdentity ||
                !proof.Allows(_editingSessions?.IsActive(prior.Id) == true))
            {
                effectiveIdentityChanged = true;
            }
        }

        bool advance = update.Changed;
        if (effectiveIdentityChanged && disk?.Identity is { } identity)
        {
            string? previous = await ReplacementObservation.ReadAsync(conn, tx, prior.Id, prior.Revision, ct)
                .ConfigureAwait(false);
            advance |= previous is not null && previous != identity;
            if (!advance && prior.IdentityChanged && prior.Status == update.Status &&
                prior.DisplayPath == disk.DisplayPath && prior.Ticks == disk.LastWrite?.Ticks)
            {
                if (previous is null)
                    await ReplacementObservation.SaveAsync(conn, tx, prior.Id, prior.Revision, identity, ct)
                        .ConfigureAwait(false);
                return (false, true);
            }
        }

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE files SET file_status = $status, revision = revision + $changed,
                size_bytes = COALESCE($size, size_bytes), mtime_utc = COALESCE($seconds, mtime_utc),
                mtime_utc_ticks = COALESCE($ticks, mtime_utc_ticks), display_path = COALESCE($path, display_path),
                name = COALESCE($name, name), name_key = COALESCE($nameKey, name_key),
                path_key = COALESCE($newKey, path_key), parent_dir_key = COALESCE($newParent, parent_dir_key),
                ext = COALESCE($newExt, ext), project_rel_path = COALESCE($relPath, project_rel_path),
                file_identity = CASE WHEN $identityChanged = 1 THEN file_identity ELSE COALESCE($identity, file_identity) END,
                identity_changed = CASE WHEN $identityChanged = 1 THEN 1 ELSE identity_changed END
            WHERE object_id = $id AND path_key = $key AND revision = $priorRevision
              AND mtime_utc_ticks IS $priorTicks AND file_status = $priorStatus
              AND file_identity IS $priorIdentity AND identity_changed = $priorConflict
              AND EXISTS (SELECT 1 FROM objects WHERE id = $id AND record_status != 'trashed')
              AND ($moved = 0 OR (
                  NOT EXISTS (SELECT 1 FROM files WHERE path_key = $newKey AND file_status != 'detached')
                  AND NOT EXISTS (SELECT 1 FROM ignore_rules WHERE rule_type = 'exact_path' AND rule_key = $newKey AND is_enabled = 1)
              ));
            """;
        cmd.Parameters.AddWithValue("$id", prior.Id);
        cmd.Parameters.AddWithValue("$key", prior.PathKey);
        cmd.Parameters.AddWithValue("$priorIdentity", (object?)prior.Identity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$priorConflict", prior.IdentityChanged ? 1 : 0);
        cmd.Parameters.AddWithValue("$priorRevision", prior.Revision);
        cmd.Parameters.AddWithValue("$priorTicks", (object?)prior.Ticks ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$priorStatus", prior.Status);
        cmd.Parameters.AddWithValue("$status", update.Status);
        cmd.Parameters.AddWithValue("$changed", advance ? 1 : 0);
        cmd.Parameters.AddWithValue("$moved", update.Moved ? 1 : 0);
        string? name = disk is null ? null : Path.GetFileName(disk.DisplayPath);
        cmd.Parameters.AddWithValue("$path", (object?)disk?.DisplayPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$name", (object?)name ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$nameKey", (object?)name?.ToLowerInvariant() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$relPath", (object?)disk?.RelPath ?? DBNull.Value);
        string? newName = disk is null ? null : Path.GetFileName(disk.DisplayPath);
        cmd.Parameters.AddWithValue("$newKey", (object?)disk?.PathKey ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$newParent", disk is null ? DBNull.Value : PathNormalizer.ToParentDirKey(disk.DisplayPath));
        cmd.Parameters.AddWithValue("$newExt", newName is null ? DBNull.Value : Path.GetExtension(newName).ToLowerInvariant());
        cmd.Parameters.AddWithValue("$identity", (object?)disk?.Identity ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$identityChanged", effectiveIdentityChanged ? 1 : 0);
        BindObservation(cmd, disk);
        if (await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false) <= 0) return (false, effectiveIdentityChanged);
        if (disk is not null && Path.GetFileName(prior.DisplayPath) != Path.GetFileName(disk.DisplayPath))
            await SearchDocumentSync.RefreshReferrerExtraTextsAsync(conn, tx, prior.Id, ct).ConfigureAwait(false);

        if (effectiveIdentityChanged && disk?.Identity is { } observed)
            await ReplacementObservation.SaveAsync(conn, tx, prior.Id, prior.Revision + (advance ? 1 : 0), observed, ct)
                .ConfigureAwait(false);
        if (_editingSessions is not null)
        {
            if (update.Status is "missing" or "read_failed" || update.Moved || effectiveIdentityChanged)
            {
                _editingSessions.End(prior.Id);
            }
            else if (update.Changed && !prior.IdentityChanged)
            {
                _editingSessions.Renew(prior.Id);
            }
        }
        return (true, effectiveIdentityChanged);
    }

    private static void BindObservation(SqliteCommand cmd, DiskSnapshot? disk)
    {
        cmd.Parameters.AddWithValue("$size", (object?)disk?.Size ?? DBNull.Value);
        DateTime? time = disk?.LastWrite;
        cmd.Parameters.AddWithValue("$seconds", time is DateTime timestamp ? new DateTimeOffset(timestamp).ToUnixTimeSeconds() : DBNull.Value);
        cmd.Parameters.AddWithValue("$ticks", (object?)time?.Ticks ?? DBNull.Value);
    }
}
