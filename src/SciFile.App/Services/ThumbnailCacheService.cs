using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using SciFile.Core.Domain;

namespace SciFile.App.Services;

/// <summary>
/// 缩略图两级缓存：64 MiB 内存 LRU + 1 GiB 磁盘缓存（以 objectGuid + revision + size + coverVersion + pathHash 为键，杜绝跨库/重建后错图）。
/// </summary>
public sealed class ThumbnailCacheService
{
    private const int GeneratorVersion = 3;
    private const long MaxMemoryBytes = 64L * 1024 * 1024;
    private const long MaxDiskBytes = 1024L * 1024 * 1024;

    private sealed record MemoryEntry(BitmapSource Image, long EstimatedBytes);

    private readonly string _diskCacheDir;
    private readonly object _lock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, MemoryEntry Entry)>> _memMap = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, MemoryEntry Entry)> _memLru = new();
    private long _currentMemoryBytes;

    private sealed class Flight
    {
        public readonly CancellationTokenSource Stop = new();
        public Task<BitmapSource?> Result = null!;
        public int Readers;
    }

    private readonly Dictionary<string, Flight> _pending = new();
    private readonly HashSet<Task> _running = [];
    private readonly Queue<(string Path, BitmapSource Image, int Epoch)> _writes = [];
    private readonly object _diskGate = new();
    private Task _writer = Task.CompletedTask;
    private bool _writing;
    private bool _stopped;
    private int _epoch;
    private long _diskBytes;
    private readonly Task _initial;

    private readonly SciFile.Core.Projects.ProjectStorageGuard? _storage;
    public ThumbnailCacheService(string diskCacheDir, SciFile.Core.Projects.ProjectStorageGuard? storage = null)
    {
        _storage = storage;
        _storage?.RequireCurrent();
        _diskCacheDir = Path.GetFullPath(diskCacheDir);
        Directory.CreateDirectory(_diskCacheDir);
        _initial = Task.Run(() =>
        {
            lock (_diskGate)
            {
                CleanupLegacyVersionFiles();
                try
                {
                    _diskBytes = new DirectoryInfo(_diskCacheDir).EnumerateFiles("*.png").Sum(f => f.Length);
                    TrimDiskCacheIfNeeded();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        });
    }

    public async Task<BitmapSource?> GetOrCreateThumbnailAsync(
        string objectGuid, long revision, long sizeBytes, string sourcePath, int decodeWidth = 240,
        long coverVersion = 0, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(objectGuid) || string.IsNullOrWhiteSpace(sourcePath)) return null;
        string prefix = $"{objectGuid.Trim().ToLowerInvariant()}_r{revision}_s{sizeBytes}_c{coverVersion}_h{ComputeShortPathHash(sourcePath)}";
        string key = $"{prefix}_w{decodeWidth}_v{GeneratorVersion}";
        Flight flight;
        lock (_lock)
        {
            if (_stopped) return null;
            if (_memMap.TryGetValue(key, out var node))
            {
                _memLru.Remove(node);
                _memLru.AddFirst(node);
                return node.Value.Entry.Image;
            }
            if (!_pending.TryGetValue(key, out flight!))
            {
                flight = new Flight();
                _pending.Add(key, flight);
                var token = flight.Stop.Token;
                int epoch = _epoch;
                // 快速跳回 PDF 时，右栏可能已经渲染完成。用同一版本的预览生成小图，避免重新打开原件。
                BitmapSource? preview = decodeWidth == 240 && Path.GetExtension(sourcePath).Equals(".pdf", StringComparison.OrdinalIgnoreCase)
                    ? _memMap.GetValueOrDefault($"{prefix}_w640_v{GeneratorVersion}")?.Value.Entry.Image : null;
                flight.Result = Task.Run(() => GenerateAsync(key, sourcePath, decodeWidth, epoch, preview, token), token);
                _running.RemoveWhere(t => t.IsCompleted);
                _running.Add(flight.Result);
            }
            flight.Readers++;
        }
        try
        {
            return await flight.Result.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                if (--flight.Readers == 0)
                {
                    if (_pending.GetValueOrDefault(key) == flight) _pending.Remove(key);
                    if (!flight.Result.IsCompleted) flight.Stop.Cancel();
                    flight.Stop.Dispose();
                }
            }
        }
    }

    private async Task<BitmapSource?> GenerateAsync(string key, string path, int width, int epoch, BitmapSource? preview, CancellationToken ct)
    {
        string target = Path.Combine(_diskCacheDir, key + ".png");
        BitmapSource? image = File.Exists(target)
            ? (await PreviewService.LoadThumbnailAsync(target, 0, ct).ConfigureAwait(false)).Image : null;
        bool save = image is null;
        if (image is null && preview is not null)
            image = PreviewBitmap.FitInside(preview, width);
        image ??= (await PreviewService.LoadThumbnailAsync(path, width, ct).ConfigureAwait(false)).Image;
        if (image is null) return null;
        lock (_lock)
        {
            ct.ThrowIfCancellationRequested();
            if (epoch != _epoch || _stopped) return null;
            PutMemory(key, image);
            if (save && _writes.Count < 16)
            {
                _writes.Enqueue((target, image, epoch));
                if (!_writing)
                {
                    _writing = true;
                    _writer = Task.Run(DrainWritesAsync);
                }
            }
        }
        return image;
    }

    private async Task DrainWritesAsync()
    {
        await _initial.ConfigureAwait(false);
        while (true)
        {
            (string Path, BitmapSource Image, int Epoch) item;
            lock (_lock)
            {
                if (!_writes.TryDequeue(out item)) { _writing = false; return; }
            }
            lock (_diskGate)
            {
                if (item.Epoch == Volatile.Read(ref _epoch)) SaveToDiskAtomically(item.Path, item.Image);
            }
        }
    }

    private void Invalidate()
    {
        _epoch++;
        foreach (var flight in _pending.Values) flight.Stop.Cancel();
        _pending.Clear();
        _writes.Clear();
        ClearMemoryCache();
    }

    public async Task StopAsync()
    {
        Task[] workers;
        lock (_lock)
        {
            _stopped = true;
            Invalidate();
            workers = [.. _running, _writer, _initial];
            _running.Clear();
        }
        try { await Task.WhenAll(workers).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
    }

    public Task ClearAllCacheAsync()
    {
        lock (_lock) Invalidate();
        return Task.Run(() =>
        {
            lock (_diskGate)
            {
                ClearDiskCache();
                _diskBytes = new DirectoryInfo(_diskCacheDir).EnumerateFiles("*.png").Sum(f => f.Length);
            }
        });
    }

    public void ClearMemoryCache()
    {
        lock (_lock)
        {
            _memMap.Clear();
            _memLru.Clear();
            _currentMemoryBytes = 0;
        }
    }

    private void ClearDiskCache()
    {
        try
        {
            if (_storage?.IsCurrent() != false && Directory.Exists(_diskCacheDir))
            {
                foreach (string file in Directory.EnumerateFiles(_diskCacheDir))
                {
                    if (_storage?.IsCurrent() == false) return;
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch
        {
        }
    }

    private static string ComputeShortPathHash(string sourcePath)
    {
        string key = PathNormalizer.ToPathKey(sourcePath);
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();
    }

    private void CleanupLegacyVersionFiles()
    {
        try
        {
            if (_storage?.IsCurrent() == false || !Directory.Exists(_diskCacheDir))
            {
                return;
            }

            foreach (string file in Directory.EnumerateFiles(_diskCacheDir, "*.png"))
            {
                if (file.EndsWith("_v1.png", StringComparison.OrdinalIgnoreCase) ||
                    file.EndsWith("_v2.png", StringComparison.OrdinalIgnoreCase))
                {
                    if (_storage?.IsCurrent() == false) return;
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch
        {
        }
    }

    private void PutMemory(string key, BitmapSource image)
    {
        long estimated = Math.Max(16 * 1024L, (long)image.PixelWidth * image.PixelHeight * 4L);
        lock (_lock)
        {
            if (_memMap.TryGetValue(key, out var existing))
            {
                _currentMemoryBytes -= existing.Value.Entry.EstimatedBytes;
                _memLru.Remove(existing);
                _memMap.Remove(key);
            }

            var node = new LinkedListNode<(string, MemoryEntry)>((key, new MemoryEntry(image, estimated)));
            _memLru.AddFirst(node);
            _memMap[key] = node;
            _currentMemoryBytes += estimated;

            while (_currentMemoryBytes > MaxMemoryBytes && _memLru.Last is not null)
            {
                var last = _memLru.Last;
                _currentMemoryBytes -= last.Value.Entry.EstimatedBytes;
                _memMap.Remove(last.Value.Key);
                _memLru.RemoveLast();
            }
        }
    }

    private void SaveToDiskAtomically(string targetPath, BitmapSource image)
    {
        string tempPath = targetPath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            if (_storage?.IsCurrent() == false) return;
            Directory.CreateDirectory(_diskCacheDir);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(image));
            using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                encoder.Save(fs);
            }

            long before = File.Exists(targetPath) ? new FileInfo(targetPath).Length : 0;
            long size = new FileInfo(tempPath).Length;
            if (_storage?.IsCurrent() == false) return;
            File.Move(tempPath, targetPath, overwrite: true);
            _diskBytes += size - before;
            TrimDiskCacheIfNeeded();
        }
        catch
        {
        }
        finally { try { if (_storage?.IsCurrent() != false) File.Delete(tempPath); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    private void TrimDiskCacheIfNeeded()
    {
        if (_diskBytes <= MaxDiskBytes) return;
        try
        {
            var files = new DirectoryInfo(_diskCacheDir)
                .EnumerateFiles("*.png")
                .OrderBy(f => f.LastAccessTimeUtc)
                .ToList();
            _diskBytes = files.Sum(f => f.Length);
            foreach (FileInfo file in files)
            {
                if (_diskBytes <= MaxDiskBytes * 9 / 10)
                {
                    break;
                }
                long size = file.Length;
                if (_storage?.IsCurrent() == false) return;
                file.Delete();
                _diskBytes -= size;
            }
        }
        catch
        {
        }
    }
}
