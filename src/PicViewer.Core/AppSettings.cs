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

    /// <summary>Non-secret AI configuration schema marker (2 = connection profiles).</summary>
    public int AiSettingsVersion { get; set; } = 2;
    /// <summary>"builtin-api" (default), "dsh-cli" (compatibility), or an unknown legacy value awaiting user selection.</summary>
    public string AiTaggingEngine { get; set; } = AiEngines.BuiltinApi;
    public string? ActiveAiProfileId { get; set; }
    public List<AiConnectionProfile> AiProfiles { get; set; } = new();

    /// <summary>Tagging strategy: quick (visual only), smart (visual + conditional research), deep (full research).</summary>
    public string AiTaggingStrategy { get; set; } = string.Empty;
    /// <summary>Visual recognition connection bound by quick/smart (and explicit visual refresh).</summary>
    public string? AiVisualProfileId { get; set; }
    /// <summary>Research connection bound by deep/smart (and explicit source research).</summary>
    public string? AiResearchProfileId { get; set; }
    /// <summary>Smart follow-up source fields; all default off.</summary>
    public bool AiSmartRecheckCoser { get; set; }
    public bool AiSmartRecheckSourcePlatform { get; set; }
    public bool AiSmartRecheckSourceUrl { get; set; }
    /// <summary>Optional Smart batch set-based research reuse. Default off; explicit opt-in only.</summary>
    public bool AiSmartSetAcceleration { get; set; }
    /// <summary>Built-in API global concurrency ceiling (1..8, default 8).</summary>
    public int AiMaxConcurrency { get; set; } = AiTaggingStrategyRules.DefaultMaxConcurrency;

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

    // Legacy direct DeepSeek API fields. AiDeepSeekApiKey is read only by the migration
    // compatibility reader and must be removed after the key is verified in Windows Credential
    // Manager. The non-secret fields remain so old-version rollback can still read them.
    private string _aiDeepSeekApiKey = string.Empty;
    [JsonIgnore]
    public string AiDeepSeekApiKey
    {
        get => _aiDeepSeekApiKey;
        set => _aiDeepSeekApiKey = value ?? string.Empty;
    }

    [JsonPropertyName("AiDeepSeekApiKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyDeepSeekApiKeyWire
    {
        get => string.IsNullOrEmpty(_aiDeepSeekApiKey) ? null : _aiDeepSeekApiKey;
        set => _aiDeepSeekApiKey = value ?? string.Empty;
    }
    public string AiDeepSeekBaseUrl { get; set; } = AiEndpoint.OfficialDeepSeekBaseUrl;
    public string AiDeepSeekModel { get; set; } = "deepseek-flash";
    public string AiDeepSeekReasoningEffort { get; set; } = "high";
    public int AiDeepSeekTimeoutSeconds { get; set; } = 600;

    /// <summary>Stable id used for the local credential of a migrated legacy profile.</summary>
    public string AiLegacyMigrationId { get; set; } = string.Empty;
    /// <summary>Set after the user explicitly confirms migrating a plaintext key to a custom endpoint.</summary>
    public bool AiLegacyCustomEndpointConfirmed { get; set; }

    // Transient migration state (never serialized).
    [JsonIgnore] public bool AiMigrationPending { get; set; }
    [JsonIgnore] public bool AiMigrationNeedsCustomEndpointConfirmation { get; set; }
    [JsonIgnore] public bool AiMigrationConflict { get; set; }
    [JsonIgnore] public string? AiMigrationError { get; set; }
    [JsonIgnore] public string? AiMigrationCustomEndpoint { get; set; }

    public AppSettings()
    {
        var profile = AiConnectionProfile.CreateDefault();
        AiProfiles.Add(profile);
        ActiveAiProfileId = profile.Id;
    }

    public AiConnectionProfile? FindAiProfile(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        return AiProfiles.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public AiConnectionProfile? GetActiveAiProfile()
    {
        var active = FindAiProfile(ActiveAiProfileId);
        if (active is not null)
        {
            return active;
        }

        return AiProfiles.FirstOrDefault();
    }

    public string GetEffectiveTaggingStrategy()
    {
        var explicitStrategy = AiTaggingStrategies.Normalize(AiTaggingStrategy);
        if (explicitStrategy.Length > 0)
        {
            return explicitStrategy;
        }

        var active = GetActiveAiProfile();
        if (active is null)
        {
            return AiTaggingStrategies.Deep;
        }

        return string.Equals(active.Mode, AiTagModes.Visual, StringComparison.OrdinalIgnoreCase) ||
               string.Equals(active.Adapter, AiAdapters.ChatVision, StringComparison.OrdinalIgnoreCase)
            ? AiTaggingStrategies.Quick
            : AiTaggingStrategies.Deep;
    }

    public AiConnectionProfile? GetVisualAiProfile()
    {
        return string.IsNullOrWhiteSpace(AiVisualProfileId)
            ? null
            : FindAiProfile(AiVisualProfileId);
    }

    public AiConnectionProfile? GetResearchAiProfile()
    {
        return string.IsNullOrWhiteSpace(AiResearchProfileId)
            ? null
            : FindAiProfile(AiResearchProfileId);
    }

    private static bool IsVisualProfile(AiConnectionProfile? profile)
        => profile is not null &&
           (string.Equals(profile.Mode, AiTagModes.Visual, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(profile.Adapter, AiAdapters.ChatVision, StringComparison.OrdinalIgnoreCase));

    private static bool IsResearchProfile(AiConnectionProfile? profile)
        => profile is not null &&
           (string.Equals(profile.Mode, AiTagModes.Research, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(profile.Adapter, AiAdapters.DeepSeekResearch, StringComparison.OrdinalIgnoreCase));
}

public enum StartupCheckMode
{
    Background,
    Manual,
    Always
}

public sealed record AiMigrationResult(
    bool Completed,
    bool NeedsCustomEndpointConfirmation,
    bool Conflict,
    bool NeedsOverwriteConfirmation,
    string? Endpoint,
    string? Error);

public sealed partial class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _path;
    private readonly IAiCredentialStore _credentialStore;

    public SettingsStore(AppPaths paths, IAiCredentialStore? credentialStore = null)
    {
        _path = paths.SettingsPath;
        _credentialStore = credentialStore ?? new WindowsCredentialStore();
    }

    public AppSettings Load()
    {
        if (!File.Exists(_path))
        {
            var fresh = new AppSettings();
            NormalizeProfiles(fresh);
            TrySaveInitial(fresh);
            return fresh;
        }

        string json;
        try
        {
            json = File.ReadAllText(_path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new AppSettings();
        }

        AppSettings settings;
        try
        {
            settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
        }
        catch (JsonException)
        {
            return new AppSettings();
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return new AppSettings();
            }

            var root = document.RootElement;
            var hasVersionMarker = TryGetInt(root, "AiSettingsVersion", out var version) && version >= 2;
            var hasProfileSchema = HasProperty(root, "AiProfiles") || HasProperty(root, "ActiveAiProfileId");
            if (hasVersionMarker || hasProfileSchema)
            {
                settings.AiSettingsVersion = 2;
                NormalizeProfiles(settings);
                if (!string.IsNullOrWhiteSpace(settings.AiDeepSeekApiKey))
                {
                    // Defensive: never leave a plaintext legacy key accepted by a schema-2 file.
                    MigrateLegacyKey(settings, overwriteExistingCredential: false);
                }

                return settings;
            }

            MigrateLegacySettings(settings, root);
        }
        catch (JsonException)
        {
            return new AppSettings();
        }

        return settings;
    }

    /// <summary>
    /// Complete a pending legacy key migration after the user confirms a custom endpoint and/or
    /// explicitly agrees to replace a conflicting local credential.
    /// </summary>
    public AiMigrationResult CompleteLegacyMigration(
        AppSettings settings,
        bool confirmCustomEndpoint = false,
        bool overwriteExistingCredential = false)
    {
        if (confirmCustomEndpoint && settings.AiMigrationNeedsCustomEndpointConfirmation)
        {
            settings.AiLegacyCustomEndpointConfirmed = true;
        }

        return MigrateLegacyKey(settings, overwriteExistingCredential);
    }

    public void Save(AppSettings settings)
    {
        if (!string.IsNullOrEmpty(settings.AiDeepSeekApiKey))
        {
            throw new InvalidOperationException(
                "旧版 DeepSeek API Key 尚未安全迁移到本机凭据，已阻止保存设置以免丢失原 Key。");
        }

        NormalizeProfiles(settings);
        var strategyError = AiTaggingStrategyRules.ValidateSettings(settings);
        if (strategyError is not null)
        {
            throw new InvalidOperationException(strategyError);
        }

        WriteAtomic(settings);
    }

    /// <summary>
    /// Save strategy/profile references after stopping the worker. Roll back in-memory values when
    /// the settings file cannot be written.
    /// </summary>
    public AiOperationResult ApplyAiTaggingStrategyChange(
        AppSettings settings,
        string strategy,
        string? visualProfileId,
        string? researchProfileId,
        bool recheckCoser,
        bool recheckSourcePlatform,
        bool recheckSourceUrl,
        int maxConcurrency,
        bool? setAcceleration = null)
    {
        var previous = (
            Strategy: settings.AiTaggingStrategy,
            Visual: settings.AiVisualProfileId,
            Research: settings.AiResearchProfileId,
            Coser: settings.AiSmartRecheckCoser,
            Platform: settings.AiSmartRecheckSourcePlatform,
            Url: settings.AiSmartRecheckSourceUrl,
            SetAcceleration: settings.AiSmartSetAcceleration,
            Concurrency: settings.AiMaxConcurrency);
        settings.AiTaggingStrategy = AiTaggingStrategies.Normalize(strategy);
        settings.AiVisualProfileId = string.IsNullOrWhiteSpace(visualProfileId) ? null : visualProfileId.Trim();
        settings.AiResearchProfileId = string.IsNullOrWhiteSpace(researchProfileId) ? null : researchProfileId.Trim();
        settings.AiSmartRecheckCoser = recheckCoser;
        settings.AiSmartRecheckSourcePlatform = recheckSourcePlatform;
        settings.AiSmartRecheckSourceUrl = recheckSourceUrl;
        if (setAcceleration.HasValue)
        {
            settings.AiSmartSetAcceleration = setAcceleration.Value;
        }
        settings.AiMaxConcurrency = Math.Clamp(maxConcurrency, 1, 8);
        AiTaggingStrategyRules.NormalizeSettings(settings);
        var error = AiTaggingStrategyRules.ValidateSettings(settings);
        if (error is not null)
        {
            Restore();
            return new AiOperationResult(false, error);
        }

        try
        {
            Save(settings);
            return new AiOperationResult(true, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Restore();
            return new AiOperationResult(false, "无法保存 AI 策略设置：" + ex.Message);
        }

        void Restore()
        {
            settings.AiTaggingStrategy = previous.Strategy;
            settings.AiVisualProfileId = previous.Visual;
            settings.AiResearchProfileId = previous.Research;
            settings.AiSmartRecheckCoser = previous.Coser;
            settings.AiSmartRecheckSourcePlatform = previous.Platform;
            settings.AiSmartRecheckSourceUrl = previous.Url;
            settings.AiSmartSetAcceleration = previous.SetAcceleration;
            settings.AiMaxConcurrency = previous.Concurrency;
        }
    }

    private void NormalizeProfiles(AppSettings settings)
    {
        settings.AiProfiles ??= new List<AiConnectionProfile>();
        foreach (var profile in settings.AiProfiles)
        {
            if (string.IsNullOrWhiteSpace(profile.Id))
            {
                profile.Id = Guid.NewGuid().ToString("D");
            }
        }

        if (settings.FindAiProfile(settings.ActiveAiProfileId) is null)
        {
            settings.ActiveAiProfileId = settings.AiProfiles.FirstOrDefault()?.Id;
        }

        AiTaggingStrategyRules.NormalizeSettings(settings);
    }

    private void TrySaveInitial(AppSettings settings)
    {
        try
        {
            WriteAtomic(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void MigrateLegacySettings(AppSettings settings, JsonElement root)
    {
        settings.AiMigrationPending = false;
        settings.AiMigrationNeedsCustomEndpointConfirmation = false;
        settings.AiMigrationConflict = false;
        settings.AiMigrationError = null;
        settings.AiMigrationCustomEndpoint = null;

        var hadEngine = TryGetString(root, "AiTaggingEngine", out var rawEngine) &&
                        !string.IsNullOrWhiteSpace(rawEngine);
        var hadDeepSeekKey = !string.IsNullOrWhiteSpace(settings.AiDeepSeekApiKey);
        var engine = hadEngine ? rawEngine!.Trim() : string.Empty;
        var legacyDeepSeekConfig = hadDeepSeekKey ||
                                   string.Equals(engine, "deepseek-api", StringComparison.OrdinalIgnoreCase) ||
                                   HasProperty(root, "AiDeepSeekBaseUrl") ||
                                   HasProperty(root, "AiDeepSeekModel") ||
                                   HasProperty(root, "AiDeepSeekReasoningEffort") ||
                                   HasProperty(root, "AiDeepSeekTimeoutSeconds");

        settings.AiSettingsVersion = 2;
        settings.AiProfiles = new List<AiConnectionProfile>();
        settings.ActiveAiProfileId = null;

        if (!hadEngine)
        {
            if (HasProperty(root, "AiDshProvider") || HasProperty(root, "AiDshModel") ||
                HasProperty(root, "AiDshHome") || HasProperty(root, "AiDshExecutable") ||
                HasProperty(root, "AiDshInstallDirectory") || HasProperty(root, "AiDshTimeoutSeconds"))
            {
                settings.AiTaggingEngine = AiEngines.DshCli;
            }
            else if (legacyDeepSeekConfig && hadDeepSeekKey)
            {
                settings.AiTaggingEngine = AiEngines.DshCli;
            }
            else
            {
                settings.AiTaggingEngine = AiEngines.BuiltinApi;
                var defaultProfile = AiConnectionProfile.CreateDefault();
                settings.AiProfiles.Add(defaultProfile);
                settings.ActiveAiProfileId = defaultProfile.Id;
            }
        }
        else if (string.Equals(engine, "deepseek-api", StringComparison.OrdinalIgnoreCase))
        {
            settings.AiTaggingEngine = AiEngines.BuiltinApi;
        }
        else if (string.Equals(engine, AiEngines.DshCli, StringComparison.OrdinalIgnoreCase))
        {
            settings.AiTaggingEngine = AiEngines.DshCli;
        }
        else if (string.Equals(engine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
        {
            settings.AiTaggingEngine = AiEngines.BuiltinApi;
        }
        else
        {
            // Unknown engine: preserve it and wait for explicit user selection.
            settings.AiTaggingEngine = engine;
        }

        if (legacyDeepSeekConfig)
        {
            var legacyProfile = BuildLegacyProfile(root, settings);
            settings.AiProfiles.Add(legacyProfile);
            settings.ActiveAiProfileId = legacyProfile.Id;
            if (string.Equals(settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase) &&
                hadEngine && string.Equals(engine, "deepseek-api", StringComparison.OrdinalIgnoreCase))
            {
                settings.AiTaggingEngine = AiEngines.BuiltinApi;
            }
        }

        if (settings.AiProfiles.Count == 0 &&
            string.Equals(settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
        {
            var defaultProfile = AiConnectionProfile.CreateDefault();
            settings.AiProfiles.Add(defaultProfile);
            settings.ActiveAiProfileId = defaultProfile.Id;
        }

        NormalizeProfiles(settings);

        // Legacy plaintext key: migrate it before any normal save or worker startup.
        if (!string.IsNullOrWhiteSpace(settings.AiDeepSeekApiKey))
        {
            if (settings.AiProfiles.Count == 0)
            {
                var legacyProfile = BuildLegacyProfile(root, settings);
                settings.AiProfiles.Add(legacyProfile);
                settings.ActiveAiProfileId = legacyProfile.Id;
            }

            var migration = MigrateLegacyKey(settings, overwriteExistingCredential: false);
            if (!migration.Completed)
            {
                // Keep the original settings file untouched while migration is pending.
                return;
            }

            return;
        }

        // No secret to verify: persist the non-secret migration immediately.
        try
        {
            WriteAtomic(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            settings.AiMigrationPending = true;
            settings.AiMigrationError = "无法写入迁移后的设置文件：" + ex.Message;
        }
    }

    private AiConnectionProfile BuildLegacyProfile(JsonElement root, AppSettings settings)
    {
        var baseUrl = !string.IsNullOrWhiteSpace(settings.AiDeepSeekBaseUrl)
            ? settings.AiDeepSeekBaseUrl
            : AiEndpoint.OfficialDeepSeekBaseUrl;
        var model = !string.IsNullOrWhiteSpace(settings.AiDeepSeekModel) ? settings.AiDeepSeekModel : "deepseek-flash";
        var reasoning = !string.IsNullOrWhiteSpace(settings.AiDeepSeekReasoningEffort)
            ? settings.AiDeepSeekReasoningEffort
            : "high";
        var timeout = settings.AiDeepSeekTimeoutSeconds > 0 ? settings.AiDeepSeekTimeoutSeconds : 600;
        if (AiEndpoint.TryNormalizeBaseUrl(baseUrl, out var normalizedBase, out _))
        {
            baseUrl = normalizedBase;
        }

        var profileId = settings.AiLegacyMigrationId;
        if (!Guid.TryParse(profileId, out _))
        {
            // Scope restartable key migration to this settings file. Once committed the
            // stored ID stays stable even if the installation moves.
            profileId = string.IsNullOrWhiteSpace(settings.AiDeepSeekApiKey)
                ? Guid.NewGuid().ToString("D")
                : AiIdHelper.DeterministicGuid(
                    "MeowGallery.AiLegacyProfile",
                    Path.GetFullPath(_path).ToUpperInvariant(),
                    AiAdapters.DeepSeekResearch,
                    baseUrl,
                    model,
                    reasoning,
                    timeout.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        settings.AiLegacyMigrationId = profileId;

        return new AiConnectionProfile
        {
            Id = profileId,
            Name = "DeepSeek 联网研究",
            Adapter = AiAdapters.DeepSeekResearch,
            BaseUrl = baseUrl,
            Model = model,
            Mode = AiTagModes.Research,
            TimeoutSeconds = timeout,
            ReasoningEffort = reasoning
        };
    }

    private AiMigrationResult MigrateLegacyKey(AppSettings settings, bool overwriteExistingCredential)
    {
        settings.AiMigrationPending = false;
        settings.AiMigrationNeedsCustomEndpointConfirmation = false;
        settings.AiMigrationConflict = false;
        settings.AiMigrationError = null;
        settings.AiMigrationCustomEndpoint = null;

        var legacyKey = settings.AiDeepSeekApiKey;
        if (string.IsNullOrEmpty(legacyKey))
        {
            settings.AiMigrationPending = false;
            settings.AiLegacyCustomEndpointConfirmed = false;
            return new AiMigrationResult(true, false, false, false, null, null);
        }

        var profile = settings.AiProfiles.FirstOrDefault(p =>
                          string.Equals(p.Adapter, AiAdapters.DeepSeekResearch, StringComparison.OrdinalIgnoreCase) &&
                          (string.Equals(p.Id, settings.ActiveAiProfileId, StringComparison.OrdinalIgnoreCase) ||
                           settings.AiProfiles.Count == 1))
                      ?? settings.GetActiveAiProfile();
        if (profile is null)
        {
            settings.AiMigrationPending = true;
            settings.AiMigrationError = "旧版模板缺少可迁移的 DeepSeek 研究连接。";
            return PendingResult(settings);
        }

        if (!AiEndpoint.TryNormalizeBaseUrl(profile.BaseUrl, out var normalizedBase, out var urlError))
        {
            settings.AiMigrationPending = true;
            settings.AiMigrationError = "旧版 DeepSeek 地址无法迁移：" + urlError;
            return PendingResult(settings);
        }

        profile.BaseUrl = normalizedBase;
        var isOfficial = string.Equals(normalizedBase, AiEndpoint.OfficialDeepSeekBaseUrl, StringComparison.Ordinal);
        if (!isOfficial && !settings.AiLegacyCustomEndpointConfirmed)
        {
            settings.AiMigrationPending = true;
            settings.AiMigrationNeedsCustomEndpointConfirmation = true;
            settings.AiMigrationCustomEndpoint = normalizedBase;
            settings.AiMigrationError =
                $"旧版 DeepSeek API Key 将迁移到自定义地址 {normalizedBase}（仅当前 Windows 用户本机）。请先确认目标再继续。";
            return PendingResult(settings);
        }

        var target = AiCredentialService.GetTargetName(profile.Id, profile.Adapter, normalizedBase);
        var key = legacyKey.Trim();
        if (_credentialStore.TryRead(target, out var existing, out var readError))
        {
            if (!string.IsNullOrEmpty(existing) &&
                !string.Equals(existing, key, StringComparison.Ordinal))
            {
                if (!overwriteExistingCredential)
                {
                    settings.AiMigrationPending = true;
                    settings.AiMigrationConflict = true;
                    settings.AiMigrationError =
                        "本机凭据库中该连接已保存了不同的 API Key，未自动覆盖。请确认后再替换。";
                    return new AiMigrationResult(false, false, true, true, normalizedBase,
                        settings.AiMigrationError);
                }
            }

            if (string.IsNullOrEmpty(existing) || !string.Equals(existing, key, StringComparison.Ordinal))
            {
                if (!_credentialStore.TryWrite(target, key, out var writeError))
                {
                    settings.AiMigrationPending = true;
                    settings.AiMigrationError = "无法写入本机凭据：" + writeError;
                    return PendingResult(settings);
                }
            }
        }
        else
        {
            settings.AiMigrationPending = true;
            settings.AiMigrationError = "无法读取本机凭据库：" + readError;
            return PendingResult(settings);
        }

        if (!_credentialStore.TryRead(target, out var verify, out var verifyError) ||
            !string.Equals(verify, key, StringComparison.Ordinal))
        {
            settings.AiMigrationPending = true;
            settings.AiMigrationError = "写入后校验本机凭据失败：" +
                                        (string.IsNullOrWhiteSpace(verifyError) ? "读取值不一致" : verifyError);
            return PendingResult(settings);
        }

        settings.AiDeepSeekApiKey = string.Empty;
        settings.AiLegacyMigrationId = profile.Id;
        settings.AiLegacyCustomEndpointConfirmed = false;
        settings.AiMigrationPending = false;
        settings.AiMigrationNeedsCustomEndpointConfirmation = false;
        settings.AiMigrationConflict = false;
        settings.AiMigrationError = null;
        settings.AiMigrationCustomEndpoint = null;

        try
        {
            NormalizeProfiles(settings);
            WriteAtomic(settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Keep the in-memory plaintext flag so a retry and Save guard cannot silently lose it.
            settings.AiDeepSeekApiKey = legacyKey;
            settings.AiMigrationPending = true;
            settings.AiMigrationError = "本机凭据已写入，但无法安全替换设置文件；旧文件仍含明文 Key：" + ex.Message;
            return PendingResult(settings);
        }

        return new AiMigrationResult(true, false, false, false, normalizedBase, null);
    }

    private static AiMigrationResult PendingResult(AppSettings settings)
        => new(false, settings.AiMigrationNeedsCustomEndpointConfirmation,
            settings.AiMigrationConflict, settings.AiMigrationConflict,
            settings.AiMigrationCustomEndpoint, settings.AiMigrationError);

    private void WriteAtomic(AppSettings settings)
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

    private static bool HasProperty(JsonElement root, string name)
        => TryGetProperty(root, name, out _);

    private static bool TryGetProperty(JsonElement root, string name, out JsonElement value)
    {
        value = default;
        foreach (var property in root.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        return false;
    }

    private static bool TryGetString(JsonElement root, string name, out string? value)
    {
        value = null;
        if (!TryGetProperty(root, name, out var prop) || prop.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = prop.GetString();
        return true;
    }

    private static bool TryGetInt(JsonElement root, string name, out int value)
    {
        value = 0;
        return TryGetProperty(root, name, out var prop) &&
               prop.ValueKind == JsonValueKind.Number &&
               prop.TryGetInt32(out value);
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
