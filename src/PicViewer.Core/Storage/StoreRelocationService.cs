using System.IO;

namespace PicViewer.Core.Storage;

public sealed record StoreCopyResult(Guid StoreId, long Revision, int ThumbnailFiles, long DatabaseBytes);

/// <summary>
/// Copies a live store to a new directory through a verified staging folder. The bootstrap pointer
/// is intentionally NOT modified here: callers switch it only after this method succeeds.
/// </summary>
public static class StoreRelocationService
{
    public static async Task<StoreCopyResult> CopyCurrentStoreAsync(
        AppPaths paths,
        string targetRoot,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var sourceRoot = Path.GetFullPath(paths.StoreRoot);
        var target = Path.GetFullPath(targetRoot);
        if (string.Equals(sourceRoot, target, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("新位置与当前数据位置相同。");
        }

        if (PathUtility.IsUnder(target, sourceRoot) || PathUtility.IsUnder(sourceRoot, target))
        {
            throw new InvalidOperationException("新位置不能位于当前数据区内部，也不能包含当前数据区。");
        }

        if (Directory.Exists(target) && Directory.EnumerateFileSystemEntries(target).Any())
        {
            throw new IOException($"目标目录不是空目录，未覆盖：{target}");
        }

        var parent = Path.GetDirectoryName(target)
                     ?? throw new InvalidOperationException("新位置缺少父目录。");
        Directory.CreateDirectory(parent);
        var staging = target + ".migration-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(staging);
        try
        {
            var sourceStore = new SqliteCatalogStore(sourceRoot);
            sourceStore.OpenExistingStore();
            var storeId = sourceStore.StoreId;
            var revision = sourceStore.Revision;
            var sourceDescriptor = StoreDescriptorStore.TryLoad(sourceRoot);
            if (sourceDescriptor is null)
            {
                throw new StoreCorruptedException(sourceRoot, "当前数据区缺少有效的 store.json。");
            }

            progress?.Report("正在复制图库索引…");
            var stagingDb = Path.Combine(staging, "library.sqlite");
            await sourceStore.BackupCurrentToAsync(stagingDb, cancellationToken).ConfigureAwait(false);

            if (File.Exists(Path.Combine(sourceRoot, "library.prev.sqlite")))
            {
                File.Copy(Path.Combine(sourceRoot, "library.prev.sqlite"),
                    Path.Combine(staging, "library.prev.sqlite"), overwrite: true);
            }

            if (!SqliteCatalogStore.IsHealthyDatabase(stagingDb, out var copiedStoreId) || copiedStoreId != storeId)
            {
                throw new StoreCorruptedException(sourceRoot, "复制后的索引校验失败，未切换缓存位置。");
            }

            progress?.Report("正在复制缩略图缓存…");
            var thumbnailFiles = await CopyThumbnailsAsync(paths.ThumbnailCacheDirectory,
                Path.Combine(staging, "thumbnails"), cancellationToken).ConfigureAwait(false);

            StoreDescriptorStore.Save(staging, new StoreDescriptor
            {
                FormatVersion = 2,
                StoreId = storeId.ToString("N"),
                CreatedAt = sourceDescriptor.CreatedAt,
                AppVersion = sourceDescriptor.AppVersion
            });

            if (Directory.Exists(target))
            {
                Directory.Delete(target, recursive: false);
            }

            Directory.Move(staging, target);
            var databaseBytes = new FileInfo(Path.Combine(target, "library.sqlite")).Length;
            progress?.Report("复制与校验完成。");
            return new StoreCopyResult(storeId, revision, thumbnailFiles, databaseBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Sqlite.SqliteException)
        {
            TryDeleteDirectory(staging);
            if (ex is LibraryStorageException)
            {
                throw;
            }

            throw new StoreUnavailableException(sourceRoot, $"复制图库数据失败：{ex.Message}", ex);
        }
        catch
        {
            TryDeleteDirectory(staging);
            throw;
        }
    }

    private static async Task<int> CopyThumbnailsAsync(string sourceDirectory, string destinationDirectory, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationDirectory);
        if (!Directory.Exists(sourceDirectory))
        {
            return 0;
        }

        var count = 0;
        foreach (var sourceFile in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relative = Path.GetRelativePath(sourceDirectory, sourceFile);
            var destinationFile = Path.Combine(destinationDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(destinationFile)!);
            try
            {
                await using var input = new FileStream(sourceFile, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
                await using var output = new FileStream(destinationFile, FileMode.Create, FileAccess.Write,
                    FileShare.None, 64 * 1024, FileOptions.Asynchronous | FileOptions.WriteThrough);
                await input.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                output.Flush(flushToDisk: true);
                count++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Thumbnails are regenerable. An in-flight cache file disappearing must not abort migration.
                if (File.Exists(sourceFile))
                {
                    throw;
                }
            }
        }

        return count;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception)
        {
        }
    }
}
