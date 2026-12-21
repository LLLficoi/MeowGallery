using System.IO;
using System.Text;
using System.Text.Json;

namespace PicViewer.Core.Storage;

public sealed class BootstrapConfig
{
    public int SchemaVersion { get; set; } = 1;
    public string ActiveStore { get; set; } = string.Empty;
    public string? PreviousStore { get; set; }
    public string? StoreId { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// Tiny pointer stored in ConfigRoot. It only decides which movable library store to open;
/// it is never where image metadata or thumbnails live (unless the default StoreRoot == ConfigRoot).
/// </summary>
public sealed class BootstrapStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public BootstrapConfig? Load(string configRoot, out string? notice)
    {
        notice = null;
        var mainPath = Path.Combine(configRoot, "bootstrap.json");
        var backupPath = Path.Combine(configRoot, "bootstrap.prev.json");
        if (TryRead(mainPath, out var config))
        {
            return config;
        }

        var mainExisted = File.Exists(mainPath);
        if (TryRead(backupPath, out var backup))
        {
            notice = mainExisted
                ? "bootstrap.json 无法读取，已使用上一份数据位置配置。"
                : "bootstrap.json 缺失，已使用上一份数据位置配置。";
            return backup;
        }

        if (mainExisted)
        {
            notice = "bootstrap.json 无法读取，已回退到默认数据位置。";
        }

        return null;
    }

    public BootstrapConfig Save(string configRoot, string activeStore, string? previousStore, string? storeId)
    {
        Directory.CreateDirectory(configRoot);
        var config = new BootstrapConfig
        {
            SchemaVersion = 1,
            ActiveStore = Path.GetFullPath(activeStore),
            PreviousStore = string.IsNullOrWhiteSpace(previousStore) ? null : Path.GetFullPath(previousStore),
            StoreId = storeId,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        var mainPath = Path.Combine(configRoot, "bootstrap.json");
        var backupPath = Path.Combine(configRoot, "bootstrap.prev.json");
        var temp = mainPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var json = JsonSerializer.Serialize(config, JsonOptions);
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       8 * 1024, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
            {
                writer.Write(json);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            if (File.Exists(mainPath))
            {
                File.Replace(temp, mainPath, backupPath, ignoreMetadataErrors: true);
            }
            else
            {
                File.Move(temp, mainPath);
            }

            return config;
        }
        finally
        {
            TryDelete(temp);
        }
    }

    private static bool TryRead(string path, out BootstrapConfig? config)
    {
        config = null;
        try
        {
            if (!File.Exists(path))
            {
                return false;
            }

            var json = File.ReadAllText(path, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<BootstrapConfig>(json, JsonOptions);
            if (parsed is null || string.IsNullOrWhiteSpace(parsed.ActiveStore))
            {
                return false;
            }

            config = parsed;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
        {
            return false;
        }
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
        catch (Exception)
        {
        }
    }
}
