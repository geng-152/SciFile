using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;
using SciFile.Core.Domain;

namespace SciFile.Core.Projects;

// Probe only the selected location. A mapped drive and a junction can both conceal a remote path.
internal readonly record struct WindowsVolume(string Format, uint Serial)
{
    internal bool IsWeak => Format is "EXFAT" or "FAT" or "FAT32";
    internal bool Supported => IsWeak || Format is "NTFS" or "REFS";

    internal static SafeFileHandle Open(string path) =>
        CreateFileW(PathNormalizer.ToLongPath(path), 0, 7, 0, 3, 0x02000000, 0);

    internal static WindowsVolume Read(SafeFileHandle handle, StringBuilder? label = null)
    {
        var format = new StringBuilder(64);
        return GetVolumeInformationByHandleW(handle, label, label?.Capacity ?? 0, out uint serial,
            out _, out _, format, format.Capacity) ? new(format.ToString().ToUpperInvariant(), serial) : default;
    }

    internal static string? Resolve(SafeFileHandle handle, uint flags = 0)
    {
        var name = new StringBuilder(512);
        uint length = GetFinalPathNameByHandleW(handle, name, name.Capacity, flags);
        if (length >= name.Capacity && length <= 32768)
        {
            name.EnsureCapacity((int)length + 1);
            length = GetFinalPathNameByHandleW(handle, name, name.Capacity, flags);
        }
        return length == 0 || length >= name.Capacity ? null : name.ToString();
    }

    internal static bool Remote(string path) => path.StartsWith(@"\\", StringComparison.Ordinal) ||
        GetDriveTypeW(Path.GetPathRoot(path)!) == DriveType.Network;

    // Some USB disks report DRIVE_FIXED. Query the transport of the selected volume without
    // requesting data access. A driver may not implement this optional descriptor.
    internal static bool IsPortable(string volumeRoot)
    {
        if (GetDriveTypeW(volumeRoot) == DriveType.Removable) return true;
        using var device = CreateFileW(volumeRoot.TrimEnd('\\'), 0, 7, 0, 3, 0, 0);
        if (device.IsInvalid) return false;
        byte[] query = new byte[12]; // StorageDeviceProperty / PropertyStandardQuery
        byte[] descriptor = new byte[512];
        return DeviceIoControl(device, 0x002D1400, query, query.Length, descriptor, descriptor.Length, out int count, 0)
            && count >= 32 && (descriptor[10] != 0 || BitConverter.ToInt32(descriptor, 28) is 4 or 7 or 12 or 13);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, StringBuilder? label,
        int length, out uint serial, out uint maxComponent, out uint flags, StringBuilder format, int size);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder path, int size, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern DriveType GetDriveTypeW(string path);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int size,
        [Out] byte[] output, int capacity, out int count, nint overlapped);
}
