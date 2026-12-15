using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SciFile.Core.Domain;
using SciFile.Core.Scanning;

namespace SciFile.Core.Projects;

public enum ProjectBackupPhase
{
    Preparing,
    Packing,
    Verifying,
    Finishing
}

public sealed record ProjectBackupProgress(
    ProjectBackupPhase Phase,
    string Operation,
    int CompletedEntries = 0,
    int TotalEntries = 0,
    long ProcessedBytes = 0,
    long TotalBytes = 0);

public sealed record ProjectBackupCandidate(string RelativePath, string FullPath, long SizeBytes, long LastWriteUtcTicks,
    string? SourceIdentity = null);

public sealed record ProjectBackupMissing(long? ObjectId, string RelativePath, string Reason);

public sealed record ProjectBackupFile(string RelativePath, long SizeBytes, long LastWriteUtcTicks, string Sha256,
    string? SourceIdentity = null);

public sealed record ProjectBackupManifest(
    int FormatVersion,
    string ProjectId,
    string ProjectName,
    string CreatedAtUtc,
    string SourceRoot,
    ProjectBackupFile[] Files,
    ProjectBackupMissing[] KnownMissing,
    string[] SkippedLinks)
{
    public string? BackupId { get; init; }
    public const int CurrentFormat = 2;
}

public sealed record ProjectBackupPlan(
    string DestinationPath,
    int FileCount,
    long TotalBytes,
    IReadOnlyList<ProjectBackupMissing> KnownMissing,
    IReadOnlyList<string> SkippedLinks,
    IReadOnlyList<ProjectBackupCandidate> Entries)
{
    internal ProjectStorage? TargetFolder { get; init; }
    internal ProjectStorageGuard? SourceGuard { get; init; }
}

public sealed record ProjectBackupResult(string PackagePath, ProjectBackupManifest Manifest);

/// <summary>
/// 单项目完整备份：科研文件 + .scifile 必要管理数据（含封面、数据库快照），不含缓存/缩略图，不跟随链接。
/// 已知缺失在预检列出；打包期间任何新缺失、读取失败或文件变化都判定失败并删除未完成的包。
/// </summary>
public sealed class ProjectBackupService
{
    internal const string ManifestEntryName = ".scifile/backup-manifest.json";
    internal static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private readonly ProjectLayout _layout;
    private readonly string _databasePath;

    public ProjectBackupService(ProjectLayout layout)
    {
        _layout = layout;
        _databasePath = layout.DatabasePath;
    }

    public async Task<ProjectBackupPlan> PreflightAsync(string destinationPath, CancellationToken cancellationToken = default)
    {
        string destination = Path.GetFullPath(destinationPath);
        var target = ProjectStorage.BackupFolder(destination, _layout.Root);
        if (ProjectNestingRules.IsSameOrInside(destination, _layout.Root))
            throw new InvalidOperationException("请把备份保存到项目文件夹以外的位置。");
        if (File.Exists(destination))
            throw new InvalidOperationException($"目标文件已存在，不会覆盖：{destination}");
        string? parent = Path.GetDirectoryName(destination);
        if (parent is null || !Directory.Exists(parent))
            throw new DirectoryNotFoundException($"保存位置不可用：{destination}");

        ProjectManifest manifest = await _layout.ReadManifestAsync(cancellationToken).ConfigureAwait(false);
        if (manifest.PendingBackupId is not null) throw new InvalidOperationException("请先用「打开已有项目」打开解压出的项目文件夹。");
        ProjectCatalog.ValidateProjectTree(_layout, cancellationToken);
        var sourceGuard = new ProjectStorageGuard(_layout);
        await _layout.InspectDatabaseAsync(cancellationToken).ConfigureAwait(false);
        var entries = new List<ProjectBackupCandidate>();
        var skipped = new List<string>();
        EnumerateProjectFiles(entries, skipped, cancellationToken);
        IReadOnlyList<ProjectBackupMissing> missing = await ReadKnownMissingAsync(entries, cancellationToken).ConfigureAwait(false);
        return new ProjectBackupPlan(destination, entries.Count, entries.Sum(e => e.SizeBytes), missing, skipped, entries)
            { TargetFolder = target, SourceGuard = sourceGuard };
    }

    public async Task<ProjectBackupResult> CreateAsync(ProjectBackupPlan plan, IProgress<ProjectBackupProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        string destination = plan.DestinationPath;
        void CheckStorage()
        {
            plan.SourceGuard?.RequireCurrent();
            plan.TargetFolder?.RequireSame(ProjectStorage.BackupFolder(destination, _layout.Root));
        }
        CheckStorage();
        ProjectManifest manifest = await _layout.ReadManifestAsync(cancellationToken).ConfigureAwait(false);
        string prefix = Path.GetFileName(_layout.Root) + "/";
        string backupId = Guid.CreateVersion7().ToString("N");
        byte[] originalIdentity = await File.ReadAllBytesAsync(_layout.ManifestPath, cancellationToken).ConfigureAwait(false);
        if (ProjectManifest.FromJson(System.Text.Encoding.UTF8.GetString(originalIdentity).TrimStart('\uFEFF')) != manifest ||
            manifest.PendingBackupId is not null)
            throw new InvalidOperationException("项目已更换。请确认当前项目后重新备份。");
        byte[] identity = System.Text.Encoding.UTF8.GetBytes((manifest with { PendingBackupId = backupId }).ToJson());
        var original = plan.Entries.Single(e => e.RelativePath == @".scifile\project.json");
        string partial = destination + ".partial-" + Guid.NewGuid().ToString("N")[..8];
        string tempDb = Path.Combine(_layout.CacheDirectory, "backup-" + Guid.NewGuid().ToString("N") + ".db");
        if (ProjectNestingRules.IsSameOrInside(destination, _layout.Root))
            throw new InvalidOperationException("请把备份保存到项目文件夹以外的位置。");
        Directory.CreateDirectory(_layout.CacheDirectory);
        var files = new List<ProjectBackupFile>(plan.Entries.Count + 4);
        int completed = 0;
        int totalEntries = plan.Entries.Count + 1;
        long processedBytes = 0;
        ProjectBackupManifest? manifestRecord = null;
        try
        {
            progress?.Report(new ProjectBackupProgress(ProjectBackupPhase.Preparing, "正在准备项目的整理信息…", 0, totalEntries, 0));
            await SnapshotDatabaseAsync(tempDb, cancellationToken).ConfigureAwait(false);
            var snapshot = new FileInfo(tempDb);
            long totalBytes = plan.TotalBytes + snapshot.Length + identity.Length - original.SizeBytes;

            using (var archive = ZipFile.Open(partial, ZipArchiveMode.Create))
            {
                foreach (ProjectBackupCandidate entry in plan.Entries.OrderBy(e => e.RelativePath, StringComparer.OrdinalIgnoreCase))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CheckSourceFile(entry);

                    progress?.Report(new ProjectBackupProgress(ProjectBackupPhase.Packing, entry.RelativePath, completed, totalEntries, processedBytes, totalBytes));
                    string hash;
                    long size = entry.SizeBytes;
                    if (entry == original)
                    {
                        await using var output = archive.CreateEntry(prefix + ".scifile/project.json").Open();
                        await output.WriteAsync(identity, cancellationToken).ConfigureAwait(false);
                        size = identity.Length;
                        hash = Convert.ToHexStringLower(SHA256.HashData(identity));
                    }
                    else hash = await AddFileEntryAsync(archive, prefix, entry, cancellationToken).ConfigureAwait(false);
                    files.Add(new ProjectBackupFile(entry.RelativePath, size, entry.LastWriteUtcTicks, hash, entry.SourceIdentity));
                    completed++;
                    processedBytes += size;
                }

                cancellationToken.ThrowIfCancellationRequested();
                progress?.Report(new ProjectBackupProgress(ProjectBackupPhase.Packing, "正在备份属性、标签、笔记等整理信息…", completed, totalEntries, processedBytes, totalBytes));
                ZipArchiveEntry dbEntry = archive.CreateEntry(prefix + ".scifile/scifile.db", CompressionLevel.Optimal);
                string dbHash;
                await using (Stream output = dbEntry.Open())
                await using (var dbStream = File.OpenRead(tempDb))
                {
                    dbHash = await CopyWithHashAsync(dbStream, output, cancellationToken).ConfigureAwait(false);
                }

                files.Add(new ProjectBackupFile(".scifile/scifile.db", snapshot.Length, snapshot.LastWriteTimeUtc.Ticks, dbHash));
                completed++;
                processedBytes += snapshot.Length;

                manifestRecord = new ProjectBackupManifest(
                    ProjectBackupManifest.CurrentFormat,
                    manifest.ProjectId,
                    manifest.Name,
                    DateTimeOffset.UtcNow.ToString("O"),
                    _layout.Root,
                    files.OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase).ToArray(),
                    plan.KnownMissing.ToArray(),
                    plan.SkippedLinks.ToArray()) { BackupId = backupId };

                ZipArchiveEntry manifestEntry = archive.CreateEntry(prefix + ManifestEntryName, CompressionLevel.Optimal);
                await using Stream manifestStream = manifestEntry.Open();
                await JsonSerializer.SerializeAsync(manifestStream, manifestRecord, JsonOptions, cancellationToken).ConfigureAwait(false);

            }

            progress?.Report(new(ProjectBackupPhase.Verifying, "正在检查压缩包…", 0, totalEntries, 0, totalBytes));
            await ProjectBackupVerification.VerifyPackageAsync(partial, prefix, manifestRecord, progress, cancellationToken)
                .ConfigureAwait(false);
            progress?.Report(new(ProjectBackupPhase.Verifying, "正在检查原文件是否有变化…", 0, totalEntries, 0, totalBytes));
            await VerifySourceAsync(plan, files, originalIdentity, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new(ProjectBackupPhase.Finishing, "正在保存备份文件…", totalEntries, totalEntries, totalBytes, totalBytes));
            CheckStorage();
            File.Move(partial, destination);
            return new ProjectBackupResult(destination, manifestRecord!);
        }
        catch
        {
            if (plan.TargetFolder?.FolderId is not { } id ||
                Scanning.FileIdentity.TryRead(Path.GetDirectoryName(destination)!) == id) TryDelete(partial);
            throw;
        }
        finally
        {
            if (plan.SourceGuard?.IsCurrent() != false) TryDelete(tempDb);
        }
    }

    public static string Sha256Of(string path)
    {
        using var stream = File.OpenRead(path);
        using var sha = SHA256.Create();
        return Convert.ToHexString(sha.ComputeHash(stream)).ToLowerInvariant();
    }

    private void EnumerateProjectFiles(List<ProjectBackupCandidate> entries, List<string> skippedLinks, CancellationToken cancellationToken)
    {
        var stack = new Stack<string>();
        stack.Push(_layout.Root);
        while (stack.TryPop(out string? current))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (FileSystemInfo fsInfo in new DirectoryInfo(PathNormalizer.ToLongPath(current)).EnumerateFileSystemInfos())
            {
                cancellationToken.ThrowIfCancellationRequested();
                string full = PathNormalizer.NormalizeDisplayPath(fsInfo.FullName);
                string relative = Path.GetRelativePath(_layout.Root, full).Replace('/', '\\');
                if (fsInfo is DirectoryInfo)
                {
                    if (relative.Replace('\\', '/').StartsWith(".scifile/cache", StringComparison.OrdinalIgnoreCase)) continue;
                    if (ScanIgnoreMatcher.IsReparsePoint(fsInfo))
                    {
                        skippedLinks.Add(relative);
                        continue;
                    }

                    stack.Push(full);
                    continue;
                }

                if (IsExcludedManagementFile(relative)) continue;
                if (ScanIgnoreMatcher.IsReparsePoint(fsInfo))
                {
                    skippedLinks.Add(relative);
                    continue;
                }

                var info = (FileInfo)fsInfo;
                entries.Add(new ProjectBackupCandidate(relative, full, info.Length, info.LastWriteTimeUtc.Ticks,
                    FileIdentity.TryRead(full)));
            }
        }
    }

    private async Task VerifySourceAsync(ProjectBackupPlan plan, List<ProjectBackupFile> packed, byte[] originalIdentity, CancellationToken ct)
    {
        var hashes = packed.ToDictionary(f => f.RelativePath, f => f.Sha256, StringComparer.OrdinalIgnoreCase);
        hashes[@".scifile\project.json"] = Convert.ToHexString(SHA256.HashData(originalIdentity));
        foreach (ProjectBackupCandidate expected in plan.Entries)
        {
            ct.ThrowIfCancellationRequested();
            CheckSourceFile(expected);
            using var input = File.Open(PathNormalizer.ToLongPath(expected.FullPath), FileMode.Open, FileAccess.Read, FileShare.Read);
            string hash = Convert.ToHexString(await SHA256.HashDataAsync(input, ct).ConfigureAwait(false));
            if (!string.Equals(hash, hashes[expected.RelativePath], StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"备份期间文件内容发生变化：{expected.RelativePath}");
        }

        var current = new List<ProjectBackupCandidate>();
        var skipped = new List<string>();
        EnumerateProjectFiles(current, skipped, ct);
        var expectedFiles = plan.Entries.ToDictionary(f => f.RelativePath, StringComparer.OrdinalIgnoreCase);
        foreach (ProjectBackupCandidate file in current)
        {
            if (!expectedFiles.Remove(file.RelativePath, out ProjectBackupCandidate? prior))
                throw new InvalidOperationException($"备份期间新增了文件：{file.RelativePath}");
            if (file.SizeBytes != prior.SizeBytes || file.LastWriteUtcTicks != prior.LastWriteUtcTicks ||
                !string.Equals(file.SourceIdentity, prior.SourceIdentity, StringComparison.Ordinal))
                throw new InvalidOperationException($"备份期间文件发生变化：{file.RelativePath}");
        }

        if (expectedFiles.Count > 0)
            throw new InvalidOperationException($"备份期间文件不见了：{expectedFiles.Keys.First()}");
        if (!new HashSet<string>(skipped, StringComparer.OrdinalIgnoreCase).SetEquals(plan.SkippedLinks))
            throw new InvalidOperationException("备份时，项目中指向其他位置的链接有变化。请重新备份。");
    }

    private static void CheckSourceFile(ProjectBackupCandidate expected)
    {
        var info = new FileInfo(PathNormalizer.ToLongPath(expected.FullPath));
        if (!info.Exists) throw new InvalidOperationException($"备份期间文件不见了：{expected.RelativePath}");
        if (info.Length != expected.SizeBytes || info.LastWriteTimeUtc.Ticks != expected.LastWriteUtcTicks ||
            ScanIgnoreMatcher.IsReparsePoint(info) ||
            (expected.SourceIdentity is not null && expected.SourceIdentity != FileIdentity.TryRead(expected.FullPath)))
            throw new InvalidOperationException($"备份期间文件发生变化：{expected.RelativePath}");
    }

    private static bool IsExcludedManagementFile(string relative)
    {
        string normalized = relative.Replace('\\', '/');
        if (!normalized.StartsWith(".scifile/", StringComparison.OrdinalIgnoreCase)) return false;
        return !normalized.Equals(".scifile/project.json", StringComparison.OrdinalIgnoreCase) &&
            (!normalized.StartsWith(".scifile/covers/", StringComparison.OrdinalIgnoreCase) ||
             normalized.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
    }

    private async Task<IReadOnlyList<ProjectBackupMissing>> ReadKnownMissingAsync(IReadOnlyList<ProjectBackupCandidate> entries, CancellationToken cancellationToken)
    {
        var missing = new List<ProjectBackupMissing>();
        var onDisk = new HashSet<string>(entries.Select(e => e.RelativePath), StringComparer.OrdinalIgnoreCase);
        await using var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT f.object_id, f.display_path, f.project_rel_path, f.file_status
            FROM files f JOIN objects o ON o.id = f.object_id
            WHERE f.file_status IN ('missing', 'changed', 'read_failed', 'accessible');
            """;
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            string? rel = reader.IsDBNull(2) ? null : reader.GetString(2);
            string display = reader.GetString(1);
            rel ??= _layout.TryGetRelativePath(display);
            if (string.IsNullOrWhiteSpace(rel)) continue;
            string status = reader.GetString(3);
            bool exists = onDisk.Contains(rel);
            if (status == "missing")
            {
                missing.Add(new ProjectBackupMissing(reader.GetInt64(0), rel, "记录已标记缺失"));
            }
            else if (!exists)
            {
                missing.Add(new ProjectBackupMissing(reader.GetInt64(0), rel, "备份开始前不在原位置"));
            }
        }

        return missing;
    }

    internal async Task SnapshotDatabaseAsync(string targetPath, CancellationToken cancellationToken, bool immutable = false)
    {
        await using var source = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = immutable ? new Uri(_databasePath).AbsoluteUri + "?immutable=1" : _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        await source.OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var target = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = targetPath,
            Pooling = false,
        }.ToString());
        await target.OpenAsync(cancellationToken).ConfigureAwait(false);
        source.BackupDatabase(target);
        await using var journal = target.CreateCommand();
        journal.CommandText = "PRAGMA journal_mode = DELETE;";
        await journal.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<string> AddFileEntryAsync(ZipArchive archive, string prefix, ProjectBackupCandidate entry, CancellationToken cancellationToken)
    {
        string entryName = entry.RelativePath.Replace('\\', '/');
        ZipArchiveEntry zipEntry = archive.CreateEntry(prefix + entryName, CompressionLevel.Optimal);
        await using Stream output = zipEntry.Open();
        await using var input = new FileStream(PathNormalizer.ToLongPath(entry.FullPath), FileMode.Open, FileAccess.Read, FileShare.Read);
        return await CopyWithHashAsync(input, output, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<string> CopyWithHashAsync(Stream input, Stream output, CancellationToken cancellationToken)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[81920];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            sha.AppendData(buffer, 0, read);
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
