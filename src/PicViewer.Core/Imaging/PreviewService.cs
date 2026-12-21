using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using PicViewer.Core.Models;

namespace PicViewer.Core.Imaging;

/// <summary>
/// Bounded high-resolution preview cache. Previews are decoded near the display size with WIC,
/// kept in a small in-memory LRU, and cancelled when the selection changes.
/// </summary>
public sealed class PreviewService : IDisposable
{
    private readonly LruCache<string, BitmapSource> _memory = new(6);
    private readonly SemaphoreSlim _decodeSlots;
    private int _disposed;
    private string? _lastError;

    public PreviewService(int maxConcurrency = 2)
    {
        _decodeSlots = new SemaphoreSlim(Math.Max(1, maxConcurrency), Math.Max(1, maxConcurrency));
    }

    public string? LastError => Volatile.Read(ref _lastError);

    public async Task<BitmapSource?> GetPreviewAsync(ImageRecord record, int maxDimension, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        maxDimension = Math.Clamp(maxDimension, 128, 4096);
        var key = BuildKey(record, maxDimension);
        if (_memory.TryGet(key, out var cached))
        {
            return cached;
        }

        await _decodeSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_memory.TryGet(key, out cached))
            {
                return cached;
            }

            var bitmap = await Task.Run(
                () => ImageDecodeHelper.DecodeOriented(record, maxDimension),
                cancellationToken).ConfigureAwait(false);
            _memory.Set(key, bitmap);
            return bitmap;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            _lastError = ex.Message;
            return null;
        }
        finally
        {
            _decodeSlots.Release();
        }
    }

    private static string BuildKey(ImageRecord record, int maxDimension)
    {
        var material = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"pv-preview-v2|{maxDimension}|{record.FilePath.ToUpperInvariant()}|{record.FileSize}|{record.ModifiedUtcTicks}|{record.Width}|{record.Height}|{record.Orientation}");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToHexString(hash.AsSpan(0, 16)).ToLowerInvariant();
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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _memory.Clear();
        }
    }
}
