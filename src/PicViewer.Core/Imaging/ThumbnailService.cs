using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using PicViewer.Core.Models;

namespace PicViewer.Core.Imaging;

public sealed record ThumbnailCacheStats(
    int MemoryEntries,
    int MemoryCapacity,
    int DiskFiles,
    long DiskBytes,
    long GeneratedCount,
    long DiskHitCount,
    long MemoryHitCount,
    long FailureCount);

/// <summary>
/// Lazy, bounded-concurrency thumbnail pipeline:
/// in-memory LRU -> on-disk thumbnail cache -> WIC decode/downscale -> atomic cache write.
/// Keys include file path, length, last-write ticks and orientation so stale cache entries are ignored.
/// </summary>
public sealed class ThumbnailService : IDisposable
{
    public const int DefaultMaxDimension = 480;
    private string _cacheDirectory;
    private readonly int _maxDimension;
    private readonly LruCache<string, BitmapSource> _memory;
    private readonly SemaphoreSlim _decodeSlots;
    private readonly ConcurrentDictionary<string, Lazy<Task<BitmapSource?>>> _inFlight = new();
    private long _generatedCount;
    private long _diskHitCount;
    private long _memoryHitCount;
    private long _failureCount;
    private long _changeVersion;
    private int _cacheEpoch;
    private int _disposed;
    private string? _lastError;

    public ThumbnailService(string cacheDirectory, int maxDimension = DefaultMaxDimension, int? maxConcurrency = null)
    {
        if (maxDimension is < 64 or > 2048)
        {
            throw new ArgumentOutOfRangeException(nameof(maxDimension));
        }

        _cacheDirectory = cacheDirectory;
        _maxDimension = maxDimension;
        Directory.CreateDirectory(_cacheDirectory);
        _memory = new LruCache<string, BitmapSource>(256);
        var concurrency = maxConcurrency ?? Math.Clamp(Environment.ProcessorCount, 2, 6);
        _decodeSlots = new SemaphoreSlim(Math.Max(1, concurrency), Math.Max(1, concurrency));
    }

    public int MaxDimension => _maxDimension;
    public string CacheDirectory => Volatile.Read(ref _cacheDirectory);
    public long ChangeVersion => Volatile.Read(ref _changeVersion);
    public string? LastError => Volatile.Read(ref _lastError);

    public void SetCacheDirectory(string cacheDirectory)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var full = Path.GetFullPath(cacheDirectory);
        Directory.CreateDirectory(full);
        Volatile.Write(ref _cacheDirectory, full);
        Interlocked.Increment(ref _changeVersion);
    }

    public string GetCacheKey(ImageRecord record)
    {
        return BuildCacheKey(record, _maxDimension);
    }

    /// <summary>v4 key: stable ImageId + file signature; independent from the movable cache/source root.</summary>
    public static string BuildCacheKey(ImageRecord record, int maxDimension = DefaultMaxDimension)
    {
        var identity = record.ImageId != Guid.Empty
            ? record.ImageId.ToString("N")
            : "path:" + (string.IsNullOrEmpty(record.RelativePath) ? record.FilePath : record.RelativePath).ToUpperInvariant();
        var material = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"pv-thumb-v4|{maxDimension}|{identity}|{record.FileSize}|{record.ModifiedUtcTicks}|{record.Width}|{record.Height}|{record.Orientation}|{Path.GetExtension(record.FilePath).ToLowerInvariant()}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    /// <summary>Old v3 key used by the pre-SQLite release; only needed to carry cached thumbnails through migration.</summary>
    public static string GetLegacyCacheKey(ImageRecord record, int maxDimension = DefaultMaxDimension)
    {
        var material = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"pv-thumb-v3|{maxDimension}|{record.FilePath.ToUpperInvariant()}|{record.FileSize}|{record.ModifiedUtcTicks}|{record.Width}|{record.Height}|{record.Orientation}|{Path.GetExtension(record.FilePath).ToLowerInvariant()}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
    }

    public async Task<BitmapSource?> GetThumbnailAsync(ImageRecord record, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();

        var key = GetCacheKey(record);
        if (_memory.TryGet(key, out var cached))
        {
            Interlocked.Increment(ref _memoryHitCount);
            return cached;
        }

        var epoch = Volatile.Read(ref _cacheEpoch);
        var lazy = _inFlight.GetOrAdd(key, _ => CreateInFlight(key, record, epoch));
        Task<BitmapSource?> task;
        try
        {
            task = lazy.Value;
        }
        catch
        {
            RemoveInFlight(key, lazy);
            throw;
        }

        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            if (task.IsCompleted)
            {
                RemoveInFlight(key, lazy);
            }
        }
    }

    private Lazy<Task<BitmapSource?>> CreateInFlight(string key, ImageRecord record, int epoch)
    {
        Lazy<Task<BitmapSource?>>? lazy = null;
        lazy = new Lazy<Task<BitmapSource?>>(() =>
        {
            var task = LoadCoreAsync(key, record, epoch);
            _ = task.ContinueWith(
                _ => RemoveInFlight(key, lazy!),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
            return task;
        }, LazyThreadSafetyMode.ExecutionAndPublication);
        return lazy;
    }

    private void RemoveInFlight(string key, Lazy<Task<BitmapSource?>> lazy)
    {
        if (_inFlight.TryGetValue(key, out var current) && ReferenceEquals(current, lazy))
        {
            _inFlight.TryRemove(key, out _);
        }
    }

    private async Task<BitmapSource?> LoadCoreAsync(string key, ImageRecord record, int epoch)
    {
        if (_memory.TryGet(key, out var cached))
        {
            Interlocked.Increment(ref _memoryHitCount);
            return cached;
        }

        var cacheDirectory = CacheDirectory;
        var cachePath = GetCacheFilePath(key, record, cacheDirectory);
        if (File.Exists(cachePath))
        {
            try
            {
                var fromDisk = await Task.Run(() => LoadBitmap(cachePath)).ConfigureAwait(false);
                if (fromDisk is not null)
                {
                    _memory.Set(key, fromDisk);
                    Interlocked.Increment(ref _diskHitCount);
                    return fromDisk;
                }
            }
            catch (Exception ex) when (IsRecoverable(ex))
            {
                // A damaged or concurrently removed cache entry is simply regenerated.
                TryDelete(cachePath);
            }
        }

        await _decodeSlots.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_memory.TryGet(key, out cached))
            {
                Interlocked.Increment(ref _memoryHitCount);
                return cached;
            }

            if (File.Exists(cachePath))
            {
                try
                {
                    var fromDisk = await Task.Run(() => LoadBitmap(cachePath)).ConfigureAwait(false);
                    if (fromDisk is not null)
                    {
                        _memory.Set(key, fromDisk);
                        Interlocked.Increment(ref _diskHitCount);
                        return fromDisk;
                    }
                }
                catch (Exception ex) when (IsRecoverable(ex))
                {
                    TryDelete(cachePath);
                }
            }

            var result = await Task.Run(() =>
            {
                var oriented = ImageDecodeHelper.DecodeOriented(record, _maxDimension);
                var wrote = false;
                if (Volatile.Read(ref _cacheEpoch) == epoch)
                {
                    wrote = TryWriteCache(cachePath, oriented, UsePngCache(record), cacheDirectory);
                }

                return (Bitmap: (BitmapSource?)oriented, Wrote: wrote);
            }).ConfigureAwait(false);

            if (result.Bitmap is null)
            {
                Interlocked.Increment(ref _failureCount);
                return null;
            }

            _memory.Set(key, result.Bitmap);
            Interlocked.Increment(ref _generatedCount);
            if (result.Wrote)
            {
                Interlocked.Increment(ref _changeVersion);
            }

            return result.Bitmap;
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            _lastError = ex.Message;
            Interlocked.Increment(ref _failureCount);
            return null;
        }
        finally
        {
            _decodeSlots.Release();
        }
    }

    private static string GetCacheFilePath(string key, ImageRecord record, string cacheDirectory)
    {
        return Path.Combine(cacheDirectory, key + (UsePngCache(record) ? ".png" : ".jpg"));
    }

    public static bool UsePngCache(ImageRecord record)
    {
        var extension = Path.GetExtension(record.FilePath);
        return !(extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                 extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
                 extension.Equals(".jpe", StringComparison.OrdinalIgnoreCase) ||
                 extension.Equals(".jfif", StringComparison.OrdinalIgnoreCase));
    }

    private bool TryWriteCache(string cachePath, BitmapSource bitmap, bool png, string cacheDirectory)
    {
        string? temp = null;
        try
        {
            Directory.CreateDirectory(cacheDirectory);
            temp = Path.Combine(cacheDirectory, $".{Path.GetFileName(cachePath)}.{Guid.NewGuid():N}.tmp");
            BitmapEncoder encoder = png
                ? new PngBitmapEncoder()
                : new JpegBitmapEncoder { QualityLevel = 86 };
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       32 * 1024, FileOptions.WriteThrough))
            {
                encoder.Save(stream);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, cachePath, overwrite: true);
            temp = null;
            return true;
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return false;
        }
        finally
        {
            if (temp is not null)
            {
                TryDelete(temp);
            }
        }
    }

    private static BitmapSource LoadBitmap(string cachePath)
    {
        using var stream = new FileStream(cachePath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 16 * 1024, FileOptions.SequentialScan);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    public async Task<ThumbnailCacheStats> GetStatsAsync()
    {
        var diskFiles = 0;
        long diskBytes = 0;
        try
        {
            var cacheDirectory = CacheDirectory;
            await Task.Run(() =>
            {
                if (!Directory.Exists(cacheDirectory))
                {
                    return;
                }

                foreach (var file in Directory.EnumerateFiles(cacheDirectory))
                {
                    var extension = Path.GetExtension(file);
                    if (!extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) &&
                        !extension.Equals(".png", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        var info = new FileInfo(file);
                        diskFiles++;
                        diskBytes += info.Length;
                    }
                    catch (IOException)
                    {
                    }
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
        }

        return new ThumbnailCacheStats(
            _memory.Count,
            _memory.Capacity,
            diskFiles,
            diskBytes,
            Interlocked.Read(ref _generatedCount),
            Interlocked.Read(ref _diskHitCount),
            Interlocked.Read(ref _memoryHitCount),
            Interlocked.Read(ref _failureCount));
    }

    public async Task ClearCacheAsync()
    {
        Interlocked.Increment(ref _cacheEpoch);
        _memory.Clear();
        Interlocked.Increment(ref _changeVersion);
        var cacheDirectory = CacheDirectory;
        await Task.Run(() =>
        {
            if (!Directory.Exists(cacheDirectory))
            {
                return;
            }

            foreach (var file in Directory.EnumerateFiles(cacheDirectory))
            {
                var extension = Path.GetExtension(file);
                if (extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".png", StringComparison.OrdinalIgnoreCase) ||
                    extension.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(file);
                }
            }
        }).ConfigureAwait(false);
    }

    private static bool IsRecoverable(Exception ex)
    {
        return ex is IOException
            or UnauthorizedAccessException
            or NotSupportedException
            or ArgumentException
            or FormatException
            or InvalidOperationException
            or System.Runtime.InteropServices.COMException
            or OverflowException;
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _memory.Clear();
            _inFlight.Clear();
        }
    }
}
