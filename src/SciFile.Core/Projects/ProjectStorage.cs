using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using SciFile.Core.Domain;

namespace SciFile.Core.Projects;

public sealed class StorageConfirmationRequiredException(string key, string message) : InvalidOperationException(message)
{
    public string Key { get; } = key;
}

/// <summary>Local storage approval is separate from project identity and from upgrade approval.</summary>
public sealed record ProjectStorage(string ActualPath, string Volume, string? WarningKey, string? Warning)
{
    internal string? FolderId { get; init; }
    private const string Network = "暂不支持在网络共享位置打开项目。请先将完整项目文件夹复制到本地硬盘。";
    private const string Virtual = "暂不支持在虚拟云盘中打开项目。请将项目放在本地硬盘。";
    private const string Unknown = "无法确认此位置支持安全读写。请使用本地硬盘上的项目文件夹。";
    private const FileAttributes Placeholder = FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000;

    public static ProjectStorage Inspect(string folder) => InspectFolder(folder, true);

    internal static void RequireLocalPath(string path)
    {
        if (OperatingSystem.IsWindows() && WindowsVolume.Remote(path))
            throw new InvalidOperationException(Network);
    }

    internal static ProjectStorage BackupFolder(string destination, string project)
    {
        ProjectStorage location;
        try { location = InspectFolder(Path.GetDirectoryName(destination)!, false); }
        catch (InvalidOperationException)
        {
            throw new InvalidOperationException("请先将 ZIP 保存到本地或移动硬盘，检查完成后可自行复制到网络共享或云盘。");
        }
        if (ProjectNestingRules.IsSameOrInside(location.ActualPath, project))
            throw new InvalidOperationException("请把备份保存到项目文件夹以外的位置。");
        return location;
    }

    private static ProjectStorage InspectFolder(string folder, bool project)
    {
        string path = PathNormalizer.NormalizeDisplayPath(folder);
        if (!OperatingSystem.IsWindows()) return new(path, "", null, null);
        RequireLocalPath(path);
        using var handle = WindowsVolume.Open(path);
        if (handle.IsInvalid) throw new IOException("项目位置不可访问。请检查设备连接和文件夹权限。");
        if (WindowsVolume.Resolve(handle) is not { } resolved)
            throw new InvalidOperationException(Unknown);
        string actual = PathNormalizer.NormalizeDisplayPath(resolved);
        if (WindowsVolume.Remote(actual)) throw new InvalidOperationException(Network);
        var label = new StringBuilder(261);
        WindowsVolume volume = WindowsVolume.Read(handle, label);
        string? physical = WindowsVolume.Resolve(handle, 1); // VOLUME_NAME_GUID
        string? root = physical == null ? null : Path.GetPathRoot(physical);
        bool mounted = root?.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) == true;
        bool cloud = IsVirtual(label.ToString(), volume.Format, WindowsVolume.Resolve(handle, 2));
        if (cloud || !mounted || !volume.Supported)
            throw new InvalidOperationException(cloud ? Virtual : Unknown);
        string? sync = SyncRoots().FirstOrDefault(dir =>
            ProjectNestingRules.IsSameOrInside(actual, dir) || ProjectNestingRules.IsSameOrInside(path, dir));
        var location = Classify(actual, volume, root!, WindowsVolume.IsPortable(root!), sync);
        if (project) CheckFiles(ProjectLayout.ForRoot(path));
        return location with { FolderId = Scanning.FileIdentity.ReadHandle(handle) ?? throw new IOException(Unknown) };
    }

    internal static bool IsVirtual(string label, string? format, string? nativePath) =>
        label.Equals("Google Drive", StringComparison.OrdinalIgnoreCase) ||
        label.Equals("Google 云端硬盘", StringComparison.OrdinalIgnoreCase) ||
        format is "DRIVEFS" or "GOOGLEDRIVEFS" ||
        nativePath?.StartsWith(@"\Device\GoogleDrive", StringComparison.OrdinalIgnoreCase) == true ||
        nativePath?.StartsWith(@"\Device\DriveFS", StringComparison.OrdinalIgnoreCase) == true;

    internal static ProjectStorage Classify(string actual, WindowsVolume volume, string root, bool portable, string? sync)
    {
        if (!volume.Supported) throw new InvalidOperationException(Unknown);
        string id = $"{root.ToUpperInvariant()}:{volume.Serial:X8}:{volume.Format}";
        var warnings = new List<string>();
        if (sync != null) warnings.Add("同步软件可能改动项目文件，造成数据冲突。建议选择本地非同步文件夹。");
        if (portable) warnings.Add("请先关闭项目，再拔出存储设备。");
        if (volume.IsWeak) warnings.Add("此磁盘无法可靠跟踪改名和移动。请及时备份，文件变动后可能需要核对。");
        if (warnings.Count == 0) return new(actual, id, null, null);
        string scope = sync == null ? "" : PathNormalizer.ToPathKey(actual);
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{id}|{portable}|{scope}")));
        return new(actual, id, key, string.Join("\n", warnings));
    }

    public void RequireSame(ProjectStorage current)
    {
        if (this != current) throw new IOException("项目所在的设备或位置已变化。请重新打开项目核对。");
    }

    internal void RequireApproval(string? approved, ProjectRegistry? registry = null)
    {
        if (WarningKey is { } key && key != approved && registry?.StorageApproved(key) != true)
            throw new StorageConfirmationRequiredException(key, Warning!);
    }

    // Check before recovery, including SQLite sidecars. Never follow a redirected management path.
    internal static void CheckFiles(ProjectLayout layout)
    {
        foreach (string path in new[] { layout.Root, layout.ScifileDirectory, layout.ManifestPath,
                     layout.DatabasePath, layout.DatabasePath + "-wal", layout.DatabasePath + "-shm",
                     layout.DatabasePath + "-journal", layout.CacheDirectory, layout.CoversDirectory,
                     Path.Combine(layout.CacheDirectory, "thumbs"), Path.Combine(layout.CacheDirectory, "backup-keep"),
                     Path.Combine(layout.ScifileDirectory, ProjectInstall.Journal) })
        {
            FileAttributes attrs;
            try { attrs = File.GetAttributes(PathNormalizer.ToLongPath(path)); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { continue; }
            if ((attrs & Placeholder) != 0) throw new InvalidOperationException("请先将完整项目下载到本地硬盘。");
            if ((attrs & FileAttributes.ReparsePoint) != 0)
                throw new InvalidOperationException("不能使用链接作为项目或管理文件。请选择实际的项目文件夹。");
        }
    }

    [SupportedOSPlatform("windows")]
    private static IEnumerable<string> SyncRoots()
    {
        var roots = new List<string?>();
        foreach (var name in new[] { "OneDrive", "OneDriveCommercial", "OneDriveConsumer" })
            roots.Add(Environment.GetEnvironmentVariable(name));
        try
        {
            using var providers = Registry.CurrentUser.OpenSubKey(@"Software\SyncEngines\Providers");
            foreach (string name in providers?.GetSubKeyNames() ?? [])
            {
                using var provider = providers!.OpenSubKey(name);
                roots.Add(provider?.GetValue("MountPoint") as string);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
        return roots.OfType<string>().Where(Path.IsPathFullyQualified);
    }
}
