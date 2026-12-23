using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public enum AiErrorCategory
{
    Configuration,
    Authentication,
    RateLimited,
    Timeout,
    Network,
    HttpError,
    RejectedInput,
    Truncated,
    ResponseFormat,
    InvalidResult
}

public sealed class AiRequestException : Exception
{
    public AiRequestException(
        AiErrorCategory category,
        string message,
        int? httpStatusCode = null,
        string? requestId = null,
        Exception? inner = null,
        TimeSpan? retryAfter = null,
        bool retryAfterIsExplicit = false)
        : base(message, inner)
    {
        Category = category;
        HttpStatusCode = httpStatusCode;
        RequestId = requestId;
        RetryAfter = retryAfter;
        RetryAfterIsExplicit = retryAfterIsExplicit;
    }

    public AiErrorCategory Category { get; }
    public int? HttpStatusCode { get; }
    public string? RequestId { get; }
    public TimeSpan? RetryAfter { get; }
    public bool RetryAfterIsExplicit { get; }
    internal string? ResultDiagnostic { get; init; }

    public string ToDiagnostic()
    {
        var builder = new StringBuilder(Category.ToString());
        if (HttpStatusCode.HasValue)
        {
            builder.Append(" · HTTP ").Append(HttpStatusCode.Value);
        }

        if (!string.IsNullOrWhiteSpace(RequestId))
        {
            builder.Append(" · 请求 ").Append(RequestId);
        }

        if (ResultDiagnostic is not null)
            builder.Append(" · ").Append(ResultDiagnostic);
        return builder.ToString();
    }
}

public sealed class AiApiTransport
{
    public const int DefaultMaxRateLimitRetries = 2;
    public const string CompletionPath = "/chat/completions";

    private readonly HttpClient _httpClient;
    private readonly bool _ownsClient;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly int _maxRateLimitRetries;

    public AiApiTransport(
        HttpClient? httpClient = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        int maxRateLimitRetries = DefaultMaxRateLimitRetries)
    {
        if (httpClient is null)
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false
            };
            _httpClient = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
            _ownsClient = true;
        }
        else
        {
            _httpClient = httpClient;
            _ownsClient = false;
        }

        _delay = delay ?? Task.Delay;
        _maxRateLimitRetries = Math.Clamp(maxRateLimitRetries, 0, 10);
    }

    public async Task<string> SendChatCompletionsAsync(
        AiConnectionProfile profile,
        string apiKey,
        string requestJson,
        CancellationToken cancellationToken,
        bool allowRateLimitRetries = true,
        Func<CancellationToken, Task>? beforeAttempt = null)
    {
        if (!AiEndpoint.TryNormalizeBaseUrl(profile.BaseUrl, out var normalized, out var urlError))
        {
            throw new AiRequestException(AiErrorCategory.Configuration, urlError);
        }

        return await SendAsync(profile, apiKey, normalized + CompletionPath, requestJson,
            cancellationToken, allowRateLimitRetries, beforeAttempt).ConfigureAwait(false);
    }

    internal static bool SupportsSearch(AiConnectionProfile profile) =>
        AiEndpoint.TryNormalizeBaseUrl(profile.BaseUrl, out var root, out _) &&
        root is AiEndpoint.OfficialDeepSeekBaseUrl or AiEndpoint.OfficialDeepSeekBaseUrl + "/v1";

    internal Task<string> SearchAsync(AiConnectionProfile profile, string apiKey, string query,
        CancellationToken token, Func<CancellationToken, Task>? beforeAttempt)
    {
        if (!SupportsSearch(profile)) throw new InvalidOperationException("仅官方连接可调用 DeepSeek 搜索接口。");
        return SendAsync(profile, apiKey, AiEndpoint.OfficialDeepSeekBaseUrl + "/v1/tools/search",
            JsonSerializer.Serialize(new { query, count = 8, need_content = false }), token, false, beforeAttempt);
    }

    private async Task<string> SendAsync(AiConnectionProfile profile, string apiKey, string endpoint,
        string requestJson, CancellationToken cancellationToken, bool allowRateLimitRetries,
        Func<CancellationToken, Task>? beforeAttempt)
    {
        var maxRetries = allowRateLimitRetries ? _maxRateLimitRetries : 0;
        var attempt = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (beforeAttempt is not null)
            {
                // Re-check cancellation, supersede and library changes before the first send and
                // before every rate-limit retry.
                await beforeAttempt(cancellationToken).ConfigureAwait(false);
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Content = new StringContent(requestJson, Encoding.UTF8, "application/json");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(profile.TimeoutSeconds, 1, 1800)));
            HttpResponseMessage response;
            try
            {
                response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AiRequestException(AiErrorCategory.Timeout,
                    $"AI 请求超时（{Math.Clamp(profile.TimeoutSeconds, 1, 1800)} 秒）。");
            }
            catch (HttpRequestException ex)
            {
                throw new AiRequestException(AiErrorCategory.Network, "AI 请求网络失败。", inner: ex);
            }
            catch (IOException ex)
            {
                throw new AiRequestException(AiErrorCategory.Network, "AI 请求网络读取失败。", inner: ex);
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                var requestId = ExtractSafeRequestId(response);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var explicitRetryAfter = response.Headers.RetryAfter?.Delta is not null ||
                                             response.Headers.RetryAfter?.Date is not null;
                    var delay = ComputeRateLimitDelay(response, attempt);
                    if (attempt < maxRetries)
                    {
                        attempt++;
                        try
                        {
                            await _delay(delay, cancellationToken).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }

                        continue;
                    }

                    throw new AiRequestException(AiErrorCategory.RateLimited,
                        "AI 服务请求过于频繁（HTTP 429），已达到本次允许的重试上限。",
                        status, requestId, retryAfter: delay, retryAfterIsExplicit: explicitRetryAfter);
                }

                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    throw new AiRequestException(AiErrorCategory.Authentication,
                        $"AI 服务鉴权失败（HTTP {status}），请在模型连接中检查或替换本机 API Key。",
                        status, requestId);
                }

                if (!response.IsSuccessStatusCode)
                {
                    var category = response.StatusCode is HttpStatusCode.BadRequest or
                        HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType or
                        HttpStatusCode.UnprocessableEntity
                        ? AiErrorCategory.RejectedInput
                        : AiErrorCategory.HttpError;
                    var label = category == AiErrorCategory.RejectedInput ? "AI 服务拒绝了请求内容" : "AI 服务返回错误";
                    throw new AiRequestException(category,
                        $"{label}（HTTP {status}）。",
                        status, requestId);
                }

                try
                {
                    return await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new AiRequestException(AiErrorCategory.Timeout,
                        $"读取 AI 响应超时（{Math.Clamp(profile.TimeoutSeconds, 1, 1800)} 秒）。",
                        status, requestId);
                }
                catch (HttpRequestException ex)
                {
                    throw new AiRequestException(AiErrorCategory.Network, "读取 AI 响应网络失败。",
                        status, requestId, ex);
                }
                catch (IOException ex)
                {
                    throw new AiRequestException(AiErrorCategory.Network, "读取 AI 响应失败。",
                        status, requestId, ex);
                }
            }
        }
    }

    private static TimeSpan ComputeRateLimitDelay(HttpResponseMessage response, int attempt)
    {
        var retryAfter = response.Headers.RetryAfter;
        TimeSpan delay;
        if (retryAfter?.Delta is { } delta)
        {
            delay = delta;
        }
        else if (retryAfter?.Date is { } date)
        {
            delay = date - DateTimeOffset.UtcNow;
        }
        else
        {
            delay = TimeSpan.FromSeconds(Math.Pow(2, attempt + 1));
        }

        if (delay < TimeSpan.Zero)
        {
            delay = TimeSpan.Zero;
        }

        var max = TimeSpan.FromSeconds(120);
        return delay > max ? max : delay;
    }

    private static string? ExtractSafeRequestId(HttpResponseMessage response)
    {
        foreach (var name in new[] { "x-request-id", "request-id", "x-ds-trace-id" })
        {
            if (response.Headers.TryGetValues(name, out var values))
            {
                var candidate = values.FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(candidate) && candidate.Length <= 64 &&
                    candidate.All(c => char.IsLetterOrDigit(c) || c is '-' or '_'))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    public void Dispose()
    {
        if (_ownsClient)
        {
            _httpClient.Dispose();
        }
    }
}

public interface IAiTagAdapter
{
    string AdapterId { get; }
    string SupportedMode { get; }
    string BuildRequestBody(AiConnectionProfile profile, string prompt, string imageDataUrl);
}

public sealed class ChatVisionAdapter : IAiTagAdapter
{
    public string AdapterId => AiAdapters.ChatVision;
    public string SupportedMode => AiTagModes.Visual;

    public string BuildRequestBody(AiConnectionProfile profile, string prompt, string imageDataUrl)
    {
        // Generic OpenAI-compatible vision: non-streaming text + JPEG data URL, no tools,
        // no thinking/reasoning fields and no vendor-specific image detail parameter.
        var payload = new
        {
            model = profile.Model,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = prompt },
                        new { type = "image_url", image_url = new { url = imageDataUrl } }
                    }
                }
            },
            stream = false
        };
        return JsonSerializer.Serialize(payload);
    }
}

public sealed class DeepSeekResearchAdapter : IAiTagAdapter
{
    public string AdapterId => AiAdapters.DeepSeekResearch;
    public string SupportedMode => AiTagModes.Research;

    public string BuildRequestBody(AiConnectionProfile profile, string prompt, string imageDataUrl)
    {
        var effort = string.IsNullOrWhiteSpace(profile.ReasoningEffort)
            ? "high"
            : profile.ReasoningEffort.Trim().ToLowerInvariant();
        var payload = new
        {
            model = profile.Model,
            messages = new[]
            {
                new
                {
                    role = "user",
                    content = new object[]
                    {
                        new { type = "text", text = prompt },
                        new { type = "image_url", image_url = new { url = imageDataUrl, detail = "original" } }
                    }
                }
            },
            thinking = new { type = "enabled" },
            reasoning_effort = effort,
            tools = new object[]
            {
                new { type = "deepseek_web_search" },
                new { type = "deepseek_read_url" }
            },
            stream = false
        };
        return JsonSerializer.Serialize(payload);
    }
}

public static class AiAdapterRegistry
{
    public static IAiTagAdapter Create(string? adapterId)
    {
        return (adapterId ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            AiAdapters.ChatVision => new ChatVisionAdapter(),
            AiAdapters.DeepSeekResearch => new DeepSeekResearchAdapter(),
            _ => throw new ArgumentException("不支持的 AI 适配器：" + adapterId, nameof(adapterId))
        };
    }

    public static string ExtractCompletionContent(string? responseBody)
    {
        if (string.IsNullOrWhiteSpace(responseBody))
        {
            throw new AiRequestException(AiErrorCategory.ResponseFormat, "AI 服务返回了空响应。");
        }

        try
        {
            using var document = JsonDocument.Parse(responseBody);
            if (!document.RootElement.TryGetProperty("choices", out var choices) ||
                choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
            {
                throw new AiRequestException(AiErrorCategory.ResponseFormat, "AI 响应缺少 choices。");
            }

            var choice = choices[0];
            var finishReason = choice.TryGetProperty("finish_reason", out var finish) &&
                               finish.ValueKind == JsonValueKind.String
                ? finish.GetString()
                : null;
            if (!string.Equals(finishReason, "stop", StringComparison.Ordinal))
            {
                var category = finishReason is "length" or "content_filter"
                    ? AiErrorCategory.Truncated
                    : AiErrorCategory.ResponseFormat;
                throw new AiRequestException(category,
                    $"AI 响应未正常结束（finish_reason={finishReason ?? "<null>"}）。");
            }

            if (!choice.TryGetProperty("message", out var message) ||
                !message.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.String)
            {
                throw new AiRequestException(AiErrorCategory.ResponseFormat, "AI 响应缺少最终文本结果。");
            }

            var text = content.GetString();
            if (string.IsNullOrWhiteSpace(text))
            {
                throw new AiRequestException(AiErrorCategory.ResponseFormat, "AI 响应返回了空的最终回答。");
            }

            return text;
        }
        catch (JsonException)
        {
            throw new AiRequestException(AiErrorCategory.ResponseFormat, "AI 响应不是有效 JSON。");
        }
    }
}

public sealed record AiConnectionTestResult(bool Success, AiErrorCategory? ErrorCategory, string Message);
