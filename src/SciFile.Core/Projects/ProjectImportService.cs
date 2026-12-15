using System.Buffers;
using System.Diagnostics;
using SciFile.Core.Domain;

namespace SciFile.Core.Projects;

public enum ProjectImportAction { Copy, Directory, Existing, Skip }

public sealed record ProjectImportSource(string Path, string? Name = null);
public sealed record ProjectImportItem(
    string Source, string Destination, ProjectImportAction Action, string? Reason = null, long Bytes = 0);
public sealed record ProjectImportPlan(string ProjectRoot, string Destination, IReadOnlyList<ProjectImportItem> Items);
public sealed record ProjectImportProgress(int Completed, int Total, string Path, long Bytes = 0, long TotalBytes = 0);
public sealed record ProjectImportResult(IReadOnlyList<string> AvailableFiles, int Copied, int CreatedDirectories, int Skipped,
    IReadOnlyList<string> Failures, bool Cancelled);

public static class ProjectImportService
{
    public static ProjectImportPlan Prepare(string projectRoot, string destination,
        IReadOnlyList<ProjectImportSource> sources, bool keepBoth, CancellationToken cancellationToken = default,
        IReadOnlySet<string>? registeredPaths = null)
    {
        string root = PathNormalizer.NormalizeDisplayPath(projectRoot);
        string folder = PathNormalizer.NormalizeDisplayPath(destination);
        CheckDestination(root, folder);
        if (!Directory.Exists(PathNormalizer.ToLongPath(folder)))
            throw new DirectoryNotFoundException("请选择项目内一个已存在的普通文件夹。");

        var items = new List<ProjectImportItem>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reserved = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                if (!Path.IsPathFullyQualified(source.Path)) throw new IOException("文件路径无效。");
                string path = PathNormalizer.NormalizeDisplayPath(source.Path);
                string name = source.Name ?? Path.GetFileName(path);
                if (!IsFileName(name)) throw new IOException("文件名无效。");
                Add(path, folder, name);
            }
            catch (Exception ex) when (IsPathFailure(ex))
            {
                items.Add(new(source.Name ?? source.Path, "", ProjectImportAction.Skip, ex.Message));
            }
        }
        return new(root, folder, items);

        void Add(string source, string targetFolder, string name)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(source)) return;
            if (HasManagementSegment(source)) throw new IOException("不会单独复制 .scifile 文件夹中的整理信息。");
            CheckOrdinaryPath(source);
            FileAttributes attributes = File.GetAttributes(PathNormalizer.ToLongPath(source));
            bool directory = attributes.HasFlag(FileAttributes.Directory);
            if (directory && ProjectLayout.HasManagementDirectory(source))
                throw new IOException("这是 SciFile 项目，请使用「打开已有项目」。");

            bool alreadyInside = IsUnder(source, root);
            if (alreadyInside) CheckDestination(root, source);
            string target = alreadyInside ? source : Path.Combine(targetFolder, name);
            if (!alreadyInside)
            {
                bool Occupied(string path) => reserved.ContainsKey(path) ||
                    registeredPaths?.Contains(PathNormalizer.ToPathKey(path)) == true ||
                    File.Exists(PathNormalizer.ToLongPath(path)) || Directory.Exists(PathNormalizer.ToLongPath(path));
                bool reusableFolder = directory && !keepBoth &&
                    (reserved.TryGetValue(target, out bool existingDirectory) ? existingDirectory :
                        Directory.Exists(PathNormalizer.ToLongPath(target)));
                if (Occupied(target) && !reusableFolder)
                {
                    if (!keepBoth)
                    {
                        items.Add(new(source, target, ProjectImportAction.Skip, "已有同名项"));
                        return;
                    }
                    string extension = directory ? "" : Path.GetExtension(name);
                    string stem = name[..(name.Length - extension.Length)];
                    for (int number = 2; ; number++)
                    {
                        target = Path.Combine(targetFolder, $"{stem} ({number}){extension}");
                        if (!Occupied(target)) break;
                    }
                }
                CheckDestination(root, target);
                reserved[target] = directory;
            }

            if (directory)
            {
                if (!alreadyInside) items.Add(new(source, target, ProjectImportAction.Directory));
                foreach (FileSystemInfo entry in new DirectoryInfo(PathNormalizer.ToLongPath(source)).EnumerateFileSystemInfos())
                {
                    try { Add(Path.Combine(source, entry.Name), target, entry.Name); }
                    catch (Exception ex) when (IsPathFailure(ex))
                    {
                        items.Add(new(Path.Combine(source, entry.Name), "", ProjectImportAction.Skip, ex.Message));
                    }
                }
            }
            else
            {
                items.Add(new(source, target, alreadyInside ? ProjectImportAction.Existing : ProjectImportAction.Copy,
                    Bytes: new FileInfo(PathNormalizer.ToLongPath(source)).Length));
            }
        }
    }

    public static async Task<ProjectImportResult> CopyAsync(ProjectImportPlan plan,
        IProgress<ProjectImportProgress>? progress = null, CancellationToken cancellationToken = default,
        Func<string, CancellationToken, Task<bool>>? isRegistered = null, ProjectStorageGuard? storage = null)
    {
        var available = new List<string>();
        var failures = new List<string>();
        int copied = 0;
        int directories = 0;
        int skipped = plan.Items.Count(i => i.Action == ProjectImportAction.Skip);
        int completed = 0;
        bool cancelled = false;
        var blockedFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? stage = null;
        try
        {
            foreach (var item in plan.Items.Where(i => i.Action != ProjectImportAction.Skip))
            {
                if (cancellationToken.IsCancellationRequested) { cancelled = true; break; }
                storage?.RequireCurrent();
                try
                {
                    progress?.Report(new(completed, plan.Items.Count, item.Destination));
                    CheckDestination(plan.ProjectRoot, item.Destination);
                    if (blockedFolders.Any(folder => IsUnder(item.Destination, folder)))
                        throw new IOException("上级文件夹未能建立。");

                    CheckOrdinaryPath(item.Source);
                    if (item.Action == ProjectImportAction.Directory)
                    {
                        string directory = PathNormalizer.ToLongPath(item.Destination);
                        if (!Directory.Exists(directory))
                        {
                            Directory.CreateDirectory(directory);
                            directories++;
                        }
                    }
                    else if (item.Action == ProjectImportAction.Existing)
                    {
                        if (!File.Exists(PathNormalizer.ToLongPath(item.Destination))) throw new FileNotFoundException("原文件不可访问。");
                        available.Add(item.Destination);
                    }
                    else
                    {
                        stage ??= CreateStage(plan.ProjectRoot);
                        await CopyFileAsync(item, plan.ProjectRoot, stage, completed, plan.Items.Count, progress,
                            isRegistered, storage, cancellationToken).ConfigureAwait(false);
                        available.Add(item.Destination);
                        copied++;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex) when (IsPathFailure(ex))
                {
                    if (item.Action == ProjectImportAction.Directory) blockedFolders.Add(item.Destination);
                    failures.Add($"{item.Destination}：{ex.Message}");
                }
                completed++;
            }
            return new(available, copied, directories, skipped, failures, cancelled);
        }
        finally
        {
            if (stage is not null && storage?.IsCurrent() != false)
            {
                try { Directory.Delete(PathNormalizer.ToLongPath(stage)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    public static bool IsFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.EndsWith('.') || name.EndsWith(' ') ||
            name.Any(char.IsControl) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.Equals(ProjectLayout.ManagementDirectoryName, StringComparison.OrdinalIgnoreCase)) return false;
        string stem = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        return stem is not ("CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") &&
               !(stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
                 "123456789¹²³".Contains(stem[3]));
    }

    private static string CreateStage(string root)
    {
        string cache = ProjectLayout.ForRoot(root).CacheDirectory;
        CheckOrdinaryPath(cache, allowMissing: true);
        string path = Path.Combine(cache, $"import-{Guid.NewGuid():N}");
        Directory.CreateDirectory(PathNormalizer.ToLongPath(path));
        CheckOrdinaryPath(path);
        return path;
    }

    private static async Task CopyFileAsync(ProjectImportItem item, string root, string stage, int completed, int total,
        IProgress<ProjectImportProgress>? progress, Func<string, CancellationToken, Task<bool>>? isRegistered, ProjectStorageGuard? storage, CancellationToken ct)
    {
        string temp = PathNormalizer.ToLongPath(Path.Combine(stage, Guid.NewGuid().ToString("N")));
        try
        {
            string source = PathNormalizer.ToLongPath(item.Source);
            await using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true))
            await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                if (input.Length != item.Bytes) throw new IOException("来源文件大小已变化，请重新拖入。");
                byte[] buffer = ArrayPool<byte>.Shared.Rent(131072);
                try
                {
                    long lastUpdate = Stopwatch.GetTimestamp();
                    int count;
                    while ((count = await input.ReadAsync(buffer, ct).ConfigureAwait(false)) != 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, count), ct).ConfigureAwait(false);
                        if (progress is not null && Stopwatch.GetElapsedTime(lastUpdate) >= TimeSpan.FromMilliseconds(120))
                        {
                            progress.Report(new(completed, total, item.Destination, output.Position, item.Bytes));
                            lastUpdate = Stopwatch.GetTimestamp();
                        }
                    }
                }
                finally { ArrayPool<byte>.Shared.Return(buffer); }
                await output.FlushAsync(ct).ConfigureAwait(false);
                if (output.Length != input.Length) throw new IOException("文件没有复制完整，请重试。");
            }
            ct.ThrowIfCancellationRequested();
            string destination = PathNormalizer.ToLongPath(item.Destination);
            if (isRegistered is not null && await isRegistered(item.Destination, ct).ConfigureAwait(false))
                throw new IOException("这个位置已有文件记录。请重新选择文件，勾选同名时保留两份。");
            storage?.RequireCurrent();
            CheckDestination(root, item.Destination);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            CheckDestination(root, item.Destination);
            File.Move(temp, destination, overwrite: false);
        }
        finally { if (storage?.IsCurrent() != false) File.Delete(temp); }
    }

    private static bool HasManagementSegment(string path) =>
        path.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(segment => segment.Equals(ProjectLayout.ManagementDirectoryName, StringComparison.OrdinalIgnoreCase));

    private static bool IsUnder(string path, string root) =>
        PathRelocationRules.IsUnderRoot(PathNormalizer.ToPathKey(path), PathNormalizer.ToPathKey(root));

    private static void CheckDestination(string root, string destination)
    {
        if (!IsUnder(destination, root) || HasManagementSegment(Path.GetRelativePath(root, destination)))
            throw new IOException("保存位置必须在当前项目的普通文件夹内。");
        CheckOrdinaryPath(destination, allowMissing: true);
        for (string? parent = Directory.Exists(PathNormalizer.ToLongPath(destination)) ? destination : Path.GetDirectoryName(destination);
             parent is not null && !string.Equals(parent, root, StringComparison.OrdinalIgnoreCase);
             parent = Path.GetDirectoryName(parent))
        {
            if (ProjectLayout.HasManagementDirectory(parent))
                throw new IOException("目标属于另一个项目。");
        }
    }

    private static void CheckOrdinaryPath(string path, bool allowMissing = false)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if (File.GetAttributes(PathNormalizer.ToLongPath(current)).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("文件或上级文件夹指向了其他位置，请从原位置复制。");
            }
            catch (Exception ex) when (allowMissing && ex is FileNotFoundException or DirectoryNotFoundException) { }
        }
    }

    private static bool IsPathFailure(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;
}
