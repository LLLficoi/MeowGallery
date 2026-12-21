using System.IO;

namespace PicViewer.Core.Storage;

public sealed class StoreInUseException : LibraryStorageException
{
    public StoreInUseException(string storeRoot, string message, Exception? inner = null)
        : base(storeRoot, message, inner)
    {
    }
}

/// <summary>
/// Process-level exclusive lock for a store root. SQLite itself serializes writers, but the lock
/// also prevents a relocation from reading a store mid-write or two instances scanning/relocating.
/// </summary>
public sealed class StoreLock : IDisposable
{
    private FileStream? _stream;

    private StoreLock(FileStream stream)
    {
        _stream = stream;
    }

    public static StoreLock Acquire(string storeRoot, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(storeRoot);
        var lockPath = Path.Combine(storeRoot, "store.lock");
        try
        {
            var stream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
                1, FileOptions.WriteThrough);
            return new StoreLock(stream);
        }
        catch (IOException ex)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new StoreInUseException(storeRoot, $"图库数据目录正由另一个喵喵图库实例使用：{storeRoot}", ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new StoreUnavailableException(storeRoot, $"无法写入图库数据目录：{storeRoot}", ex);
        }
    }

    public void Dispose()
    {
        var stream = Interlocked.Exchange(ref _stream, null);
        if (stream is not null)
        {
            try
            {
                stream.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }
}
