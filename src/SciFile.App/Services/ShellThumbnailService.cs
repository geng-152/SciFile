using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SciFile.Core.Domain;

namespace SciFile.App.Services;

internal static class ShellThumbnailService
{
    internal const int MaxEdge = 1024;
    private const int Argb = 2;
    private const uint ScaleToRequestedSize = 0x40;
    private const uint ThumbnailCacheInProcessServer = 1;
    private const FileAttributes RemoteFileAttributes = FileAttributes.Offline | (FileAttributes)0x00440000;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);
    private static readonly SemaphoreSlim ExtractionSlots = new(2);
    private static readonly Guid ShellItemId = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    private static readonly Guid LocalThumbnailCacheId = new("50EF4544-AC9F-4A8E-B21B-8A26180DB13F");

    internal static Task<BitmapSource?> LoadAsync(string path, int maxEdge, CancellationToken cancellationToken) =>
        RunExtractionAsync(() => Extract(path, Math.Clamp(maxEdge, 1, MaxEdge)), Timeout, cancellationToken);

    internal static async Task<BitmapSource?> RunExtractionAsync(
        Func<BitmapSource?> extract, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (!await ExtractionSlots.WaitAsync(timeout, cancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        // An abandoned call retains its slot until Windows returns, so a slow handler cannot grow the worker pool.
        Task<BitmapSource?> extraction = Task.Run(() =>
        {
            try
            {
                return cancellationToken.IsCancellationRequested ? null : extract();
            }
            finally
            {
                ExtractionSlots.Release();
            }
        });
        try
        {
            return await extraction.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    private static BitmapSource? Extract(string path, int maxEdge)
    {
        bool initialized = false;
        IShellItem? item = null;
        IThumbnailCache? cache = null;
        ISharedBitmap? sharedBitmap = null;
        try
        {
            string shellPath = PathNormalizer.NormalizeDisplayPath(path);
            string? root = Path.GetPathRoot(shellPath);
            if (root is null || root.StartsWith(@"\\", StringComparison.Ordinal) ||
                GetDriveType(root) == (uint)DriveType.Network ||
                (File.GetAttributes(path) & RemoteFileAttributes) != 0)
            {
                return null;
            }

            initialized = CoInitializeEx(IntPtr.Zero, 0) >= 0;
            if (!initialized || SHCreateItemFromParsingName(shellPath, IntPtr.Zero, ShellItemId, out item) < 0 ||
                item is null || CoCreateInstance(LocalThumbnailCacheId, IntPtr.Zero, ThumbnailCacheInProcessServer,
                    typeof(IThumbnailCache).GUID, out cache) < 0 || cache is null)
            {
                return null;
            }

            if (cache.GetThumbnail(item, (uint)maxEdge, ScaleToRequestedSize, out sharedBitmap, IntPtr.Zero, IntPtr.Zero) < 0 ||
                sharedBitmap is null || sharedBitmap.GetSharedBitmap(out IntPtr bitmap) < 0 || bitmap == IntPtr.Zero ||
                sharedBitmap.GetSize(out BitmapSize size) < 0 || sharedBitmap.GetFormat(out int format) < 0)
            {
                return null;
            }

            // The HBITMAP is borrowed from ISharedBitmap. Copy pixels before releasing that interface.
            return CopyBitmap(bitmap, size, format == Argb, maxEdge);
        }
        catch (Exception ex) when (ex is COMException or IOException or ArgumentException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
        finally
        {
            if (sharedBitmap is not null) Marshal.ReleaseComObject(sharedBitmap);
            if (cache is not null) Marshal.ReleaseComObject(cache);
            if (item is not null) Marshal.ReleaseComObject(item);
            if (initialized) CoUninitialize();
        }
    }

    private static BitmapSource? CopyBitmap(IntPtr bitmap, BitmapSize size, bool hasAlpha, int maxEdge)
    {
        if (size.Width is < 1 or > MaxEdge || size.Height is < 1 or > MaxEdge) return null;

        IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return null;
        try
        {
            byte[] pixels = new byte[size.Width * size.Height * 4];
            var header = new BitmapHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapHeader>(),
                Width = size.Width,
                Height = -size.Height,
                Planes = 1,
                BitsPerPixel = 32,
            };
            if (GetDIBits(dc, bitmap, 0, (uint)size.Height, pixels, ref header, 0) != size.Height) return null;

            var copied = BitmapSource.Create(size.Width, size.Height, 96, 96,
                hasAlpha ? PixelFormats.Pbgra32 : PixelFormats.Bgr32, null, pixels, size.Width * 4);
            copied.Freeze();
            return PreviewBitmap.FitInside(copied, maxEdge);
        }
        finally
        {
            DeleteDC(dc);
        }
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem { }

    [ComImport, Guid("F676C15D-596A-4CE2-8234-33996F445DB1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IThumbnailCache
    {
        [PreserveSig]
        int GetThumbnail(IShellItem item, uint edge, uint flags, out ISharedBitmap? bitmap, IntPtr cacheFlags, IntPtr thumbnailId);
    }

    [ComImport, Guid("091162A4-BC96-411F-AAE8-C5122CD03363"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISharedBitmap
    {
        [PreserveSig] int GetSharedBitmap(out IntPtr bitmap);
        [PreserveSig] int GetSize(out BitmapSize size);
        [PreserveSig] int GetFormat(out int format);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapSize
    {
        internal int Width;
        internal int Height;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        internal uint Size;
        internal int Width;
        internal int Height;
        internal ushort Planes;
        internal ushort BitsPerPixel;
        internal uint Compression;
        internal uint SizeImage;
        internal int XPelsPerMeter;
        internal int YPelsPerMeter;
        internal uint ColorsUsed;
        internal uint ColorsImportant;
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint coInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid clsid, IntPtr outer, uint context, in Guid iid, out IThumbnailCache? cache);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string path, IntPtr bindContext, in Guid iid, out IShellItem? item);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetDriveType(string root);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr dc, IntPtr bitmap, uint firstLine, uint lines,
        [Out] byte[] pixels, ref BitmapHeader header, uint colorTable);
}
