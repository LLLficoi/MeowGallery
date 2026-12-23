using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PicViewer.Core.Models;

/// <summary>
/// Non-secret execution binding stored with a locally queued job. Offline CLI exports omit it.
/// </summary>
public sealed class TaggingJobExecution
{
    public string Engine { get; set; } = string.Empty;
    public string? ProfileId { get; set; }
    public string Adapter { get; set; } = string.Empty;
    public string EndpointHash { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty;
    public string PromptVersion { get; set; } = string.Empty;
    /// <summary>Per imageId target type keys computed from library, mode and manual overrides at enqueue.</summary>
    public Dictionary<string, List<string>> TargetTypeKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public bool Matches(AiExecutionBinding binding)
    {
        if (!string.Equals(Engine, binding.Engine, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Adapter, binding.Adapter, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Mode, binding.Mode, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Model, binding.Model, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(PromptVersion, binding.PromptVersion, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(EndpointHash, binding.EndpointHash, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(binding.ProfileId))
        {
            return string.IsNullOrWhiteSpace(ProfileId);
        }

        return string.Equals(ProfileId, binding.ProfileId, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed record AiExecutionBinding(
    string Engine,
    string? ProfileId,
    string Adapter,
    string EndpointHash,
    string Model,
    string Mode,
    string PromptVersion,
    bool ApplyBuiltinScope)
{
    public static AiExecutionBinding ForProfile(AiConnectionProfile profile)
    {
        var normalized = AiEndpoint.TryNormalizeBaseUrl(profile.BaseUrl, out var url, out _)
            ? url
            : (profile.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        return new AiExecutionBinding(
            AiEngines.BuiltinApi,
            profile.Id,
            profile.Adapter.Trim().ToLowerInvariant(),
            AiEndpoint.ComputeEndpointHash(profile.Adapter, normalized),
            profile.Model.Trim(),
            profile.Mode.Trim().ToLowerInvariant(),
            AiProfileRules.PromptVersion,
            ApplyBuiltinScope: true);
    }

    public static AiExecutionBinding ForDsh(AppSettings settings)
    {
        var options = DshCliTagWorkerOptions.FromSettings(settings);
        var destination = AiEndpoint.ComputeEndpointHash(
            "dsh-cli",
            $"dsh:{options.Executable}|{options.EntryPath}|{options.DshHome}|{options.Provider}|{options.Model}|{options.ReasoningEffort}|{options.UseStoredAuth}");
        return new AiExecutionBinding(
            AiEngines.DshCli,
            null,
            "dsh-cli",
            destination,
            options.Model,
            "legacy",
            "dsh-cli-v1",
            ApplyBuiltinScope: false);
    }
}

/// <summary>File-based AI tagging job: the tag library plus the images and their existing tags.</summary>
public sealed class TaggingJobDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string Kind { get; set; } = "MeowGallery.TagJob";
    /// <summary>Present for bridge queue runs; optional for legacy offline --export-tag-job files.</summary>
    public string? RunId { get; set; }
    public string? Reason { get; set; }
    public DateTimeOffset GeneratedAt { get; set; }
    public string LibraryVersion { get; set; } = string.Empty;
    public string Instructions { get; set; } =
        "封闭类型遵循 types[].values 与 multiSelect：单选恰好一个 value key；多选返回所有适用 value key，没有适用值时才只返回 isNone=true 的 value，不能与正选混用。openEnded=true 的开放类型 value 为自由文本（none 时用该类型的 none key），必要时可只读联网核实；不确定返回 none，不编造。existingTags 中 source=manual 的标签是人工 Override：该图该类型整个跳过，AI 结果会被忽略。";
    public List<TaggingJobType> Types { get; set; } = new();
    public List<TaggingJobImage> Images { get; set; } = new();
    /// <summary>Present only for locally bound queue jobs; never present in offline exports.</summary>
    public TaggingJobExecution? Execution { get; set; }
}

public sealed class TaggingJobType
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string NameEn { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public bool MultiSelect { get; set; }
    public bool OpenEnded { get; set; }
    public List<TaggingJobValue> Values { get; set; } = new();
}

public sealed class TaggingJobValue
{
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string NameEn { get; set; } = string.Empty;
    public bool IsNone { get; set; }
}

public sealed class TaggingJobImage
{
    public string ImageId { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public int Width { get; set; }
    public int Height { get; set; }
    public long FileSize { get; set; }
    public List<TaggingJobExistingTag> ExistingTags { get; set; } = new();
}

public sealed class TaggingJobExistingTag
{
    public string Type { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public double? Confidence { get; set; }
}

/// <summary>Write-back document produced by an external AI/tagger.</summary>
public sealed class TaggingResultDocument
{
    // A locally constructed result defaults to v1. Wire input must declare its version.
    [JsonRequired]
    public int SchemaVersion { get; set; } = 1;
    public string? RunId { get; set; }
    public string? LibraryVersion { get; set; }
    public List<TaggingResultItem> Items { get; set; } = new();
}

public sealed class TaggingResultItem
{
    public string ImageId { get; set; } = string.Empty;
    public List<TaggingResultEntry> Tags { get; set; } = new();
    public List<SourceCheck>? SourceChecks { get; set; }
    public List<SourceSearch>? SourceSearches { get; set; }
    public int? ModelSourceUrlCount { get; set; }
}

public sealed class TaggingResultEntry
{
    public string Type { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public double? Confidence { get; set; }
}

public static class TaggingJobCodec
{
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static TaggingJobDocument CreateJob(
        LibraryService library,
        DateTimeOffset generatedAt,
        IReadOnlyCollection<Guid>? imageIds = null,
        string? runId = null,
        string? reason = null)
    {
        var types = library.TagLibrary.Types
            .OrderBy(t => t.DisplayOrder).ThenBy(t => t.TypeId).ToList();
        var typeKeys = types.ToDictionary(t => t.TypeId, t => t.Key);
        var valueKeys = types.SelectMany(t => t.Values).ToDictionary(v => v.ValueId, v => v.Key);
        var assignmentsByImage = library.TagAssignments
            .GroupBy(a => a.ImageId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var openAssignmentsByImage = library.OpenTagAssignments
            .GroupBy(a => a.ImageId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var images = new List<TaggingJobImage>(library.Images.Count);
        var wanted = imageIds is null ? null : imageIds.ToHashSet();
        foreach (var image in library.Images
                     .Where(i => wanted is null || wanted.Contains(i.ImageId))
                     .OrderBy(i => i.FilePath, StringComparer.OrdinalIgnoreCase))
        {
            var existing = new List<TaggingJobExistingTag>();
            if (assignmentsByImage.TryGetValue(image.ImageId, out var assignments))
            {
                foreach (var assignment in assignments
                             .Where(a => !TagLibraryRules.IsAssignmentExpired(library.TagLibrary, a))
                             .OrderBy(a => library.TagLibrary.FindType(a.TypeId)?.DisplayOrder ?? int.MaxValue))
                {
                    if (typeKeys.TryGetValue(assignment.TypeId, out var typeKey) &&
                        valueKeys.TryGetValue(assignment.ValueId, out var valueKey))
                    {
                        existing.Add(new TaggingJobExistingTag
                        {
                            Type = typeKey,
                            Value = valueKey,
                            Source = assignment.IsManual ? "manual" : "ai",
                            Confidence = assignment.Confidence
                        });
                    }
                }
            }

            if (openAssignmentsByImage.TryGetValue(image.ImageId, out var openAssignments))
            {
                foreach (var assignment in openAssignments
                             .Where(a => !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, a)))
                {
                    if (!typeKeys.TryGetValue(assignment.TypeId, out var typeKey))
                    {
                        continue;
                    }

                    var type = library.TagLibrary.FindType(assignment.TypeId);
                    if (type is null || !type.IsOpen)
                    {
                        continue;
                    }

                    existing.Add(new TaggingJobExistingTag
                    {
                        Type = typeKey,
                        Value = assignment.IsNone ? type.NoneValue.Key : assignment.Value,
                        Source = assignment.IsManual ? "manual" : "ai",
                        Confidence = assignment.Confidence
                    });
                }

                existing = existing
                    .OrderBy(e => types.FindIndex(t => string.Equals(t.Key, e.Type, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }

            images.Add(new TaggingJobImage
            {
                ImageId = image.ImageId.ToString("N"),
                Path = image.FilePath,
                FileName = image.FileName,
                Width = image.Width,
                Height = image.Height,
                FileSize = image.FileSize,
                ExistingTags = existing
            });
        }

        return new TaggingJobDocument
        {
            RunId = runId,
            Reason = reason,
            GeneratedAt = generatedAt,
            LibraryVersion = library.TagLibrary.Version,
            Types = types.Select(t => new TaggingJobType
            {
                Key = t.Key,
                Name = t.Name,
                NameEn = t.NameEn ?? string.Empty,
                Description = t.Description ?? string.Empty,
                MultiSelect = t.MultiSelect,
                OpenEnded = t.IsOpen,
                Values = t.Values.OrderBy(v => v.DisplayOrder).Select(v => new TaggingJobValue
                {
                    Key = v.Key,
                    Name = v.Name,
                    NameEn = v.NameEn ?? string.Empty,
                    IsNone = v.IsNone
                }).ToList()
            }).ToList(),
            Images = images
        };
    }

    /// <summary>
    /// Validates a result document against the library. Any error means the caller should
    /// not apply the batch; suggestions are returned only for a fully valid document.
    /// </summary>
    public static IReadOnlyList<TagSuggestion> ToSuggestions(
        TaggingResultDocument document,
        TagLibrary library,
        List<string> errors)
    {
        var suggestions = new List<TagSuggestion>();
        if (document.SchemaVersion != 1)
        {
            errors.Add($"不支持的结果 schemaVersion：{document.SchemaVersion}");
        }

        if (!string.IsNullOrWhiteSpace(document.LibraryVersion) &&
            !string.Equals(document.LibraryVersion, library.Version, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"标签库版本不一致：结果 {document.LibraryVersion}，当前 {library.Version}");
        }

        foreach (var item in document.Items ?? new List<TaggingResultItem>())
        {
            if (!Guid.TryParse(item.ImageId, out var imageId))
            {
                errors.Add($"无效 ImageId：{item.ImageId}");
                continue;
            }

            var itemSeen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var byType = new Dictionary<string, List<TagSuggestion>>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in item.Tags ?? new List<TaggingResultEntry>())
            {
                var type = library.FindType(entry.Type ?? string.Empty);
                if (type is null)
                {
                    errors.Add($"未知标签类型：{entry.Type}（图片 {item.ImageId}）");
                    continue;
                }

                TagSuggestion suggestion;
                if (type.IsOpen)
                {
                    var raw = (entry.Value ?? string.Empty).Trim();
                    if (raw.Length == 0)
                    {
                        errors.Add($"开放式标签值不能为空：{entry.Type}（图片 {item.ImageId}）");
                        continue;
                    }

                    string valueKey;
                    if (OpenTagRules.IsNoneKey(type, raw))
                    {
                        valueKey = type.NoneValue.Key;
                    }
                    else if (!OpenTagRules.TryNormalizeValue(raw, out var normalized, out var error))
                    {
                        errors.Add($"开放式标签值无效：{entry.Type}/{raw}（图片 {item.ImageId}）：{error}");
                        continue;
                    }
                    else if (!OpenTagRules.IsValidSource(type.Key, normalized))
                    {
                        errors.Add($"原帖链接必须是有效的 http/https URL：{raw}（图片 {item.ImageId}）");
                        continue;
                    }
                    else
                    {
                        valueKey = normalized;
                    }

                    var seenKey = type.Key + "/" +
                                  (string.Equals(valueKey, type.NoneValue.Key, StringComparison.OrdinalIgnoreCase) ? "\0none" : valueKey);
                    if (!itemSeen.Add(seenKey))
                    {
                        errors.Add($"重复标签：{entry.Type}/{raw}（图片 {item.ImageId}）");
                        continue;
                    }

                    suggestion = new TagSuggestion(imageId, type.Key, valueKey, entry.Confidence);
                }
                else
                {
                    var value = type.FindValue(entry.Value ?? string.Empty);
                    if (value is null)
                    {
                        errors.Add($"未知标签值：{entry.Type}/{entry.Value}（图片 {item.ImageId}）");
                        continue;
                    }

                    if (!itemSeen.Add(type.Key + "/" + value.Key))
                    {
                        errors.Add($"重复标签：{entry.Type}/{entry.Value}（图片 {item.ImageId}）");
                        continue;
                    }

                    suggestion = new TagSuggestion(imageId, type.Key, value.Key, entry.Confidence);
                }

                suggestions.Add(suggestion);
                if (!byType.TryGetValue(type.Key, out var group))
                {
                    group = new List<TagSuggestion>();
                    byType[type.Key] = group;
                }
                group.Add(suggestion);
            }

            foreach (var (typeKey, group) in byType)
            {
                var type = library.FindType(typeKey)!;
                if (!type.MultiSelect && group.Count > 1)
                {
                    errors.Add($"单选类型只能返回一个值：{typeKey}（图片 {item.ImageId}）");
                    continue;
                }

                if (type.MultiSelect && group.Count > 1 &&
                    group.Any(s => IsNoneSuggestion(type, s)))
                {
                    errors.Add($"多选类型不能同时返回无属性与其他值：{typeKey}（图片 {item.ImageId}）");
                }

                if (type.IsOpen && group.Count > OpenTagRules.MaxValuesPerTypePerImage)
                {
                    errors.Add($"开放式标签值过多：{typeKey}（图片 {item.ImageId}）最多 {OpenTagRules.MaxValuesPerTypePerImage} 个");
                }
            }
        }

        if (errors.Count > 0)
        {
            return Array.Empty<TagSuggestion>();
        }

        return suggestions;
    }

    private static bool IsNoneSuggestion(TagTypeDefinition type, TagSuggestion suggestion)
        => type.IsOpen
            ? string.Equals(suggestion.ValueKey, type.NoneValue.Key, StringComparison.OrdinalIgnoreCase)
            : type.FindValue(suggestion.ValueKey)?.IsNone == true;
}
