using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SciFile.Core.Domain;
using SciFile.Core.Projects;

namespace SciFile.Core.Scanning;

/// <summary>
/// NTFS 保留旧编号，ReFS 使用完整编号。FAT 系列只保存同路径复核线索，不能据此自动认领其他文件。
/// </summary>
public static class FileIdentity
{
    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileIdInfo
    {
        public ulong Volume;
        public ulong Low;
        public ulong High;
    }

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle")]
    private static extern bool ReadInformation(SafeFileHandle handle, out ByHandleFileInformation information);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int kind, out FileIdInfo info, int size);

    public static string? TryRead(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            string normalized = PathNormalizer.NormalizeDisplayPath(path);
            if (WindowsVolume.Remote(normalized)) return null;
            using var handle = WindowsVolume.Open(normalized);
            return handle.IsInvalid ? null : ReadHandle(handle);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    internal static string? ReadHandle(SafeFileHandle handle) =>
        ReadInformation(handle, out var info) ? Identity(handle, info, null) : null;

    // The project scanner already rejects directory links. Cache only the volume type for that
    // scan root, never a mapping from a drive letter to a device across sessions.
    internal static WindowsVolume? ScanVolume(string? root)
    {
        if (!OperatingSystem.IsWindows() || root == null || WindowsVolume.Remote(root)) return null;
        using var handle = WindowsVolume.Open(root);
        return handle.IsInvalid ? null : LocalVolume(handle);
    }

    private static WindowsVolume LocalVolume(SafeFileHandle handle) =>
        WindowsVolume.Resolve(handle, 1)?.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase) == true
            ? WindowsVolume.Read(handle) : default;

    internal static (string? Identity, long Length, DateTime LastWrite) ReadMetadata(SafeFileHandle handle,
        WindowsVolume? volume = null)
    {
        if (!OperatingSystem.IsWindows() || !ReadInformation(handle, out var info))
            return (null, RandomAccess.GetLength(handle), File.GetLastWriteTimeUtc(handle));
        long length = ((long)info.FileSizeHigh << 32) | info.FileSizeLow;
        long stamp = ((long)info.LastWriteTimeHigh << 32) | info.LastWriteTimeLow;
        return (Identity(handle, info, volume), length, DateTime.FromFileTimeUtc(stamp));
    }

    private static string? Identity(SafeFileHandle handle, ByHandleFileInformation info, WindowsVolume? cached)
    {
        var volume = cached ?? LocalVolume(handle);
        if (!volume.Supported || volume.Serial != info.VolumeSerialNumber) return null;
        if (volume.Format == "REFS")
            return GetFileInformationByHandleEx(handle, 18, out var id, Marshal.SizeOf<FileIdInfo>())
                ? RefsId(id.Volume, id.High, id.Low) : null;
        string index = $"{info.VolumeSerialNumber:x8}:{info.FileIndexHigh:x8}{info.FileIndexLow:x8}";
        if (volume.IsWeak)
            return $"weak:{index}:{info.CreationTimeHigh:x8}{info.CreationTimeLow:x8}";
        return info.FileIndexHigh == 0 && info.FileIndexLow == 0 ? null : index;
    }

    internal static string? RefsId(ulong volume, ulong high, ulong low) =>
        high == 0 && low == 0 ? null : $"refs:{volume:x16}:{high:x16}{low:x16}";

    internal static bool Reliable(string? value) =>
        value is { Length: > 0 } && !value.StartsWith("weak:", StringComparison.Ordinal);
}
