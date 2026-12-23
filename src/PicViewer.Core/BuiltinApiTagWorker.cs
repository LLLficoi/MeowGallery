using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using PicViewer.Core.Models;

namespace PicViewer.Core;

/// <summary>
/// In-process API tagging worker. It never launches DSH, never writes library tags directly,
/// and only delivers results through the existing outbox/inbox bridge after strict validation.
/// </summary>
public sealed class BuiltinApiTagWorker : IAiTaggingWorker, IDisposable
{
    private sealed class ConnectionRuntime
    {
        public required AiConnectionProfile Profile { get; init; }
        public required AiExecutionBinding Binding { get; init; }
        public required string PauseKey { get; init; }
        public string? PauseReason { get; set; }
        public AiCredentialResolution? Credential { get; set; }
        public string? AvailabilityError { get; set; }
        public string? LastStatus { get; set; }
        public bool IsUsable => PauseReason is null && AvailabilityError is null &&
                                Credential is { HasKey: true };
    }

    private sealed class ThrottleState
    {
        public int EffectiveLimit { get; set; }
        public DateTimeOffset? CooldownUntil { get; set; }
        public int SuccessStreak { get; set; }
    }

    private readonly AiTagQueueService _queue;
    private readonly LibraryService _library;
    private readonly IAiCredentialStore _credentialStore;
    private readonly AiLocalStateStore _localState;
    private readonly TaggingHarness _harness;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly HttpClient? _httpClient;
    private readonly int _maxRateLimitRetries;
    private readonly string _engineSelection;
    private readonly int _configuredConcurrency;
    private readonly bool _deepStrategy;
    private readonly bool _smartStrategy;
    private readonly Dictionary<string, ConnectionRuntime> _runtimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ThrottleState> _throttles = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _throttleSync = new();
    private readonly ConcurrentDictionary<Guid, AiClaimedStageRun> _claimedStages = new();
    private ConnectionRuntime? _active;
    private string? _configurationError;
    private bool _deferredRateLimits;

    public BuiltinApiTagWorker(
        AiTagQueueService queue,
        LibraryService library,
        AppSettings settings,
        HttpClient? httpClient = null,
        IAiCredentialStore? credentialStore = null,
        AiLocalStateStore? localStateStore = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        int maxRateLimitRetries = AiApiTransport.DefaultMaxRateLimitRetries)
    {
        _queue = queue;
        _library = library;
        _credentialStore = credentialStore ?? new WindowsCredentialStore();
        _localState = localStateStore ?? new AiLocalStateStore();
        _delay = delay ?? Task.Delay;
        _httpClient = httpClient;
        _maxRateLimitRetries = maxRateLimitRetries;
        _engineSelection = (settings.AiTaggingEngine ?? string.Empty).Trim();
        _harness = new TaggingHarness(library, httpClient, delay, maxRateLimitRetries);
        _configuredConcurrency = Math.Clamp(settings.AiMaxConcurrency <= 0 ? AiTaggingStrategyRules.DefaultMaxConcurrency : settings.AiMaxConcurrency, 1, 8);

        if (settings.AiMigrationPending)
        {
            _configurationError = settings.AiMigrationError ?? "旧版 AI 凭据迁移尚未完成，请先处理迁移提示。";
            return;
        }

        if (!string.Equals(_engineSelection, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
        {
            _configurationError = "当前 AI 引擎不是内置 API：" + _engineSelection;
            return;
        }

        AiTaggingStrategyRules.NormalizeSettings(settings);
        var selectedBindings = AiTaggingStrategyRules.ResolveBindings(settings);
        _deepStrategy = selectedBindings.Strategy == AiTaggingStrategies.Deep;
        _smartStrategy = selectedBindings.Strategy == AiTaggingStrategies.Smart;
        _configurationError = AiTaggingStrategyRules.ValidateSettings(settings);
        if (_configurationError is not null)
        {
            return;
        }

        // ActiveAiProfileId also serves unrelated features. Only explicit strategy bindings
        // authorize tags, with the optional Deep visual binding restricted to visual refresh.
        var primaryId = _deepStrategy ? selectedBindings.ResearchProfileId : selectedBindings.VisualProfileId;
        foreach (var candidate in settings.AiProfiles)
        {
            var visual = selectedBindings.Visual?.ProfileId == candidate.Id;
            var research = selectedBindings.Research?.ProfileId == candidate.Id &&
                           selectedBindings.Strategy != AiTaggingStrategies.Quick;
            if (!visual && !research)
            {
                continue;
            }

            var profile = candidate.Clone();
            AiProfileRules.Normalize(profile);
            if (AiProfileRules.Validate(profile).Count != 0)
            {
                continue;
            }

            var runtime = new ConnectionRuntime
            {
                Profile = profile,
                Binding = AiExecutionBinding.ForProfile(profile),
                PauseKey = profile.Id + "/" + AiEndpoint.GetEndpointHash(profile)
            };
            runtime.PauseReason = _localState.GetPauseReason(runtime.PauseKey);
            _runtimes[runtime.PauseKey] = runtime;
            if (string.Equals(profile.Id, primaryId, StringComparison.OrdinalIgnoreCase))
            {
                _active = runtime;
            }
        }

        if (_active is null && _runtimes.Count > 0)
        {
            _active = _runtimes.Values.First();
        }

        if (_active is null && _configurationError is null)
        {
            _configurationError = "未配置有效的模型连接。";
        }

        RefreshAllConnections();
    }

    public BuiltinApiTagWorker(
        AiTagQueueService queue,
        AppSettings settings,
        LibraryService library,
        HttpClient? httpClient = null)
        : this(queue, library, settings, httpClient)
    {
    }

    internal void EnableDeferredRateLimits() => _deferredRateLimits = true;

    public AiConnectionProfile? Profile => _active?.Profile.Clone();
    public bool IsAvailable => _configurationError is null && _runtimes.Values.Any(r => r.IsUsable);
    public string? ConfigurationError => _configurationError ?? _active?.AvailabilityError;
    public string? PauseReason => _active?.PauseReason;
    public AiCredentialSource CredentialSource => _active?.Credential?.Source ?? AiCredentialSource.None;
    public string? CredentialError => _active?.Credential?.Error;
    public string PauseKey => _active?.PauseKey ?? string.Empty;
    public int MaxConcurrency => _configuredConcurrency;

    public IReadOnlyDictionary<string, string> PausedConnectionReasons
        => _runtimes.Values
            .Where(r => r.PauseReason is not null)
            .ToDictionary(r => r.Profile.Id, r => r.PauseReason!,
                StringComparer.OrdinalIgnoreCase);

    public string DisplayStatus
    {
        get
        {
            if (_configurationError is not null)
            {
                return "内置 API：不可用 · " + _configurationError;
            }

            var usable = _runtimes.Values.Where(r => r.IsUsable).ToList();
            if (usable.Count == 0)
            {
                var active = _active;
                if (active is null)
                {
                    return "内置 API：等待可用配置或凭据";
                }

                if (active.LastStatus is not null)
                {
                    return active.LastStatus;
                }

                if (active.PauseReason is not null)
                {
                    return "内置 API：" + (active.PauseReason == AiPauseReasons.MissingCredential
                        ? "等待凭据"
                        : "已暂停");
                }

                return "内置 API：等待可用配置或凭据";
            }

            var shown = usable.FirstOrDefault(r => ReferenceEquals(r, _active)) ?? usable[0];
            var profile = shown.Profile;
            var credential = shown.Credential!.Source == AiCredentialSource.EnvironmentFallback
                ? "Key 来自环境变量 DEEPSEEK_API_KEY"
                : "本机凭据已保存";
            var paused = _runtimes.Values.Where(r => r.PauseReason is not null).ToList();
            var suffix = usable.Count > 1 ? $" · 已配置 {usable.Count} 个连接" : string.Empty;
            if (paused.Count > 0)
            {
                suffix += " · 暂停：" + string.Join("、", paused.Select(r =>
                    $"{r.Profile.Name}（{(r.PauseReason == AiPauseReasons.Authentication ? "鉴权失败" : "等待凭据/恢复")}）"));
            }

            return $"内置 API：可用 · {profile.Name} · {AiProfileRules.AdapterDisplayName(profile.Adapter)} · " +
                   $"{profile.Model} · {credential} · {AiTagScope.BuildUploadDescription(profile)}{suffix}";
        }
    }

    public void Resume()
    {
        if (_configurationError is not null)
        {
            return;
        }

        foreach (var runtime in _runtimes.Values)
        {
            _localState.ClearPaused(runtime.PauseKey);
            runtime.PauseReason = null;
            runtime.AvailabilityError = null;
            runtime.LastStatus = null;
        }

        RefreshAllConnections();
    }

    private void RefreshAllConnections()
    {
        if (_configurationError is not null)
        {
            return;
        }

        foreach (var runtime in _runtimes.Values)
        {
            RefreshRuntime(runtime);
        }
    }

    private void RefreshRuntime(ConnectionRuntime runtime)
    {
        if (runtime.PauseReason == AiPauseReasons.StateUnavailable)
        {
            runtime.AvailabilityError = "无法读取本机暂停状态，已停止发送。请检查权限或文件后重试。";
            runtime.LastStatus = runtime.AvailabilityError;
            return;
        }

        if (string.Equals(runtime.PauseReason, AiPauseReasons.UserKeepPaused, StringComparison.Ordinal))
        {
            runtime.AvailabilityError = "连接已暂停，待处理任务已保留；点击「恢复待处理任务」后继续。";
            runtime.LastStatus = "内置 API：已暂停 · " + runtime.AvailabilityError;
            return;
        }

        var credential = AiCredentialService.Resolve(_credentialStore, runtime.Profile);
        runtime.Credential = credential;
        if (credential.StorageUnavailable)
        {
            runtime.PauseReason = AiPauseReasons.CredentialStoreUnavailable;
            runtime.AvailabilityError = "本机 Windows 凭据库不可用：" + credential.Error +
                                         "。未回退为明文保存，请修复凭据库后重试。";
            runtime.LastStatus = "内置 API：不可用 · " + runtime.AvailabilityError;
            return;
        }

        if (!credential.HasKey)
        {
            if (runtime.PauseReason is not (AiPauseReasons.Authentication or AiPauseReasons.UserKeepPaused))
            {
                runtime.PauseReason = AiPauseReasons.MissingCredential;
            }

            runtime.AvailabilityError = runtime.Profile.Adapter == AiAdapters.DeepSeekResearch &&
                                        AiEndpoint.IsOfficialDeepSeek(runtime.Profile)
                ? "未配置本机 API Key（官方 DeepSeek 默认端点也支持环境变量 DEEPSEEK_API_KEY）；待处理任务保持等待。"
                : "未配置本机 API Key；自定义端点只使用本机保存的凭据，待处理任务保持等待。";
            runtime.LastStatus = "内置 API：等待凭据 · " + runtime.AvailabilityError;
            return;
        }

        if (runtime.PauseReason == AiPauseReasons.Authentication)
        {
            runtime.AvailabilityError = "鉴权失败（HTTP 401/403），连接已暂停并保留待处理任务；请替换本机 Key 后恢复。";
            runtime.LastStatus = "内置 API：鉴权失败 · " + runtime.AvailabilityError;
            return;
        }

        if (runtime.PauseReason is AiPauseReasons.MissingCredential or AiPauseReasons.CredentialStoreUnavailable)
        {
            runtime.PauseReason = null;
        }

        runtime.AvailabilityError = null;
        runtime.LastStatus = null;
    }

    private IReadOnlyList<AiConnectionClaimPolicy> BuildPolicies()
    {
        if (_configurationError is not null)
        {
            return Array.Empty<AiConnectionClaimPolicy>();
        }

        var policies = new List<AiConnectionClaimPolicy>();
        foreach (var runtime in _runtimes.Values)
        {
            if (!runtime.IsUsable)
            {
                continue;
            }

            var key = DestinationKey(runtime.Binding);
            ThrottleState throttle;
            lock (_throttleSync)
            {
                if (!_throttles.TryGetValue(key, out throttle!))
                {
                    throttle = new ThrottleState { EffectiveLimit = _configuredConcurrency };
                    _throttles[key] = throttle;
                }
            }

            policies.Add(new AiConnectionClaimPolicy(
                runtime.Binding,
                Math.Max(1, throttle.EffectiveLimit),
                throttle.CooldownUntil,
                Paused: false,
                GlobalLimit: _configuredConcurrency,
                ResearchLimit: _configuredConcurrency,
                VisualRefreshOnly: _deepStrategy && runtime.Binding.Mode == AiTagModes.Visual));
        }

        return policies;
    }

    private static string DestinationKey(AiExecutionBinding binding)
        => binding.EndpointHash + "|" + (binding.ProfileId ?? string.Empty);

    public async Task<AiTagRun?> FindNextQueuedRunAsync(CancellationToken cancellationToken = default)
    {
        if (_configurationError is not null)
        {
            return null;
        }

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RefreshAllConnections();
            var policies = BuildPolicies();
            if (policies.Count == 0)
            {
                return null;
            }

            // A blocked preparation must not mask unrelated, runnable stages.
            var claimed = await _queue.ClaimNextStageAsync(policies, requireBound: true, cancellationToken)
                .ConfigureAwait(false);
            if (claimed is not null)
            {
                _claimedStages[claimed.Run.RunId] = claimed;
                return claimed.Run;
            }

            var visual = policies.FirstOrDefault(p => p.Binding.Mode == AiTagModes.Visual &&
                !p.VisualRefreshOnly && !p.Paused && !IsCoolingDown(p.Binding));
            if (!_smartStrategy || visual is null)
                return null;

            var preparation = await _queue.TryClaimNextSetBatchAsync(visual, cancellationToken).ConfigureAwait(false);
            if (preparation is null)
                return null;

            var runtime = _runtimes.Values.Single(r => r.Binding == visual.Binding);
            await PrepareSetBatchAsync(preparation, runtime, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task PrepareSetBatchAsync(AiSetPreparationWork preparation, ConnectionRuntime runtime,
        CancellationToken cancellationToken)
    {
        var batchId = preparation.Batch.BatchId;
        var key = runtime.Credential?.ApiKey;
        bool CanSend()
        {
            RefreshRuntime(runtime);
            return runtime.IsUsable && runtime.Credential?.ApiKey == key &&
                   !IsCoolingDown(runtime.Binding);
        }

        try
        {
            if (string.IsNullOrEmpty(key) || !CanSend())
                throw new AiSubmissionStoppedException("画面连接已暂停或凭据已变化。");

            using var helper = new SmartSetPreparation(_library, _queue, _httpClient, _delay,
                maxRetries: _maxRateLimitRetries);
            var groups = await helper.PrepareAsync(preparation, runtime.Profile, key, CanSend, cancellationToken)
                .ConfigureAwait(false);
            await _queue.CompleteAiSetBatchAsync(batchId, false, null, groups).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await _queue.CompleteAiSetBatchAsync(batchId, true, "准备已中断，保留逐图任务。",
                Array.Empty<AiSetPreparedGroup>()).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is AiRequestException or AiSubmissionStoppedException or
                                    InvalidDataException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            if (ex is AiRequestException { Category: AiErrorCategory.Authentication })
                PauseForAuthentication(runtime);
            if (ex is AiRequestException { Category: AiErrorCategory.RateLimited } limit)
                RecordRateLimit(runtime.Binding, limit.RetryAfter ?? TimeSpan.FromSeconds(2));

            await _queue.CompleteAiSetBatchAsync(batchId, true, "套图准备已停止，保留逐图任务。",
                Array.Empty<AiSetPreparedGroup>()).ConfigureAwait(false);
        }
        finally
        {
            await _queue.ReleaseAiSetBatchClaimAsync(batchId).ConfigureAwait(false);
        }
    }

    public async Task<AiTagWorkerOutcome> ProcessRunAsync(AiTagRun run, CancellationToken cancellationToken = default)
    {
        AiClaimedStageRun? claim = null;
        if (_claimedStages.TryRemove(run.RunId, out var existing))
        {
            claim = existing;
        }

        if (claim?.Stage is not null)
        {
            try
            {
                return await ProcessStageAsync(claim, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await _queue.ReleaseStageToWaitingAsync(run.RunId).ConfigureAwait(false);
                throw;
            }
            finally
            {
                _queue.ReleaseClaim(run.RunId);
            }
        }

        var stage = _queue.GetStageRecord(run.RunId);
        if (stage is not null)
        {
            var operation = _queue.GetOperation(stage.OperationId);
            var runtime = _runtimes.Values.FirstOrDefault(r =>
                string.Equals(r.Profile.Id, stage.DestinationProfileId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.Binding.EndpointHash, stage.DestinationEndpointHash, StringComparison.OrdinalIgnoreCase));
            if (operation is not null && runtime is not null)
            {
                try
                {
                    return await ProcessStageAsync(new AiClaimedStageRun(run, stage, operation, runtime.Binding),
                        cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    await _queue.ReleaseStageToWaitingAsync(run.RunId).ConfigureAwait(false);
                    throw;
                }
                finally
                {
                    _queue.ReleaseClaim(run.RunId);
                }
            }
        }

        try
        {
            return await ProcessLegacyRunAsync(run, claim?.Binding, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _queue.ReleaseClaim(run.RunId);
        }
    }

    private async Task<AiTagWorkerOutcome> ProcessStageAsync(
        AiClaimedStageRun claim,
        CancellationToken cancellationToken)
    {
        var run = claim.Run;
        var stage = claim.Stage!;
        var runtime = _runtimes.Values.FirstOrDefault(r =>
            string.Equals(r.Profile.Id, stage.DestinationProfileId, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(r.Binding.EndpointHash, stage.DestinationEndpointHash, StringComparison.OrdinalIgnoreCase));
        if (runtime is null || (_deepStrategy && stage.Stage == AiTagStages.Visual &&
                                stage.OperationKind != AiTagOperations.VisualRefresh))
        {
            return new AiTagWorkerOutcome(run.RunId, false, "目标连接未配置或无效，任务保持 queued。", Paused: true);
        }

        RefreshRuntime(runtime);
        if (!runtime.IsUsable || runtime.Credential is not { HasKey: true })
        {
            var message = runtime.LastStatus ?? runtime.AvailabilityError ?? "AI 模型连接暂不可用，任务保持 queued。";
            return new AiTagWorkerOutcome(run.RunId, false, message, Paused: true)
            {
                PausedForAuthentication = runtime.PauseReason == AiPauseReasons.Authentication,
                PausedForMissingCredential = runtime.PauseReason is AiPauseReasons.MissingCredential
                    or AiPauseReasons.CredentialStoreUnavailable
            };
        }

        var binding = runtime.Binding;
        var apiKey = runtime.Credential.ApiKey!;

        var latestStage = _queue.GetStageRecord(run.RunId) ?? stage;
        long totalEncode = latestStage.EncodeMilliseconds;
        long totalHttp = latestStage.HttpMilliseconds;
        long totalBackoff = latestStage.BackoffMilliseconds;
        long totalValidation = latestStage.ValidationMilliseconds;
        var attempts = latestStage.HttpAttempts;
        var retries = latestStage.RetryCount;
        var stageClock = System.Diagnostics.Stopwatch.StartNew();

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var submission = await _queue.PrepareStageForSubmissionAsync(run.RunId, binding, cancellationToken)
                .ConfigureAwait(false);
            if (submission.Stopped || submission.Job is null || submission.Stage is null ||
                submission.Image is null)
            {
                return new AiTagWorkerOutcome(run.RunId, false, submission.Error ?? "任务已停止。");
            }

            stage = submission.Stage;
            retries = Math.Max(retries, stage.RetryCount);
            if (stage.Stage == AiTagStages.Visual && stage.HttpAttempts == 0 && stage.RetryCount == 0)
            {
                // Exact visual reuse after narrowing the target scope; manual values changed at
                // write-back time are still protected by the inbox apply path.
                var cache = await _queue.TryBuildVisualCacheHitAsync(run.RunId, cancellationToken)
                    .ConfigureAwait(false);
                if (cache.Hit && cache.DocumentJson is not null)
                {
                    var deliveredCache = await _queue.WriteInboxResultAsync(run.RunId, cache.DocumentJson,
                        cancellationToken).ConfigureAwait(false);
                    await _queue.UpdateStageMetricsAsync(run.RunId, new AiTagStageMetricsUpdate(
                        totalEncode, totalHttp, totalBackoff, totalValidation, 0, retries, 0, null),
                        cancellationToken).ConfigureAwait(false);
                    return deliveredCache
                        ? new AiTagWorkerOutcome(run.RunId, true, null) { Delivered = true }
                        : new AiTagWorkerOutcome(run.RunId, false, "任务已被取消或取代，AI 结果未提交。");
                }
            }

            attempts = Math.Max(attempts, stage.HttpAttempts) + 1;
            var queueMs = Math.Max(0, (DateTimeOffset.UtcNow.UtcTicks - stage.CreatedUtcTicks) /
                TimeSpan.TicksPerMillisecond);
            await _queue.UpdateStageSubmissionAsync(run.RunId, attempts, retries, attempts,
                DateTimeOffset.UtcNow.UtcTicks, queueMs, cancellationToken).ConfigureAwait(false);

            long attemptEncode = 0;
            long attemptHttp = 0;
            long attemptValidation = 0;
            var attemptWatch = System.Diagnostics.Stopwatch.StartNew();
            try
            {
                var result = await _harness.TagImageAsync(
                        runtime.Profile,
                        apiKey,
                        submission.Job,
                        submission.Image,
                        stage.RequestedScope,
                        cancellationToken,
                        token => _queue.EnsureStageActiveForSubmissionAsync(run.RunId, binding, token),
                        timing =>
                        {
                            attemptEncode = timing.EncodeMilliseconds;
                            attemptHttp = timing.HttpMilliseconds;
                            attemptValidation = timing.ValidationMilliseconds;
                            attempts += Math.Max(0, timing.HttpAttempts - 1);
                        },
                        allowRateLimitRetries: false,
                        explicitSourceResearch: stage.OperationKind == AiTagOperations.ResearchSources)
                    .ConfigureAwait(false);
                attemptWatch.Stop();
                if (attemptHttp == 0)
                {
                    attemptHttp = Math.Max(0, attemptWatch.ElapsedMilliseconds - attemptEncode - attemptValidation);
                }

                totalEncode += attemptEncode;
                totalHttp += attemptHttp;
                totalValidation += attemptValidation;

                if (result.Items is null || result.Items.Count != 1)
                {
                    throw new AiRequestException(AiErrorCategory.InvalidResult, "AI 结果未返回恰好一个图片项。");
                }

                var combined = new TaggingResultDocument
                {
                    SchemaVersion = 1,
                    RunId = submission.Job.RunId,
                    LibraryVersion = submission.Job.LibraryVersion,
                    Items = result.Items
                };
                var normalized = JsonSerializer.Serialize(combined, TaggingJobCodec.JsonOptions);
                var delivered = await _queue.WriteInboxResultAsync(run.RunId, normalized, cancellationToken)
                    .ConfigureAwait(false);
                await _queue.UpdateStageMetricsAsync(run.RunId, new AiTagStageMetricsUpdate(
                    totalEncode, totalHttp, totalBackoff, totalValidation, 0, retries, attempts, null),
                    cancellationToken).ConfigureAwait(false);
                if (!delivered)
                {
                    return new AiTagWorkerOutcome(run.RunId, false, "任务已被取消或取代，AI 结果未提交。");
                }

                RecordConnectionSuccess(binding);
                return new AiTagWorkerOutcome(run.RunId, true, null) { Delivered = true };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (AiSubmissionStoppedException ex)
            {
                await _queue.UpdateStageMetricsAsync(run.RunId, new AiTagStageMetricsUpdate(
                    totalEncode, totalHttp, totalBackoff, totalValidation, 0, retries, attempts, "stopped"),
                    CancellationToken.None).ConfigureAwait(false);
                return new AiTagWorkerOutcome(run.RunId, false, ex.Message);
            }
            catch (AiRequestException ex) when (ex.Category == AiErrorCategory.Authentication)
            {
                attemptWatch.Stop();
                totalHttp += Math.Max(0, attemptWatch.ElapsedMilliseconds - attemptEncode - attemptValidation);
                PauseForAuthentication(runtime);
                await _queue.ReleaseStageToWaitingAsync(run.RunId).ConfigureAwait(false);
                await _queue.UpdateStageMetricsAsync(run.RunId, new AiTagStageMetricsUpdate(
                    totalEncode, totalHttp, totalBackoff, totalValidation, 0, retries, attempts,
                    AiErrorCategory.Authentication.ToString()),
                    CancellationToken.None).ConfigureAwait(false);
                var message = runtime.PauseReason == AiPauseReasons.StateUnavailable
                    ? runtime.AvailabilityError!
                    : FormatFailure(ex);
                return new AiTagWorkerOutcome(run.RunId, false, message, Paused: true)
                {
                    PausedForAuthentication = true
                };
            }
            catch (AiRequestException ex) when (ex.Category == AiErrorCategory.RateLimited)
            {
                attemptWatch.Stop();
                totalHttp += Math.Max(0, attemptWatch.ElapsedMilliseconds - attemptEncode - attemptValidation);
                retries++;
                var retryDelay = ex.RetryAfter is { } ra && ex.RetryAfterIsExplicit
                    ? (ra < TimeSpan.Zero ? TimeSpan.Zero
                        : ra > TimeSpan.FromSeconds(120) ? TimeSpan.FromSeconds(120) : ra)
                    : TimeSpan.FromSeconds(Math.Min(120, Math.Pow(2, retries)));
                RecordRateLimit(binding, retryDelay);
                if (retries <= 2)
                {
                    if (_deferredRateLimits)
                    {
                        totalBackoff += (long)retryDelay.TotalMilliseconds;
                        await _queue.UpdateStageSubmissionAsync(run.RunId, attempts, retries, attempts,
                            null, queueMs, CancellationToken.None).ConfigureAwait(false);
                        await _queue.UpdateStageMetricsAsync(run.RunId, new AiTagStageMetricsUpdate(
                            totalEncode, totalHttp, totalBackoff, totalValidation, 0, retries, attempts,
                            AiErrorCategory.RateLimited.ToString()),
                            CancellationToken.None).ConfigureAwait(false);
                        await _queue.ReleaseStageToWaitingAsync(run.RunId).ConfigureAwait(false);
                        return new AiTagWorkerOutcome(run.RunId, false, "限流冷却后重试。")
                        {
                            Deferred = true,
                            RetryAfter = retryDelay
                        };
                    }

                    totalBackoff += (long)retryDelay.TotalMilliseconds;
                    await _delay(retryDelay, cancellationToken).ConfigureAwait(false);
                    await _queue.UpdateStageSubmissionAsync(run.RunId, attempts, retries, attempts,
                        null, queueMs, cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var message = FormatFailure(ex);
                await _queue.MarkStageFailedAsync(run.RunId, message, AiErrorCategory.RateLimited.ToString(),
                    CancellationToken.None).ConfigureAwait(false);
                await _queue.UpdateStageMetricsAsync(run.RunId, new AiTagStageMetricsUpdate(
                    totalEncode, totalHttp, totalBackoff, totalValidation, 0, retries, attempts,
                    AiErrorCategory.RateLimited.ToString()), CancellationToken.None).ConfigureAwait(false);
                return new AiTagWorkerOutcome(run.RunId, false, message);
            }
            catch (AiRequestException ex)
            {
                attemptWatch.Stop();
                totalHttp += Math.Max(0, attemptWatch.ElapsedMilliseconds - attemptEncode - attemptValidation);
                var message = FormatFailure(ex);
                await _queue.MarkStageFailedAsync(run.RunId, message, ex.Category.ToString(),
                    CancellationToken.None).ConfigureAwait(false);
                await _queue.UpdateStageMetricsAsync(run.RunId, new AiTagStageMetricsUpdate(
                    totalEncode, totalHttp, totalBackoff, totalValidation, 0, retries, attempts,
                    ex.Category.ToString()), CancellationToken.None).ConfigureAwait(false);
                return new AiTagWorkerOutcome(run.RunId, false, message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                          InvalidOperationException or JsonException)
            {
                var message = ex is InvalidDataException
                    ? "AI 标签处理失败：任务数据或图片无法处理。"
                    : "AI 标签处理失败：本地状态读写失败。";
                await _queue.MarkStageFailedAsync(run.RunId, message, "local", CancellationToken.None)
                    .ConfigureAwait(false);
                return new AiTagWorkerOutcome(run.RunId, false, message);
            }
            catch (Exception ex)
            {
                var message = "AI 标签处理失败：" + ex.GetType().Name;
                await _queue.MarkStageFailedAsync(run.RunId, message, "internal", CancellationToken.None)
                    .ConfigureAwait(false);
                return new AiTagWorkerOutcome(run.RunId, false, message);
            }
        }
    }

    private void PauseForAuthentication(ConnectionRuntime runtime)
    {
        runtime.PauseReason = AiPauseReasons.Authentication;
        try
        {
            _localState.SetPaused(runtime.PauseKey, runtime.PauseReason);
        }
        catch (InvalidOperationException)
        {
            runtime.PauseReason = AiPauseReasons.StateUnavailable;
            runtime.AvailabilityError = "鉴权失败。暂停状态保存失败，本次已停止发送，请检查本机权限后重试。";
            runtime.LastStatus = runtime.AvailabilityError;
            return;
        }

        runtime.AvailabilityError = "鉴权失败（HTTP 401/403），连接已暂停并保留待处理任务；请替换本机 Key 后恢复。";
        runtime.LastStatus = "内置 API：鉴权失败 · " + runtime.AvailabilityError;
    }

    private void RecordConnectionSuccess(AiExecutionBinding binding)
    {
        var key = DestinationKey(binding);
        lock (_throttleSync)
        {
            if (!_throttles.TryGetValue(key, out var throttle))
            {
                throttle = new ThrottleState { EffectiveLimit = _configuredConcurrency };
                _throttles[key] = throttle;
            }

            var now = DateTimeOffset.UtcNow;
            if (throttle.CooldownUntil is { } cooldown && now < cooldown)
            {
                return;
            }

            throttle.CooldownUntil = null;
            if (throttle.EffectiveLimit < _configuredConcurrency)
            {
                throttle.SuccessStreak++;
                if (throttle.SuccessStreak >= 5)
                {
                    throttle.EffectiveLimit = Math.Min(_configuredConcurrency, throttle.EffectiveLimit + 1);
                    throttle.SuccessStreak = 0;
                }
            }
            else
            {
                throttle.SuccessStreak = 0;
            }
        }
    }

    private bool IsCoolingDown(AiExecutionBinding binding)
    {
        var key = DestinationKey(binding);
        lock (_throttleSync)
        {
            return _throttles.TryGetValue(key, out var throttle) &&
                   throttle.CooldownUntil is { } until && until > DateTimeOffset.UtcNow;
        }
    }

    private void RecordRateLimit(AiExecutionBinding binding, TimeSpan delay)
    {
        var key = DestinationKey(binding);
        lock (_throttleSync)
        {
            if (!_throttles.TryGetValue(key, out var throttle))
            {
                throttle = new ThrottleState { EffectiveLimit = _configuredConcurrency };
                _throttles[key] = throttle;
            }

            throttle.EffectiveLimit = Math.Max(1, throttle.EffectiveLimit / 2);
            throttle.SuccessStreak = 0;
            var until = DateTimeOffset.UtcNow + delay;
            if (throttle.CooldownUntil is null || until > throttle.CooldownUntil)
            {
                throttle.CooldownUntil = until;
            }
        }
    }

    public int GetEffectiveConnectionLimit(AiExecutionBinding binding)
    {
        var key = DestinationKey(binding);
        lock (_throttleSync)
        {
            return _throttles.TryGetValue(key, out var throttle)
                ? throttle.EffectiveLimit
                : _configuredConcurrency;
        }
    }

    private async Task<AiTagWorkerOutcome> ProcessLegacyRunAsync(
        AiTagRun run,
        AiExecutionBinding? claimedBinding,
        CancellationToken cancellationToken)
    {
        var runtime = claimedBinding is null
            ? _active
            : _runtimes.Values.FirstOrDefault(r =>
                  string.Equals(r.Binding.ProfileId, claimedBinding.ProfileId, StringComparison.OrdinalIgnoreCase) &&
                  string.Equals(r.Binding.EndpointHash, claimedBinding.EndpointHash, StringComparison.OrdinalIgnoreCase))
              ?? _active;
        if (_configurationError is not null || runtime is null)
        {
            var message = _configurationError ?? "AI 模型连接暂不可用，任务保持 queued。";
            return new AiTagWorkerOutcome(run.RunId, false, message, Paused: true);
        }

        RefreshRuntime(runtime);
        if (!runtime.IsUsable || runtime.Credential is not { HasKey: true })
        {
            var message = runtime.LastStatus ?? runtime.AvailabilityError ?? "AI 模型连接暂不可用，任务保持 queued。";
            return new AiTagWorkerOutcome(run.RunId, false, message, Paused: true)
            {
                PausedForAuthentication = runtime.PauseReason == AiPauseReasons.Authentication,
                PausedForMissingCredential = runtime.PauseReason is AiPauseReasons.MissingCredential
                    or AiPauseReasons.CredentialStoreUnavailable
            };
        }

        var apiKey = runtime.Credential.ApiKey!;
        var binding = runtime.Binding;
        var profile = runtime.Profile;
        try
        {
            var preparation = await _queue.PrepareRunForSubmissionAsync(run.RunId, binding, cancellationToken)
                .ConfigureAwait(false);
            if (preparation.Stopped || preparation.Job is null)
            {
                return new AiTagWorkerOutcome(run.RunId, false, preparation.Error ?? "任务已停止。");
            }

            var job = preparation.Job;
            var items = new List<TaggingResultItem>(job.Images.Count);
            foreach (var image in job.Images)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var targetKeys = job.Execution is not null &&
                                 job.Execution.TargetTypeKeys.TryGetValue(image.ImageId, out var keys)
                    ? keys
                    : job.Types.Select(t => t.Key).ToList();
                if (targetKeys.Count == 0)
                {
                    continue;
                }

                TaggingResultDocument result;
                try
                {
                    result = await _harness.TagImageAsync(
                            profile,
                            apiKey,
                            job,
                            image,
                            targetKeys,
                            cancellationToken,
                            token => _queue.EnsureRunActiveForSubmissionAsync(run.RunId, binding, token))
                        .ConfigureAwait(false);
                }
                catch (AiSubmissionStoppedException ex)
                {
                    return new AiTagWorkerOutcome(run.RunId, false, ex.Message);
                }

                if (result.Items is null || result.Items.Count != 1)
                {
                    throw new AiRequestException(AiErrorCategory.InvalidResult,
                        "AI 结果未返回恰好一个图片项。");
                }

                items.Add(result.Items[0]);
            }

            if (items.Count == 0)
            {
                return new AiTagWorkerOutcome(run.RunId, false, "目标类型集合为空，未写入结果。");
            }

            var combined = new TaggingResultDocument
            {
                SchemaVersion = 1,
                RunId = job.RunId,
                LibraryVersion = job.LibraryVersion,
                Items = items
            };
            var normalized = JsonSerializer.Serialize(combined, TaggingJobCodec.JsonOptions);
            var delivered = await _queue.WriteInboxResultAsync(run.RunId, normalized, cancellationToken)
                .ConfigureAwait(false);
            return delivered
                ? new AiTagWorkerOutcome(run.RunId, true, null) { Delivered = true }
                : new AiTagWorkerOutcome(run.RunId, false, "任务已被取消或取代，AI 结果未提交。");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (AiRequestException ex) when (ex.Category == AiErrorCategory.Authentication)
        {
            PauseForAuthentication(runtime);
            var message = runtime.PauseReason == AiPauseReasons.StateUnavailable
                ? runtime.AvailabilityError!
                : FormatFailure(ex);
            return new AiTagWorkerOutcome(run.RunId, false, message, Paused: true)
            {
                PausedForAuthentication = true
            };
        }
        catch (AiSubmissionStoppedException ex)
        {
            return new AiTagWorkerOutcome(run.RunId, false, ex.Message);
        }
        catch (AiRequestException ex)
        {
            var message = FormatFailure(ex);
            await TryMarkFailedAsync(run.RunId, message, cancellationToken).ConfigureAwait(false);
            return new AiTagWorkerOutcome(run.RunId, false, message);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or
                                      InvalidOperationException or JsonException)
        {
            var message = ex is InvalidDataException
                ? "AI 标签处理失败：任务数据或图片无法处理。"
                : "AI 标签处理失败：本地状态读写失败。";
            await TryMarkFailedAsync(run.RunId, message, cancellationToken).ConfigureAwait(false);
            return new AiTagWorkerOutcome(run.RunId, false, message);
        }
        catch (Exception ex)
        {
            var message = "AI 标签处理失败：" + ex.GetType().Name;
            await TryMarkFailedAsync(run.RunId, message, cancellationToken).ConfigureAwait(false);
            return new AiTagWorkerOutcome(run.RunId, false, message);
        }
    }

    private static string FormatFailure(AiRequestException ex)
    {
        var label = ex.Category switch
        {
            AiErrorCategory.Authentication => "鉴权失败",
            AiErrorCategory.RateLimited => "请求过于频繁（重试已达上限）",
            AiErrorCategory.Timeout => "请求超时",
            AiErrorCategory.Network => "网络失败",
            AiErrorCategory.RejectedInput => "请求或图片被拒绝",
            AiErrorCategory.Truncated => "响应被截断",
            AiErrorCategory.HttpError => "服务端错误",
            AiErrorCategory.ResponseFormat => "响应格式无效",
            AiErrorCategory.InvalidResult => "结果未通过范围与格式校验",
            AiErrorCategory.Configuration => "配置无效",
            _ => "请求失败"
        };
        return $"AI 标签处理失败：{label}（{ex.ToDiagnostic()}）。";
    }

    private async Task TryMarkFailedAsync(Guid runId, string message, CancellationToken cancellationToken)
    {
        try
        {
            await _queue.MarkQueuedRunFailedAsync(runId, message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    public void Dispose() => _harness.Dispose();
}
