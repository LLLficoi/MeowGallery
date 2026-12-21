using System.IO;
using PicViewer.Core.Storage;

namespace PicViewer.Core;

/// <summary>
/// Resolves the small, fixed configuration area (ConfigRoot) separately from the movable
/// library data store (StoreRoot). An explicit --data-dir or environment variable creates an
/// isolated session where both roots are the same directory, preserving command-line/test semantics.
/// </summary>
public sealed class AppPaths
{
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;

    /// <summary>Fixed small directory containing bootstrap.json, settings.json and logs.</summary>
    public string ConfigRoot { get; }

    /// <summary>Movable store containing the SQLite catalog, thumbnails and store descriptor.</summary>
    public string StoreRoot { get; private set; }

    public bool IsIsolatedSession { get; }
    public bool IsUsingConfiguredStore { get; private set; }
    public string? BootstrapNotice { get; private set; }
    public BootstrapConfig? Bootstrap { get; private set; }

    public string SettingsPath => Path.Combine(ConfigRoot, "settings.json");
    public string BootstrapPath => Path.Combine(ConfigRoot, "bootstrap.json");
    public string BootstrapBackupPath => Path.Combine(ConfigRoot, "bootstrap.prev.json");
    public string CatalogPath => Path.Combine(StoreRoot, "library.sqlite");
    public string PreviousCatalogPath => Path.Combine(StoreRoot, "library.prev.sqlite");
    public string LegacyCatalogPath => Path.Combine(StoreRoot, "catalog.bin");
    public string LegacyCatalogBackupPath => Path.Combine(StoreRoot, "catalog.v1.bak");
    public string StoreDescriptorPath => Path.Combine(StoreRoot, "store.json");
    public string StoreLockPath => Path.Combine(StoreRoot, "store.lock");
    public string ThumbnailCacheDirectory => Path.Combine(StoreRoot, "thumbnails");
    public bool StoreDirectoryExists => Directory.Exists(StoreRoot);

    /// <summary>
    /// Normal session resolver: --data-dir (highest) / environment → isolated root;
    /// otherwise portable Data / %LOCALAPPDATA%\MeowGallery as ConfigRoot and read bootstrap.json.
    /// </summary>
    public AppPaths(string? dataDirectoryOverride = null)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable("MEOWGALLERY_DATA_DIR")
                              ?? Environment.GetEnvironmentVariable("PICVIEWER_DATA_DIR");
        var explicitRoot = !string.IsNullOrWhiteSpace(dataDirectoryOverride)
            ? dataDirectoryOverride
            : !string.IsNullOrWhiteSpace(fromEnvironment) ? fromEnvironment : null;

        if (explicitRoot is not null)
        {
            ConfigRoot = Path.GetFullPath(explicitRoot);
            Directory.CreateDirectory(ConfigRoot);
            StoreRoot = ConfigRoot;
            IsIsolatedSession = true;
            IsUsingConfiguredStore = false;
            return;
        }

        ConfigRoot = DefaultConfigRoot;
        StoreRoot = ConfigRoot;
        Directory.CreateDirectory(ConfigRoot);
        IsIsolatedSession = false;
        LoadBootstrapAtConfigRoot();
    }

    private AppPaths(string configRoot, bool fromConfigRoot)
    {
        ConfigRoot = Path.GetFullPath(configRoot);
        StoreRoot = ConfigRoot;
        Directory.CreateDirectory(ConfigRoot);
        IsIsolatedSession = false;
        LoadBootstrapAtConfigRoot();
    }

    /// <summary>
    /// Test/advanced host entry point: use a specific config root and honor its bootstrap pointer.
    /// Normal app startup uses the public constructor.
    /// </summary>
    public static AppPaths CreateForConfigRoot(string configRoot)
    {
        return new AppPaths(configRoot, fromConfigRoot: true);
    }

    public static string DefaultConfigRoot
    {
        get
        {
            var baseDir = AppContext.BaseDirectory;
            return File.Exists(Path.Combine(baseDir, "portable.flag"))
                ? Path.GetFullPath(Path.Combine(baseDir, "Data"))
                : Path.GetFullPath(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "MeowGallery"));
        }
    }

    private void LoadBootstrapAtConfigRoot()
    {
        var bootstrap = new BootstrapStore().Load(ConfigRoot, out var notice);
        BootstrapNotice = notice;
        if (bootstrap is not null && !string.IsNullOrWhiteSpace(bootstrap.ActiveStore))
        {
            try
            {
                StoreRoot = Path.GetFullPath(bootstrap.ActiveStore);
                Bootstrap = bootstrap;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                StoreRoot = ConfigRoot;
                BootstrapNotice = "bootstrap.json 中的数据位置无效，已使用默认位置。";
            }
        }
        else
        {
            StoreRoot = ConfigRoot;
        }

        IsUsingConfiguredStore = !PathComparer.Equals(StoreRoot, ConfigRoot);
    }

    /// <summary>Switch the in-memory active store after a validated pointer change.</summary>
    public void ApplyBootstrap(BootstrapConfig? bootstrap, string? fallbackStoreRoot = null)
    {
        Bootstrap = bootstrap;
        if (bootstrap is not null && !string.IsNullOrWhiteSpace(bootstrap.ActiveStore))
        {
            StoreRoot = Path.GetFullPath(bootstrap.ActiveStore);
        }
        else
        {
            StoreRoot = Path.GetFullPath(fallbackStoreRoot ?? ConfigRoot);
        }

        IsUsingConfiguredStore = !PathComparer.Equals(StoreRoot, ConfigRoot);
    }
}
