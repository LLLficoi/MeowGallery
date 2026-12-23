using System.IO;
using System.Text.Json;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public static class AiResultJsonParser
{
    /// <summary>
    /// Extract exactly one JSON object. Accepts a single optional markdown fence around the
    /// object, and rejects prose before/after, multiple objects or malformed JSON.
    /// </summary>
    public static string ExtractSingleJsonObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new InvalidDataException("AI 服务未返回结果文本。");
        }

        var trimmed = text.Trim().Trim('\uFEFF').Trim();
        if (trimmed.Length == 0)
        {
            throw new InvalidDataException("AI 服务返回了空结果。");
        }

        if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            var firstLineEnd = trimmed.IndexOf('\n');
            if (firstLineEnd < 0)
            {
                throw new InvalidDataException("AI 结果代码围栏格式错误。");
            }

            var firstLine = trimmed[..firstLineEnd].Trim();
            if (!(firstLine.Equals("```", StringComparison.Ordinal) ||
                  firstLine.StartsWith("```json", StringComparison.OrdinalIgnoreCase)))
            {
                throw new InvalidDataException("AI 结果代码围栏格式错误。");
            }

            var bodyAndFence = trimmed[(firstLineEnd + 1)..];
            var closing = bodyAndFence.LastIndexOf("```", StringComparison.Ordinal);
            if (closing < 0 || bodyAndFence[(closing + 3)..].Trim().Length != 0)
            {
                throw new InvalidDataException("AI 结果代码围栏后存在多余内容。");
            }

            trimmed = bodyAndFence[..closing].Trim();
            if (trimmed.Contains("```", StringComparison.Ordinal))
            {
                throw new InvalidDataException("AI 结果包含多个代码围栏或多余内容。");
            }
        }

        if (trimmed.Length == 0 || trimmed[0] != '{')
        {
            throw new InvalidDataException("AI 结果不是单一的 JSON 对象。");
        }

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException("AI 结果不是 JSON 对象。");
            }
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("AI 结果不是有效且单一的 JSON 对象：" + ex.Message, ex);
        }

        return trimmed;
    }
}

public sealed record AiStrictResultValidation(
    IReadOnlyList<TagSuggestion> Suggestions,
    IReadOnlyList<string> Errors);

public static class AiResultValidator
{
    // Validation errors can echo arbitrary model output. Only log fixed labels and known field names.
    internal static string DescribeFailure(IReadOnlyList<string> errors)
    {
        string[] labels =
        [
            "不支持的结果 schemaVersion", "结果 runId 与任务不匹配", "结果 libraryVersion 与任务不匹配",
            "结果中的图片或标签结构无效", "结果为空", "结果包含无效的 imageId", "结果包含重复的 imageId",
            "结果包含不属于本任务的 imageId", "结果遗漏了请求图片", "结果包含未请求或未知的标签类型",
            "结果遗漏了请求类型", "置信度必须是 0..1 的有限数字", "开放式标签值不能为空",
            "开放式标签值无效", "未知标签值", "原帖链接必须是有效的 http/https URL", "重复标签",
            "单选类型只能返回一个值", "多选类型不能同时返回无属性与其他值", "开放式标签值过多"
        ];
        string[] fields = ["source_url", "source_platform", "official_cg_url", "coser", "ip", "character"];
        return string.Join("、", errors.Select(error =>
        {
            var label = labels.FirstOrDefault(l => error.StartsWith(l, StringComparison.Ordinal));
            if (label is null) return "图片或标签结构不符合要求";
            var field = fields.FirstOrDefault(f => error.StartsWith($"{label}：{f}（图片 ", StringComparison.Ordinal));
            return field is null ? label : $"{label} {field}";
        }).Distinct().Take(3));
    }

    public static IReadOnlyList<string> ValidateScope(
        TaggingResultDocument document,
        TagLibrary library,
        string expectedRunId,
        string expectedLibraryVersion,
        IReadOnlyDictionary<string, IReadOnlyList<string>> expectedScopeByImage)
    {
        var errors = new List<string>();
        if (document.SchemaVersion != 1)
        {
            errors.Add($"不支持的结果 schemaVersion：{document.SchemaVersion}（需要 1）。");
        }

        if (!string.Equals(document.RunId, expectedRunId, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add("结果 runId 与任务不匹配。");
        }

        if (!string.Equals(document.LibraryVersion, expectedLibraryVersion, StringComparison.Ordinal))
        {
            errors.Add("结果 libraryVersion 与任务不匹配。");
        }

        var items = document.Items ?? new List<TaggingResultItem>();
        if (items.Any(i => i is null || i.Tags is null || i.Tags.Any(t => t is null)))
        {
            errors.Add("结果中的图片或标签结构无效。");
            return errors;
        }
        if (items.Count == 0)
        {
            errors.Add("结果为空，至少需要一项。");
            return errors;
        }

        var expectedImages = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (imageId, typeKeys) in expectedScopeByImage)
        {
            expectedImages[imageId] = typeKeys;
        }

        var seenImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.ImageId) || !Guid.TryParse(item.ImageId, out _))
            {
                errors.Add("结果包含无效的 imageId：" + item.ImageId);
                continue;
            }

            if (!seenImages.Add(item.ImageId))
            {
                errors.Add("结果包含重复的 imageId：" + item.ImageId);
                continue;
            }

            if (!expectedImages.TryGetValue(item.ImageId, out var expectedTypes))
            {
                errors.Add("结果包含不属于本任务的 imageId：" + item.ImageId);
                continue;
            }

            var expectedTypeSet = expectedTypes.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var expectedEntries = expectedTypes
                .Select(k => library.FindType(k))
                .Where(t => t is not null)
                .ToDictionary(t => t!.Key, t => t!, StringComparer.OrdinalIgnoreCase);
            var tags = item.Tags ?? new List<TaggingResultEntry>();
            if (tags.Count == 0)
            {
                errors.Add($"图片 {item.ImageId} 的 tags 为空。");
                continue;
            }

            var seenTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in tags)
            {
                var typeKey = entry.Type ?? string.Empty;
                if (!expectedTypeSet.Contains(typeKey))
                {
                    errors.Add($"结果包含未请求或未知的标签类型：{typeKey}（图片 {item.ImageId}）");
                    continue;
                }

                if (!expectedEntries.TryGetValue(typeKey, out var type))
                {
                    errors.Add($"标签库中不存在类型：{typeKey}（图片 {item.ImageId}）");
                    continue;
                }

                seenTypes.Add(type.Key);
                if (!entry.Confidence.HasValue ||
                    !double.IsFinite(entry.Confidence.Value) ||
                    entry.Confidence.Value < 0d ||
                    entry.Confidence.Value > 1d)
                {
                    errors.Add($"置信度必须是 0..1 的有限数字：{typeKey}（图片 {item.ImageId}）");
                }

                if (type.IsOpen)
                {
                    var raw = (entry.Value ?? string.Empty).Trim();
                    if (raw.Length == 0)
                    {
                        errors.Add($"开放式标签值不能为空：{typeKey}（图片 {item.ImageId}）");
                    }
                    else if (!OpenTagRules.IsNoneKey(type, raw) &&
                             !OpenTagRules.TryNormalizeValue(raw, out _, out var openError))
                    {
                        errors.Add($"开放式标签值无效：{typeKey}（图片 {item.ImageId}）：{openError}");
                    }
                }
                else if (type.FindValue(entry.Value ?? string.Empty) is null)
                {
                    errors.Add($"未知标签值：{typeKey}/{entry.Value}（图片 {item.ImageId}）");
                }
            }

            foreach (var missing in expectedTypeSet.Where(k => !seenTypes.Contains(k)))
            {
                errors.Add($"结果遗漏了请求类型：{missing}（图片 {item.ImageId}）");
            }
        }

        foreach (var missingImage in expectedImages.Keys.Where(k => !seenImages.Contains(k)))
        {
            errors.Add("结果遗漏了请求图片：" + missingImage);
        }

        // Shared value rules: single/multi-select exclusivity, open max values, duplicate entries.
        var sharedErrors = new List<string>();
        TaggingJobCodec.ToSuggestions(document, library, sharedErrors);
        foreach (var error in sharedErrors)
        {
            if (!errors.Contains(error, StringComparer.Ordinal))
            {
                errors.Add(error);
            }
        }

        return errors;
    }

    public static AiStrictResultValidation ValidateStrict(
        TaggingResultDocument document,
        TagLibrary library,
        string expectedRunId,
        string expectedLibraryVersion,
        IReadOnlyDictionary<string, IReadOnlyList<string>> expectedScopeByImage)
    {
        var errors = ValidateScope(document, library, expectedRunId, expectedLibraryVersion, expectedScopeByImage)
            .ToList();
        if (errors.Count > 0)
        {
            return new AiStrictResultValidation(Array.Empty<TagSuggestion>(), errors);
        }

        var sharedErrors = new List<string>();
        var suggestions = TaggingJobCodec.ToSuggestions(document, library, sharedErrors);
        if (sharedErrors.Count > 0)
        {
            return new AiStrictResultValidation(Array.Empty<TagSuggestion>(),
                sharedErrors.Distinct(StringComparer.Ordinal).ToList());
        }

        // ToSuggestions can silently skip invalid entries only when errors are absent; enforce exact
        // scope counts defensively by checking the generated suggestion type set again.
        var expected = expectedScopeByImage.Values
            .SelectMany(v => v)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var actual = suggestions.Select(s => s.TypeKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!expected.SetEquals(actual))
        {
            return new AiStrictResultValidation(Array.Empty<TagSuggestion>(),
                new[] { "结果类型集合与任务请求不一致。" });
        }

        return new AiStrictResultValidation(suggestions, Array.Empty<string>());
    }
}
