using System.IO;
using System.Text;
using System.Text.Json;
using PicViewer.Core.Sqlite;

namespace PicViewer.Core.Storage;

public sealed class StoreDescriptor
{
    public int FormatVersion { get; set; } = 2;
    public string StoreId { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public string AppVersion { get; set; } = "1.1.0";
}

public static class StoreDescriptorStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static StoreDescriptor? TryLoad(string storeRoot)
    {
        try
        {
            var path = Path.Combine(storeRoot, "store.json");
            if (!File.Exists(path))
            {
                return null;
            }

            var descriptor = JsonSerializer.Deserialize<StoreDescriptor>(
                File.ReadAllText(path, Encoding.UTF8), JsonOptions);
            if (descriptor is null || descriptor.FormatVersion != 2 || !Guid.TryParse(descriptor.StoreId, out _))
            {
                return null;
            }

            return descriptor;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return null;
        }
    }

    public static bool IsValidStore(string storeRoot)
    {
        var descriptor = TryLoad(storeRoot);
        if (descriptor is null || !File.Exists(Path.Combine(storeRoot, "library.sqlite")))
        {
            return false;
        }

        try
        {
            using var connection = SqliteConnection.Open(Path.Combine(storeRoot, "library.sqlite"), readOnly: true);
            var version = connection.ExecuteScalarInt64("PRAGMA user_version");
            if (version < 1 || version > SqliteCatalogStore.SchemaVersion)
            {
                return false;
            }

            var storeId = ReadMeta(connection, "store_id");
            return string.Equals(storeId, descriptor.StoreId, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void Save(string storeRoot, StoreDescriptor descriptor)
    {
        Directory.CreateDirectory(storeRoot);
        var path = Path.Combine(storeRoot, "store.json");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       8 * 1024, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(JsonSerializer.Serialize(descriptor, JsonOptions));
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (Exception)
            {
            }
        }
    }

    public static string? ReadMeta(SqliteConnection connection, string key)
    {
        using var statement = connection.Prepare("SELECT value FROM meta WHERE key = $key");
        statement.Bind(1, key);
        return statement.Step() ? statement.GetString(0) : null;
    }
}
