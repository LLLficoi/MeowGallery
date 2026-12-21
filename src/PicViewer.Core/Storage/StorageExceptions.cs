using System.IO;

namespace PicViewer.Core.Storage;

public class LibraryStorageException : IOException
{
    public LibraryStorageException(string storeRoot, string message, Exception? inner = null)
        : base(message, inner)
    {
        StoreRoot = storeRoot;
    }

    public string StoreRoot { get; }
}

public sealed class StoreUnavailableException : LibraryStorageException
{
    public StoreUnavailableException(string storeRoot, string message, Exception? inner = null)
        : base(storeRoot, message, inner)
    {
    }
}

public sealed class StoreCorruptedException : LibraryStorageException
{
    public StoreCorruptedException(string storeRoot, string message, Exception? inner = null)
        : base(storeRoot, message, inner)
    {
    }
}
