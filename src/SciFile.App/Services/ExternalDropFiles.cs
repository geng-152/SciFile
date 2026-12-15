using System.Buffers;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows;
using System.Windows.Media.Imaging;
using SciFile.Core.Projects;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;
using WpfDataObject = System.Windows.IDataObject;

namespace SciFile.App.Services;

/// <summary>Materializes file streams while the source still owns the drag operation.</summary>
internal sealed class ExternalDropFiles : IDisposable
{
    private const string DescriptorsUnicode = "FileGroupDescriptorW";
    private const string DescriptorsAnsi = "FileGroupDescriptor";
    private const string FileContents = "FileContents";
    private readonly List<string> _temporaryFiles = [];
    private string? _temporaryRoot;

    public List<ProjectImportSource> Sources { get; } = [];
    public List<string> Notices { get; } = [];

    public static bool CanReceive(WpfDataObject data) =>
        data.GetDataPresent(DataFormats.FileDrop, false) ||
        data.GetDataPresent(DescriptorsUnicode, false) || data.GetDataPresent(DescriptorsAnsi, false) ||
        data.GetDataPresent(DataFormats.Bitmap);

    public static bool HasFilePaths(WpfDataObject data) => data.GetDataPresent(DataFormats.FileDrop, false);

    public void Receive(WpfDataObject data, Action<string, int, int> progress, CancellationToken ct)
    {
        if (HasFilePaths(data) && data.GetData(DataFormats.FileDrop, false) is string[] { Length: > 0 } paths)
        {
            Sources.AddRange(paths.Select(path => new ProjectImportSource(path)));
            return;
        }

        if (data is ComDataObject native &&
            (data.GetDataPresent(DescriptorsUnicode, false) || data.GetDataPresent(DescriptorsAnsi, false)))
        {
            bool unicode = data.GetDataPresent(DescriptorsUnicode, false);
            var descriptors = ReadDescriptors(native, unicode);
            for (int index = 0; index < descriptors.Count; index++)
            {
                ct.ThrowIfCancellationRequested();
                var descriptor = descriptors[index];
                if (descriptor.Directory || !ProjectImportService.IsFileName(descriptor.Name))
                {
                    Notices.Add($"{descriptor.Name}：无法直接复制，请先另存到电脑后再拖入。");
                    continue;
                }
                string temp = NewTemporaryFile();
                try
                {
                    progress(descriptor.Name, index, descriptors.Count);
                    ReadMedium(native, FileContents, index, TYMED.TYMED_ISTREAM | TYMED.TYMED_HGLOBAL, medium =>
                    {
                        using var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        void Report() => progress(descriptor.Name, index, descriptors.Count);
                        if (medium.tymed == TYMED.TYMED_ISTREAM) StreamToFile(medium.unionmember, output, ct, Report);
                        else if (medium.tymed == TYMED.TYMED_HGLOBAL)
                            MemoryToFile(medium.unionmember, output, descriptor.Length, ct, Report);
                        else throw new IOException("来源未提供可读取的数据流。");
                        if (descriptor.Length is long expected && output.Length != expected)
                            throw new IOException("来源提供的文件内容不完整。");
                        return true;
                    });
                    Sources.Add(new(temp, descriptor.Name));
                }
                catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException)
                {
                    Notices.Add($"{descriptor.Name}：{Presentation.FailureText.Describe(ex)}");
                }
            }
            if (Sources.Count > 0) return;
        }

        ct.ThrowIfCancellationRequested();
        if (data.GetDataPresent(DataFormats.Bitmap) && data.GetData(DataFormats.Bitmap) is BitmapSource bitmap)
        {
            string name = $"图片-{DateTime.Now:yyyyMMdd-HHmmss}.png";
            progress(name, 0, 1);
            string temp = NewTemporaryFile();
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var output = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) encoder.Save(output);
            ct.ThrowIfCancellationRequested();
            Sources.Add(new(temp, name));
        }
    }

    private sealed record Descriptor(string Name, bool Directory, long? Length);

    private static List<Descriptor> ReadDescriptors(ComDataObject data, bool unicode) =>
        ReadMedium(data, unicode ? DescriptorsUnicode : DescriptorsAnsi, -1, TYMED.TYMED_HGLOBAL, medium =>
        {
            nint handle = medium.unionmember;
            nint start = GlobalLock(handle);
            if (start == 0) throw new IOException("无法读取来源的附件清单。");
            try
            {
                int stride = unicode ? 592 : 332;
                nuint size = GlobalSize(handle);
                if (size < 4) throw new IOException("来源的附件清单不完整。");
                int count = Marshal.ReadInt32(start);
                if (count < 0 || count > (int.MaxValue - 4) / stride || (nuint)(4 + count * stride) > size)
                    throw new IOException("未收到完整的附件列表，请先下载后再拖入。");
                var result = new List<Descriptor>(count);
                for (int i = 0; i < count; i++)
                {
                    nint item = start + 4 + i * stride;
                    int flags = Marshal.ReadInt32(item);
                    bool directory = (flags & 4) != 0 && (Marshal.ReadInt32(item, 36) & 16) != 0;
                    long? length = (flags & 64) != 0
                        ? ((long)(uint)Marshal.ReadInt32(item, 64) << 32) | (uint)Marshal.ReadInt32(item, 68)
                        : null;
                    string value = (unicode ? Marshal.PtrToStringUni(item + 72, 260) :
                        Marshal.PtrToStringAnsi(item + 72, 260)) ?? "";
                    int end = value.IndexOf('\0');
                    result.Add(new(end < 0 ? value : value[..end], directory, length));
                }
                return result;
            }
            finally { GlobalUnlock(handle); }
        });

    private static T ReadMedium<T>(ComDataObject data, string name, int index, TYMED types, Func<STGMEDIUM, T> read)
    {
        var format = new FORMATETC
        {
            cfFormat = unchecked((short)RegisterClipboardFormat(name)),
            dwAspect = DVASPECT.DVASPECT_CONTENT,
            lindex = index,
            tymed = types
        };
        data.GetData(ref format, out var medium);
        try
        {
            if (medium.unionmember == 0) throw new IOException("来源没有提供附件内容。");
            return read(medium);
        }
        finally { ReleaseStgMedium(ref medium); }
    }

    private static void StreamToFile(nint pointer, Stream output, CancellationToken ct, Action progress)
    {
        var stream = (IStream)Marshal.GetObjectForIUnknown(pointer);
        nint read = Marshal.AllocCoTaskMem(sizeof(int));
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                stream.Read(buffer, buffer.Length, read);
                int count = Marshal.ReadInt32(read);
                if (count == 0) break;
                if (count < 0 || count > buffer.Length) throw new IOException("未能读完附件，请先下载后再拖入。");
                output.Write(buffer, 0, count);
                progress();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            Marshal.FreeCoTaskMem(read);
            if (Marshal.IsComObject(stream)) Marshal.ReleaseComObject(stream);
        }
    }

    private static void MemoryToFile(nint handle, Stream output, long? expected, CancellationToken ct, Action progress)
    {
        long length = checked((long)GlobalSize(handle));
        if (expected is < 0 || expected > length) throw new IOException("附件内容不完整。");
        nint memory = GlobalLock(handle);
        if (memory == 0 && length != 0) throw new IOException("未能读取附件，请先下载后再拖入。");
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            long total = expected ?? length;
            for (long offset = 0; offset < total;)
            {
                ct.ThrowIfCancellationRequested();
                int count = (int)Math.Min(buffer.Length, total - offset);
                Marshal.Copy(memory + checked((nint)offset), buffer, 0, count);
                output.Write(buffer, 0, count);
                offset += count;
                progress();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (memory != 0) GlobalUnlock(handle);
        }
    }

    private string NewTemporaryFile()
    {
        _temporaryRoot ??= Directory.CreateTempSubdirectory("scifile-drop-").FullName;
        string path = Path.Combine(_temporaryRoot, Guid.NewGuid().ToString("N"));
        _temporaryFiles.Add(path);
        return path;
    }

    public void Dispose()
    {
        foreach (string file in _temporaryFiles)
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (_temporaryRoot is { } root)
        {
            try { Directory.Delete(root); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormat(string format);
    [DllImport("kernel32.dll")]
    private static extern nint GlobalLock(nint handle);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalUnlock(nint handle);
    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(nint handle);
    [DllImport("ole32.dll")]
    private static extern void ReleaseStgMedium(ref STGMEDIUM medium);
}
