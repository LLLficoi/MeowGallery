using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed record AiImageRequestTiming(
    long EncodeMilliseconds,
    long HttpMilliseconds,
    long ValidationMilliseconds,
    int HttpAttempts = 1);

/// <summary>
/// In-process tagging harness: selects requested types, encodes a derived JPEG, builds the
/// bounded prompt/request through an adapter, parses one strict JSON result and validates it
/// against the requested scope. It has no library write access and never submits local paths,
/// file names, existing tag values or raw job documents.
/// </summary>
public sealed class TaggingHarness : IDisposable
{
    private readonly LibraryService? _library;
    private readonly AiApiTransport _transport;
    private readonly SourcePostVerifier _verifier;

    public TaggingHarness(
        LibraryService? library = null,
        HttpClient? httpClient = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        int maxRateLimitRetries = AiApiTransport.DefaultMaxRateLimitRetries,
        SourcePostVerifier? verifier = null)
    {
        _verifier = verifier ?? SourcePostVerifier.Shared;
        _library = library;
        _transport = new AiApiTransport(httpClient, delay, maxRateLimitRetries);
    }

    public async Task<TaggingResultDocument> TagImageAsync(
        AiConnectionProfile profile,
        string apiKey,
        TaggingJobDocument job,
        TaggingJobImage image,
        IReadOnlyList<string> targetTypeKeys,
        CancellationToken cancellationToken = default,
        Func<CancellationToken, Task>? beforeAttempt = null,
        Action<AiImageRequestTiming>? onTiming = null,
        bool allowRateLimitRetries = true,
        bool explicitSourceResearch = false)
    {
        var profileErrors = AiProfileRules.Validate(profile);
        if (profileErrors.Count > 0)
        {
            throw new AiRequestException(AiErrorCategory.Configuration, string.Join(" ", profileErrors));
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new AiRequestException(AiErrorCategory.Configuration, "未配置本机 API Key。");
        }

        if (_library is null)
        {
            throw new InvalidOperationException("未提供图库服务，无法解析图片。");
        }

        if (!Guid.TryParse(image.ImageId, out var imageId))
        {
            throw new InvalidDataException("任务图片 ID 无效。");
        }

        var record = _library.Images.FirstOrDefault(i => i.ImageId == imageId)
                     ?? throw new InvalidDataException("任务图片已不在图库中。");
        var requestedTypes = job.Types
            .Where(t => targetTypeKeys.Contains(t.Key, StringComparer.OrdinalIgnoreCase))
            .ToList();
        if (requestedTypes.Count == 0)
        {
            throw new AiRequestException(AiErrorCategory.Configuration, "目标类型集合为空，未发送请求。");
        }

        var adapter = AiAdapterRegistry.Create(profile.Adapter);
        if (!string.Equals(adapter.SupportedMode, profile.Mode, StringComparison.OrdinalIgnoreCase))
        {
            throw new AiRequestException(AiErrorCategory.Configuration,
                $"适配器 {profile.Adapter} 不支持模式 {profile.Mode}，禁止静默降级。");
        }

        if (!targetTypeKeys.ToHashSet(StringComparer.OrdinalIgnoreCase)
                .SetEquals(requestedTypes.Select(t => t.Key)))
            throw new AiRequestException(AiErrorCategory.Configuration, "任务缺少请求的标签类型。");
        var attribution = new SourceAttribution(record, requestedTypes, _verifier, _library, job, beforeAttempt);
        var sourceTypes = requestedTypes.Where(t => t.OpenEnded && t.Key is "source_url" or "source_platform").ToList();
        var search = profile.Mode == AiTagModes.Research && sourceTypes.Count > 0 ? new SourcePlatformSearch() : null;
        if (search != null && sourceTypes.Count == requestedTypes.Count)
        {
            if (beforeAttempt != null) await beforeAttempt(cancellationToken).ConfigureAwait(false);
            await attribution.CheckMetadataAsync(cancellationToken).ConfigureAwait(false);
        }

        AiRequestException InvalidResult(string message, string diagnostic) =>
            new(AiErrorCategory.InvalidResult, message) { ResultDiagnostic = diagnostic + attribution.CheckSummary };

        void Validate(TaggingResultDocument doc, IReadOnlyList<string> keys, string step)
        {
            var expected = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [image.ImageId] = keys
            };
            var validation = AiResultValidator.ValidateStrict(doc, _library.TagLibrary,
                job.RunId ?? string.Empty, job.LibraryVersion, expected);
            if (validation.Errors.Count > 0)
                throw InvalidResult("AI 结果未通过范围校验：" + string.Join("；", validation.Errors.Take(8)),
                    step + " · " + AiResultValidator.DescribeFailure(validation.Errors));
        }

        var encodeWatch = System.Diagnostics.Stopwatch.StartNew();
        var maxDimension = AiImageEncoder.MaxDimensionForMode(profile.Mode);
        var dataUrl = AiImageEncoder.EncodeRecordAsDataUrl(record, maxDimension);
        encodeWatch.Stop();
        var httpWatch = new System.Diagnostics.Stopwatch();
        var validationWatch = new System.Diagnostics.Stopwatch();
        int sends = 0;
        async Task BeforeSend(CancellationToken token)
        {
            if (beforeAttempt != null) await beforeAttempt(token).ConfigureAwait(false);
            sends++;
        }

        async Task<TaggingResultDocument> RequestAsync(List<TaggingJobType> types, string? followUp = null)
        {
            var prompt = AiPromptBuilder.BuildPrompt(
                adapter.AdapterId, types, job.RunId ?? string.Empty, job.LibraryVersion, image.ImageId, followUp);
            var requestJson = adapter.BuildRequestBody(profile, prompt, dataUrl);
            httpWatch.Start();
            var responseBody = await _transport.SendChatCompletionsAsync(
                profile, apiKey, requestJson, cancellationToken,
                allowRateLimitRetries: allowRateLimitRetries, beforeAttempt: BeforeSend).ConfigureAwait(false);
            httpWatch.Stop();
            validationWatch.Start();
            var content = AiAdapterRegistry.ExtractCompletionContent(responseBody);
            string resultJson;
            try
            {
                resultJson = AiResultJsonParser.ExtractSingleJsonObject(content);
            }
            catch (InvalidDataException ex)
            {
                throw InvalidResult(ex.Message, "未提取到单一 JSON 对象");
            }

            TaggingResultDocument document;
            try
            {
                document = JsonSerializer.Deserialize<TaggingResultDocument>(resultJson, TaggingJobCodec.JsonOptions)
                           ?? throw new InvalidDataException("AI 结果为 null。");
            }
            catch (JsonException)
            {
                throw InvalidResult("AI 结果 JSON 结构无效。", "JSON 字段结构或类型错误");
            }
            catch (InvalidDataException ex)
            {
                throw InvalidResult(ex.Message, "JSON 结果为空");
            }

            Validate(document, types.Select(t => t.Key).ToList(), "模型结果");
            search?.Observe(responseBody, resultJson);
            validationWatch.Stop();
            return document;
        }

        try
        {
            var document = await RequestAsync(requestedTypes).ConfigureAwait(false);
            var item = document.Items.Single();
            item.SourceSearches = null;
            if (search != null)
            {
                httpWatch.Start();
                var followUp = await search.PrepareFollowUpAsync(_transport, profile, apiKey, explicitSourceResearch,
                    BeforeSend, cancellationToken).ConfigureAwait(false);
                httpWatch.Stop();
                if (followUp != null)
                {
                    var extra = await RequestAsync(sourceTypes, followUp).ConfigureAwait(false);
                    item.Tags.AddRange(extra.Items.Single().Tags);
                }
                item.SourceSearches = search.Results;
            }
            validationWatch.Start();
            await attribution.CompleteAsync(item, cancellationToken, search?.LocalCandidates).ConfigureAwait(false);
            if (search != null) Validate(document, targetTypeKeys, "合并结果");
            return document;
        }
        finally
        {
            httpWatch.Stop();
            validationWatch.Stop();
            onTiming?.Invoke(new AiImageRequestTiming(
                encodeWatch.ElapsedMilliseconds,
                httpWatch.ElapsedMilliseconds,
                validationWatch.ElapsedMilliseconds, sends));
        }
    }

    public void Dispose() => _transport.Dispose();
}

/// <summary>
/// Explicit, potentially billable synthetic connection test. It never reads gallery images,
/// never touches the queue and never writes tags.
/// </summary>
public static class AiConnectionTester
{
    private static readonly (string Name, byte R, byte G, byte B)[] Colors =
    {
        ("red", 235, 35, 35),
        ("green", 35, 190, 70),
        ("blue", 35, 80, 235),
        ("yellow", 240, 205, 25)
    };

    private static readonly string[] Positions =
    {
        "top-left", "top-right", "bottom-left", "bottom-right"
    };

    public static async Task<AiConnectionTestResult> TestAsync(
        AiConnectionProfile profile,
        string apiKey,
        HttpClient? httpClient = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        CancellationToken cancellationToken = default)
    {
        var profileErrors = AiProfileRules.Validate(profile);
        if (profileErrors.Count > 0)
        {
            return new AiConnectionTestResult(false, AiErrorCategory.Configuration,
                "配置错误：" + string.Join(" ", profileErrors));
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return new AiConnectionTestResult(false, AiErrorCategory.Configuration,
                "未配置本机 API Key，无法测试。");
        }

        try
        {
            var grid = CreateRandomColorGrid();
            var prompt =
                "This is a synthetic image-input connection test, not a gallery image. " +
                "The attached 2x2 grid contains one solid color in each quadrant: red, green, blue and yellow. " +
                "Determine the color in the bottom-right quadrant, and locate the color " + grid.TargetColor + ". " +
                "Return ONLY one raw JSON object (no markdown fences, no commentary) with this exact shape: " +
                "{\"schemaVersion\":1,\"kind\":\"meow-connection-test\"," +
                "\"bottomRightColor\":\"red|green|blue|yellow\"," +
                "\"targetColor\":\"" + grid.TargetColor + "\"," +
                "\"targetPosition\":\"top-left|top-right|bottom-left|bottom-right\"," +
                "\"confidence\":0.0}";
            var adapter = AiAdapterRegistry.Create(profile.Adapter);
            var requestJson = adapter.BuildRequestBody(profile, prompt, AiImageEncoder.ToDataUrl(grid.Jpeg));
            var transport = new AiApiTransport(httpClient, delay, maxRateLimitRetries: 0);
            try
            {
                var responseBody = await transport.SendChatCompletionsAsync(
                    profile, apiKey.Trim(), requestJson, cancellationToken, allowRateLimitRetries: false)
                    .ConfigureAwait(false);
                var content = AiAdapterRegistry.ExtractCompletionContent(responseBody);
                var errors = ValidateGridAnswer(content, grid);
                if (errors.Count > 0)
                {
                    return new AiConnectionTestResult(false, AiErrorCategory.ResponseFormat,
                        "响应格式错误：" + string.Join("；", errors));
                }

                return new AiConnectionTestResult(true, null,
                    "测试通过：合成色块图的颜色与位置识别一致，JSON 形状正确。该结果只说明本次请求成功，不代表所有图库图片都可识别。");
            }
            finally
            {
                transport.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (AiRequestException ex)
        {
            var category = MapTestCategory(ex.Category);
            return new AiConnectionTestResult(false, category, FormatTestError(category, ex));
        }
        catch (Exception)
        {
            return new AiConnectionTestResult(false, AiErrorCategory.ResponseFormat, "响应格式错误：无法解析测试响应。");
        }
    }

    public static string FormatTestError(AiErrorCategory category, AiRequestException ex)
    {
        var prefix = category switch
        {
            AiErrorCategory.Authentication => "认证失败",
            AiErrorCategory.RejectedInput => "图片输入被拒绝",
            AiErrorCategory.Timeout => "超时",
            AiErrorCategory.ResponseFormat => "响应格式错误",
            AiErrorCategory.RateLimited => "频率限制",
            AiErrorCategory.Configuration => "配置错误",
            _ => "请求失败"
        };
        var diagnostic = ex.ToDiagnostic();
        return $"{prefix}（{diagnostic}）";
    }

    private static AiErrorCategory MapTestCategory(AiErrorCategory category)
        => category switch
        {
            AiErrorCategory.Authentication => AiErrorCategory.Authentication,
            AiErrorCategory.RejectedInput => AiErrorCategory.RejectedInput,
            AiErrorCategory.Timeout => AiErrorCategory.Timeout,
            AiErrorCategory.ResponseFormat or AiErrorCategory.InvalidResult or AiErrorCategory.Truncated
                => AiErrorCategory.ResponseFormat,
            _ => category
        };

    private static List<string> ValidateGridAnswer(string content, ColorGrid grid)
    {
        var errors = new List<string>();
        string json;
        try
        {
            json = AiResultJsonParser.ExtractSingleJsonObject(content);
        }
        catch (InvalidDataException ex)
        {
            return new List<string> { ex.Message };
        }

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new List<string> { "结果不是 JSON 对象。" };
            }

            if (!root.TryGetProperty("schemaVersion", out var schema) ||
                schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != 1)
            {
                errors.Add("schemaVersion 必须为 1。");
            }

            if (!root.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String ||
                !string.Equals(kind.GetString(), "meow-connection-test", StringComparison.Ordinal))
            {
                errors.Add("kind 字段不匹配。");
            }

            if (!root.TryGetProperty("bottomRightColor", out var bottomRight) ||
                bottomRight.ValueKind != JsonValueKind.String ||
                !string.Equals(bottomRight.GetString(), grid.ExpectedBottomRightColor, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("右下角颜色识别不一致。");
            }

            if (!root.TryGetProperty("targetColor", out var targetColor) ||
                targetColor.ValueKind != JsonValueKind.String ||
                !string.Equals(targetColor.GetString(), grid.TargetColor, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("目标颜色字段不一致。");
            }

            if (!root.TryGetProperty("targetPosition", out var targetPosition) ||
                targetPosition.ValueKind != JsonValueKind.String ||
                !string.Equals(targetPosition.GetString(), grid.TargetPosition, StringComparison.OrdinalIgnoreCase))
            {
                errors.Add("目标颜色位置识别不一致。");
            }

            if (!root.TryGetProperty("confidence", out var confidence) ||
                confidence.ValueKind != JsonValueKind.Number ||
                !confidence.TryGetDouble(out var value) ||
                !double.IsFinite(value) || value < 0d || value > 1d)
            {
                errors.Add("confidence 必须是 0 到 1 的有限数字。");
            }
        }
        catch (JsonException)
        {
            errors.Add("结果不是有效 JSON。");
        }

        return errors;
    }

    private sealed record ColorGrid(
        byte[] Jpeg,
        string TargetColor,
        string TargetPosition,
        string ExpectedBottomRightColor);

    private static ColorGrid CreateRandomColorGrid()
    {
        var order = Colors.OrderBy(_ => Random.Shared.Next()).ToList();
        var targetIndex = Random.Shared.Next(0, 3); // Ensure a non-bottom-right target quadrant.
        const int cell = 64;
        const int width = cell * 2;
        const int height = cell * 2;
        var stride = width * 4;
        var pixels = new byte[height * stride];
        for (var quadrant = 0; quadrant < 4; quadrant++)
        {
            var color = order[quadrant];
            var startX = quadrant % 2 == 0 ? 0 : cell;
            var startY = quadrant < 2 ? 0 : cell;
            for (var y = startY; y < startY + cell; y++)
            {
                for (var x = startX; x < startX + cell; x++)
                {
                    var offset = y * stride + x * 4;
                    pixels[offset] = color.B;
                    pixels[offset + 1] = color.G;
                    pixels[offset + 2] = color.R;
                    pixels[offset + 3] = 255;
                }
            }
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride);
        bitmap.Freeze();
        return new ColorGrid(
            AiImageEncoder.EncodeBitmap(bitmap),
            order[targetIndex].Name,
            Positions[targetIndex],
            order[3].Name);
    }
}
