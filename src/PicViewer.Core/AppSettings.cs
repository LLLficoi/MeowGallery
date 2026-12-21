using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed class AppSettings
{
    public double WindowWidth { get; set; } = 1540;
    public double WindowHeight { get; set; } = 960;
    public bool IsMaximized { get; set; }
    public PhotoSortField SortField { get; set; } = PhotoSortField.ModifiedDate;
    public bool SortDescending { get; set; } = true;
    public GalleryViewMode ViewMode { get; set; } = GalleryViewMode.Grid;
    public string? SelectedSource { get; set; }
    /// <summary>
    /// Background: show cached snapshot first and reconcile sources after the first frame (recommended).
    /// Manual: never auto-scan on launch; F5/refresh does it. Always: start reconciliation immediately.
    /// </summary>
    public StartupCheckMode StartupCheckMode { get; set; } = StartupCheckMode.Background;
    /// <summary>
    /// Preferences: when true, newly discovered images enqueue an AI tagging run (manual Override
    /// is always preserved). Default off; enabling does not retroactively tag existing images.
    /// </summary>
    public bool AutoTagOnImport { get; set; }
    /// <summary>
    /// Interface language for tag type/value labels in the tag panels. "zh-CN" (default) or "en-US".
    /// Storage keys stay English; tag definitions carry Chinese name and optional English name.
    /// </summary>
    public string TagDisplayLanguage { get; set; } = "zh-CN";

    // AI worker configuration. The first shipped engine invokes the installed DSH CLI
    // headlessly; the engine key leaves room for a future direct API-key provider.
    public string AiTaggingEngine { get; set; } = "dsh-cli";
    /// <summary>Optional override: DeepSeek Harness.exe / Electron executable or dsh launcher.</summary>
    public string AiDshExecutable { get; set; } = string.Empty;
    /// <summary>Optional override: directory containing lib/bin.js (may point inside app.asar).</summary>
    public string AiDshInstallDirectory { get; set; } = string.Empty;
    /// <summary>Optional override: DSH_HOME. Empty means environment DSH_HOME or %USERPROFILE%\.dsh.</summary>
    public string AiDshHome { get; set; } = string.Empty;
    public string AiDshProvider { get; set; } = "deepseek-account";
    public string AiDshModel { get; set; } = "deepseek-flash";
    public string AiDshReasoningEffort { get; set; } = "low";
    public int AiDshTimeoutSeconds { get; set; } = 240;
    /// <summary>Reuse the signed-in DSH account/credential store for the headless CLI invocation.</summary>
    public bool AiDshUseStoredAuth { get; set; } = true;

    // Direct DeepSeek API research worker. It uses the server-side deepseek_web_search
    // (image + deep search when thinking is enabled) and deepseek_read_url tools.
    // The API key is local-only; DEEPSEEK_API_KEY in the environment is used as a fallback.
    public string AiDeepSeekApiKey { get; set; } = string.Empty;
    public string AiDeepSeekBaseUrl { get; set; } = "https://api.deepseek.com";
    public string AiDeepSeekModel { get; set; } = "deepseek-flash";
    public string AiDeepSeekReasoningEffort { get; set; } = "high";
    public int AiDeepSeekTimeoutSeconds { get; set; } = 600;
}

public enum StartupCheckMode
{
    Background,
    Manual,
    Always
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path;

    public SettingsStore(AppPaths paths)
    {
        _path = paths.SettingsPath;
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return new AppSettings();
            }

            var json = File.ReadAllText(_path, Encoding.UTF8);
            return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $"settings.{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            TryDelete(temp);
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
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
