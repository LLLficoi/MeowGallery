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
    private readonly AiTagQueueService _queue;
    private readonly LibraryService _library;
    private readonly IAiCredentialStore _credentialStore;
    private readonly AiLocalStateStore _localState;
    private readonly AiConnectionProfile? _profile;
    private readonly AiExecutionBinding? _binding;
    private readonly TaggingHarness _harness;
    private readonly string _engineSelection;
    private readonly string _pauseKey;
    private readonly string? _configurationError;
    private string? _pauseReason;
    private AiCredentialResolution? _credential;
    private string? _availabilityError;
    private string? _lastStatus;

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
        _engineSelection = (settings.AiTaggingEngine ?? string.Empty).Trim();
        _harness = new TaggingHarness(library, httpClient, delay, maxRateLimitRetries);

        if (settings.AiMigrationPending)
        {
            _configurationError = settings.AiMigrationError ?? "旧版 AI 凭据迁移尚未完成，请先处理迁移提示。";
            _pauseKey = "migration/" + (settings.ActiveAiProfileId ?? string.Empty);
        }
        else if (!string.Equals(_engineSelection, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
        {
            _configurationError = "当前 AI 引擎不是内置 API：" + _engineSelection;
            _pauseKey = "engine/" + _engineSelection;
        }
        else
        {
            var active = settings.GetActiveAiProfile();
            _profile = active?.Clone();
            var errors = AiProfileRules.Validate(_profile);
            if (errors.Count > 0)
            {
                _configurationError = string.Join(" ", errors);
                _pauseKey = "profile/" + (settings.ActiveAiProfileId ?? string.Empty);
            }
            else
            {
                _binding = AiExecutionBinding.ForProfile(_profile!);
                _pauseKey = GetPauseKey(_profile!);
            }
        }

        if (_configurationError is null && _binding is not null)
        {
            _pauseReason = _localState.GetPauseReason(_pauseKey);
            RefreshCredentialAndAvailability();
        }
        else
        {
            _lastStatus = _configurationError ?? "未配置模型连接。";
        }
    }

    public BuiltinApiTagWorker(
        AiTagQueueService queue,
        AppSettings settings,
        LibraryService library,
        HttpClient? httpClient = null)
        : this(queue, library, settings, httpClient)
    {
    }

    public AiConnectionProfile? Profile => _profile?.Clone();
    public bool IsAvailable => _configurationError is null && _availabilityError is null &&
                               _pauseReason is null && _credential is { HasKey: true };
    public string? ConfigurationError => _configurationError ?? _availabilityError;
    public string? PauseReason => _pauseReason;
    public AiCredentialSource CredentialSource => _credential?.Source ?? AiCredentialSource.None;
    public string? CredentialError => _credential?.Error;
    public string PauseKey => _pauseKey;

    public string DisplayStatus
    {
        get
        {
            if (_configurationError is not null)
            {
                return "内置 API：不可用 · " + _configurationError;
            }

            if (_lastStatus is not null && !IsAvailable)
            {
                return _lastStatus;
            }

            if (!IsAvailable)
            {
                return "内置 API：" + (_lastStatus ?? "等待可用配置或凭据");
            }

            var profile = _profile!;
            var credential = _credential!.Source == AiCredentialSource.EnvironmentFallback
                ? "Key 来自环境变量 DEEPSEEK_API_KEY"
                : "本机凭据已保存";
            return $"内置 API：可用 · {profile.Name} · {AiProfileRules.AdapterDisplayName(profile.Adapter)} · " +
                   $"{profile.Model} · {credential} · {AiTagScope.BuildUploadDescription(profile)}";
        }
    }

    public void Resume()
    {
        if (_binding is null)
        {
            return;
        }

        _localState.ClearPaused(_pauseKey);
        _pauseReason = null;
        RefreshCredentialAndAvailability();
    }

    public async Task<AiTagRun?> FindNextQueuedRunAsync(CancellationToken cancellationToken = default)
    {
        if (_binding is null)
        {
            return null;
        }

        // A settings edit restarts the worker. Until then, only an explicit resume can
        // release a paused connection, even if a key appears while settings are saved.
        if (_pauseReason is not null)
        {
            return null;
        }

        RefreshCredentialAndAvailability();
        if (!IsAvailable)
        {
            return null;
        }

        return await _queue.FindNextRunnableRunAsync(_binding, requireBound: true, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<AiTagWorkerOutcome> ProcessRunAsync(AiTagRun run, CancellationToken cancellationToken = default)
    {
        if (_binding is null || _profile is null || !IsAvailable || _credential is not { HasKey: true })
        {
            var message = _configurationError ?? _availabilityError ?? BuildPauseMessage();
            return new AiTagWorkerOutcome(run.RunId, false, message, Paused: true)
            {
                PausedForAuthentication = _pauseReason == AiPauseReasons.Authentication,
                PausedForMissingCredential = _pauseReason is AiPauseReasons.MissingCredential
                    or AiPauseReasons.CredentialStoreUnavailable
            };
        }

        var apiKey = _credential.ApiKey!;
        var binding = _binding;
        var profile = _profile;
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
            PauseForAuthentication();
            var message = _pauseReason == AiPauseReasons.StateUnavailable
                ? _availabilityError!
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

    private void PauseForAuthentication()
    {
        _pauseReason = AiPauseReasons.Authentication;
        try
        {
            _localState.SetPaused(_pauseKey, _pauseReason);
        }
        catch (InvalidOperationException)
        {
            _pauseReason = AiPauseReasons.StateUnavailable;
            _availabilityError = "鉴权失败。暂停状态保存失败，本次已停止发送，请检查本机权限后重试。";
            _lastStatus = _availabilityError;
            return;
        }
        _availabilityError = "鉴权失败（HTTP 401/403），连接已暂停并保留待处理任务；请替换本机 Key 后恢复。";
        _lastStatus = "内置 API：鉴权失败 · " + _availabilityError;
    }

    private void RefreshCredentialAndAvailability()
    {
        if (_configurationError is not null || _profile is null || _binding is null)
        {
            return;
        }

        if (_pauseReason == AiPauseReasons.StateUnavailable)
        {
            _availabilityError = "无法读取本机暂停状态，已停止发送。请检查权限或文件后重试。";
            _lastStatus = _availabilityError;
            return;
        }

        if (string.Equals(_pauseReason, AiPauseReasons.UserKeepPaused, StringComparison.Ordinal))
        {
            _availabilityError = "连接已暂停，待处理任务已保留；点击「恢复待处理任务」后继续。";
            _lastStatus = "内置 API：已暂停 · " + _availabilityError;
            return;
        }

        var credential = AiCredentialService.Resolve(_credentialStore, _profile);
        _credential = credential;
        if (credential.StorageUnavailable)
        {
            _pauseReason = AiPauseReasons.CredentialStoreUnavailable;
            _availabilityError = "本机 Windows 凭据库不可用：" + credential.Error +
                                 "。未回退为明文保存，请修复凭据库后重试。";
            _lastStatus = "内置 API：不可用 · " + _availabilityError;
            return;
        }

        if (!credential.HasKey)
        {
            _pauseReason = AiPauseReasons.MissingCredential;
            _availabilityError = _profile.Adapter == AiAdapters.DeepSeekResearch && AiEndpoint.IsOfficialDeepSeek(_profile)
                ? "未配置本机 API Key（官方 DeepSeek 默认端点也支持环境变量 DEEPSEEK_API_KEY）；待处理任务保持等待。"
                : "未配置本机 API Key；自定义端点只使用本机保存的凭据，待处理任务保持等待。";
            _lastStatus = "内置 API：等待凭据 · " + _availabilityError;
            return;
        }

        if (_pauseReason is AiPauseReasons.MissingCredential or AiPauseReasons.CredentialStoreUnavailable
            or AiPauseReasons.Authentication)
        {
            // A key became available (or is still present after auth failure). Auth failure must
            // remain paused until explicit resume/replacement; missing/store markers clear once usable.
            if (_pauseReason == AiPauseReasons.Authentication)
            {
                _availabilityError = "鉴权失败（HTTP 401/403），连接已暂停并保留待处理任务；请替换本机 Key 后恢复。";
                _lastStatus = "内置 API：鉴权失败 · " + _availabilityError;
                return;
            }

            _pauseReason = null;
        }

        _availabilityError = null;
        _lastStatus = null;
    }

    private string BuildPauseMessage()
    {
        if (_pauseReason == AiPauseReasons.Authentication)
        {
            return "AI 服务鉴权失败，连接已暂停，任务保持 queued。";
        }

        if (_pauseReason == AiPauseReasons.UserKeepPaused)
        {
            return "连接已暂停，任务保持 queued。";
        }

        return _availabilityError ?? "AI 模型连接暂不可用，任务保持 queued。";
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

    private static string GetPauseKey(AiConnectionProfile profile)
        => profile.Id + "/" + AiEndpoint.GetEndpointHash(profile);

    public void Dispose() => _harness.Dispose();
}
