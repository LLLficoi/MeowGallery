using System.IO;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed record AiTagOperationPlan(
    Guid ImageId,
    IReadOnlyList<string> MaxTargetTypeKeys,
    IReadOnlyList<string> FirstStageScope,
    string FirstStage,
    IReadOnlyList<string> ResearchStageScope);

public static class AiTagScope
{
    public const double SmartConfidenceThreshold = 0.75;

    private static readonly HashSet<string> VisualOpenKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ip", "character"
    };

    private static readonly HashSet<string> SourceOpenKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "coser", "source_platform", "source_url", "official_cg_url"
    };

    public static bool IsTypeEligible(TagTypeDefinition type, string mode)
    {
        if (string.Equals(mode, AiTagModes.Research, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!type.IsOpen)
        {
            return true;
        }

        return VisualOpenKeys.Contains(type.Key);
    }

    public static IReadOnlyList<string> GetSkippedVisualOpenTypes(TagLibrary library)
        => library.Types
            .Where(t => t.IsOpen && !VisualOpenKeys.Contains(t.Key))
            .OrderBy(t => t.DisplayOrder)
            .Select(t => string.IsNullOrWhiteSpace(t.Name) ? t.Key : t.Name)
            .ToList();

    public static HashSet<(Guid ImageId, int TypeId)> GetManualKeys(LibraryService library)
    {
        var keys = new HashSet<(Guid, int)>(
            library.TagAssignments
                .Where(a => a.IsManual && !TagLibraryRules.IsAssignmentExpired(library.TagLibrary, a))
                .Select(a => (a.ImageId, a.TypeId)));
        keys.UnionWith(library.OpenTagAssignments
            .Where(a => a.IsManual && !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, a))
            .Select(a => (a.ImageId, a.TypeId)));
        return keys;
    }

    // Fill-missing can span an entire library. Resolve the two assignment tables
    // once per batch instead of scanning both again for every selected image.
    internal static HashSet<(Guid ImageId, int TypeId)> GetExcludedTypes(
        LibraryService library, string operationKind, HashSet<Guid> selected,
        HashSet<(Guid ImageId, int TypeId)>? manualKeys = null)
    {
        var excluded = manualKeys is null ? GetManualKeys(library) : new HashSet<(Guid, int)>(manualKeys);
        if (operationKind != AiTagOperations.FillMissing) return excluded;

        var content = library.TagLibrary.FindType("content");
        var cg = content?.FindValue("game_cg");
        var release = library.TagLibrary.FindType("official_cg_url");
        foreach (var row in library.TagAssignments)
        {
            if (!selected.Contains(row.ImageId) || TagLibraryRules.IsAssignmentExpired(library.TagLibrary, row))
                continue;
            if (row.IsAi) excluded.Add((row.ImageId, row.TypeId));
            // Optional release metadata is only auto-researched for legacy libraries with a distinct CG label.
            if (release != null && row.TypeId == content?.TypeId && row.ValueId != cg?.ValueId)
                excluded.Add((row.ImageId, release.TypeId));
        }

        foreach (var row in library.OpenTagAssignments)
        {
            if (selected.Contains(row.ImageId) && row.IsAi && !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, row))
                excluded.Add((row.ImageId, row.TypeId));
        }

        return excluded;
    }

    public static HashSet<int> GetActiveAiTypeIds(LibraryService library, Guid imageId)
    {
        var types = new HashSet<int>();
        foreach (var assignment in library.TagAssignments)
        {
            if (assignment.ImageId == imageId && assignment.IsAi &&
                !TagLibraryRules.IsAssignmentExpired(library.TagLibrary, assignment))
            {
                types.Add(assignment.TypeId);
            }
        }

        foreach (var assignment in library.OpenTagAssignments)
        {
            if (assignment.ImageId == imageId && assignment.IsAi &&
                !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, assignment))
            {
                types.Add(assignment.TypeId);
            }
        }

        return types;
    }

    public static HashSet<int> GetActiveTypeIds(LibraryService library, Guid imageId)
    {
        var types = new HashSet<int>();
        foreach (var assignment in library.TagAssignments)
        {
            if (assignment.ImageId == imageId &&
                !TagLibraryRules.IsAssignmentExpired(library.TagLibrary, assignment))
            {
                types.Add(assignment.TypeId);
            }
        }

        foreach (var assignment in library.OpenTagAssignments)
        {
            if (assignment.ImageId == imageId &&
                !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, assignment))
            {
                types.Add(assignment.TypeId);
            }
        }

        return types;
    }

    public static bool IsSourceTypeKey(string? key)
        => key is not null && SourceOpenKeys.Contains(key);

    public static bool IsVisualType(TagTypeDefinition type)
        => !type.IsOpen || VisualOpenKeys.Contains(type.Key);

    public static List<string> ComputeTargetTypeKeys(
        TagLibrary library,
        Guid imageId,
        string mode,
        HashSet<(Guid ImageId, int TypeId)> manualKeys)
    {
        return library.Types
            .Where(t => IsTypeEligible(t, mode))
            .Where(t => !manualKeys.Contains((imageId, t.TypeId)))
            .OrderBy(t => t.DisplayOrder)
            .ThenBy(t => t.TypeId)
            .Select(t => t.Key)
            .ToList();
    }

    /// <summary>
    /// Compute the operation's allowed upper bound at enqueue: excludes active manual values,
    /// and for fill/auto-import also excludes every currently valid AI value (including none).
    /// Expired values remain eligible. Explicit refresh bypasses the AI exclusion within its scope.
    /// </summary>
    public static List<string> ComputeOperationMaxTypes(
        LibraryService library,
        Guid imageId,
        string operationKind,
        HashSet<(Guid ImageId, int TypeId)> manualKeys)
        => ComputeTargets(library, imageId, operationKind, GetExcludedTypes(library, operationKind, [imageId], manualKeys));

    private static List<string> ComputeTargets(LibraryService library, Guid imageId, string operationKind,
        HashSet<(Guid ImageId, int TypeId)> excluded)
    {
        var result = new List<string>();
        foreach (var type in library.TagLibrary.Types
                     .OrderBy(t => t.DisplayOrder).ThenBy(t => t.TypeId))
        {
            if (excluded.Contains((imageId, type.TypeId)))
            {
                continue;
            }

            if (operationKind == AiTagOperations.VisualRefresh && !IsVisualType(type))
            {
                continue;
            }

            if (operationKind == AiTagOperations.ResearchSources && !IsSourceTypeKey(type.Key))
            {
                continue;
            }

            result.Add(type.Key);
        }

        return result;
    }

    private static bool HasGameCgTag(LibraryService library, Guid imageId)
    {
        var type = library.TagLibrary.FindType("content");
        return type?.FindValue("game_cg") is { } cg &&
               library.TagAssignments.Any(a => a.ImageId == imageId && a.TypeId == type.TypeId &&
                   a.ValueId == cg.ValueId && !TagLibraryRules.IsAssignmentExpired(library.TagLibrary, a));
    }

    public static AiTagOperationPlan BuildOperationPlan(
        LibraryService library, Guid imageId, string strategy, string operationKind, out string? error)
        => BuildOperationPlan(library, imageId, strategy, operationKind, out error,
            GetExcludedTypes(library, operationKind, [imageId]));

    internal static AiTagOperationPlan BuildOperationPlan(
        LibraryService library,
        Guid imageId,
        string strategy,
        string operationKind,
        out string? error,
        HashSet<(Guid ImageId, int TypeId)> excluded)
    {
        error = null;
        if (!AiTagOperations.IsKnown(operationKind))
        {
            error = "未知的 AI 标签操作：" + operationKind;
            return new AiTagOperationPlan(imageId, Array.Empty<string>(), Array.Empty<string>(), AiTagStages.Visual,
                Array.Empty<string>());
        }

        var max = ComputeTargets(library, imageId, operationKind, excluded);
        var maxSet = max.ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (operationKind == AiTagOperations.VisualRefresh)
        {
            return new AiTagOperationPlan(imageId, max, max, AiTagStages.Visual, Array.Empty<string>());
        }

        if (operationKind == AiTagOperations.ResearchSources)
        {
            if (strategy == AiTaggingStrategies.Quick)
            {
                error = "当前“快速”策略只绑定画面识别连接，不能执行深度研究来源；请先绑定联网研究连接并选择智能或深度策略。";
                return new AiTagOperationPlan(imageId, max, Array.Empty<string>(), AiTagStages.Research,
                    Array.Empty<string>());
            }

            return new AiTagOperationPlan(imageId, max, max, AiTagStages.Research, max);
        }

        // Update (strategy refresh) and FillMissing/auto-import.
        if (strategy == AiTaggingStrategies.Deep)
        {
            // Deep keeps one complete research stage covering every eligible type.
            return new AiTagOperationPlan(imageId, max, max, AiTagStages.Research, max);
        }

        var visual = library.TagLibrary.Types
            .Where(t => maxSet.Contains(t.Key) && IsVisualType(t))
            .OrderBy(t => t.DisplayOrder).ThenBy(t => t.TypeId)
            .Select(t => t.Key)
            .ToList();
        return new AiTagOperationPlan(imageId, max, visual, AiTagStages.Visual, Array.Empty<string>());
    }

    public static Dictionary<string, List<string>> ComputeScopeForImages(
        LibraryService library,
        IReadOnlyCollection<Guid> imageIds,
        string mode,
        out List<Guid> skippedImages)
    {
        var manualKeys = GetManualKeys(library);
        var existing = library.Images.Select(i => i.ImageId).ToHashSet();
        var scope = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        skippedImages = new List<Guid>();
        foreach (var imageId in imageIds)
        {
            if (!existing.Contains(imageId))
            {
                continue;
            }

            var target = ComputeTargetTypeKeys(library.TagLibrary, imageId, mode, manualKeys);
            if (target.Count == 0)
            {
                skippedImages.Add(imageId);
                continue;
            }

            scope[imageId.ToString("N")] = target;
        }

        return scope;
    }

    /// <summary>
    /// Deterministic Smart follow-up decision after the visual stage.
    /// Only identity types produced by this operation's visual stage are eligible for uncertainty
    /// rechecks; selected source options are added only when missing/expired. Manual values and
    /// newly valid values are rechecked.
    /// </summary>
    public static IReadOnlyList<string> DecideSmartResearchTypes(
        LibraryService library,
        Guid imageId,
        AiTagOperation operation,
        IReadOnlyList<string> visualTargets,
        IReadOnlyList<TagSuggestion> appliedVisualSuggestions)
    {
        var operationKind = operation.Kind;
        if (operationKind is not (AiTagOperations.Update or AiTagOperations.FillMissing))
        {
            return Array.Empty<string>();
        }

        var maxSet = operation.MaxTargetTypes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var manualKeys = GetManualKeys(library);
        var research = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visualTargetSet = visualTargets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visualByType = appliedVisualSuggestions
            .Where(s => s.ImageId == imageId)
            .GroupBy(s => s.TypeKey, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var identityKey in new[] { "ip", "character" })
        {
            var type = library.TagLibrary.FindType(identityKey);
            if (type is null || !maxSet.Contains(identityKey) || !visualTargetSet.Contains(identityKey) ||
                manualKeys.Contains((imageId, type.TypeId)))
            {
                continue;
            }

            if (!visualByType.TryGetValue(identityKey, out var entries) || entries.Count == 0)
            {
                continue;
            }

            // Confidence is mandatory on strict responses; a missing confidence is illegal and
            // must not participate in scheduling.
            if (entries.Any(e => !e.Confidence.HasValue || !double.IsFinite(e.Confidence.Value)))
            {
                throw new InvalidDataException("画面结果缺少合法置信度，无法进行智能决策。");
            }

            var isNone = entries.Any(e =>
                string.Equals(e.ValueKey, type.NoneValue.Key, StringComparison.OrdinalIgnoreCase));
            var positives = entries.Where(e =>
                !string.Equals(e.ValueKey, type.NoneValue.Key, StringComparison.OrdinalIgnoreCase)).ToList();
            if (positives.Count > 0)
            {
                var minConfidence = positives.Min(e => e.Confidence!.Value);
                if (minConfidence < SmartConfidenceThreshold)
                {
                    research.Add(identityKey);
                }

                continue;
            }

            if (!isNone)
            {
                continue;
            }

            // A newly generated none rechecks only when the counterpart has a valid positive.
            var counterpartKey = identityKey == "ip" ? "character" : "ip";
            var counterpartType = library.TagLibrary.FindType(counterpartKey);
            if (counterpartType is null)
            {
                continue;
            }

            var hasCounterpartPositive = false;
            if (visualByType.TryGetValue(counterpartKey, out var counterpartEntries))
            {
                // The visual stage covered the counterpart: only this operation's visual result
                // counts (so two new none values never trigger a search, regardless of old tags).
                hasCounterpartPositive = counterpartEntries.Any(e =>
                    !string.Equals(e.ValueKey, counterpartType.NoneValue.Key, StringComparison.OrdinalIgnoreCase) &&
                    e.Confidence is { } c && double.IsFinite(c));
            }
            else
            {
                // Counterpart was outside the visual scope (for example a protected manual value).
                hasCounterpartPositive = HasActivePositive(library, imageId, counterpartType);
            }

            if (hasCounterpartPositive)
            {
                research.Add(identityKey);
            }
        }

        // Fill-missing and manual content overrides can leave content outside the visual request.
        bool IsGameCg()
        {
            if (visualByType.TryGetValue("content", out var content))
                return content.Any(t => t.ValueKey == "game_cg");

            return HasGameCgTag(library, imageId);
        }

        var sourceOptions = new List<(bool Enabled, string Key)>
        {
            (operation.SmartRecheckCoser, "coser"),
            (operation.SmartRecheckSourcePlatform, "source_platform"),
            (operation.SmartRecheckSourceUrl, "source_url"),
            (operation.SmartRecheckSourceUrl && IsGameCg(), "official_cg_url")
        };
        foreach (var (enabled, key) in sourceOptions)
        {
            if (!enabled)
            {
                continue;
            }

            var type = library.TagLibrary.FindType(key);
            if (type is null || !maxSet.Contains(key) || manualKeys.Contains((imageId, type.TypeId)))
            {
                continue;
            }

            // Only missing or expired fields; an existing valid AI value (including none) is filled.
            if (GetActiveTypeIds(library, imageId).Contains(type.TypeId))
            {
                continue;
            }

            research.Add(key);
        }

        return library.TagLibrary.Types
            .Where(t => research.Contains(t.Key))
            .OrderBy(t => t.DisplayOrder).ThenBy(t => t.TypeId)
            .Select(t => t.Key)
            .ToList();
    }

    private static bool HasActivePositive(LibraryService library, Guid imageId, TagTypeDefinition type)
    {
        if (type.IsOpen)
        {
            return library.OpenTagAssignments.Any(a =>
                a.ImageId == imageId && a.TypeId == type.TypeId && !a.IsNone &&
                !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, a));
        }

        foreach (var assignment in library.TagAssignments)
        {
            if (assignment.ImageId != imageId || assignment.TypeId != type.TypeId ||
                TagLibraryRules.IsAssignmentExpired(library.TagLibrary, assignment))
            {
                continue;
            }

            var value = type.FindValue(assignment.ValueId);
            if (value is { IsNone: false })
            {
                return true;
            }
        }

        return false;
    }

    public static IReadOnlyList<string> FilterFollowUpTargets(
        LibraryService library,
        Guid imageId,
        IReadOnlyList<string> originalTargets,
        IReadOnlyList<string> originalMaxTypes,
        bool isFollowUp)
    {
        if (originalTargets.Count == 0)
        {
            return Array.Empty<string>();
        }

        var maxSet = originalMaxTypes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var manualKeys = GetManualKeys(library);
        var activeTypes = isFollowUp ? GetActiveTypeIds(library, imageId) : new HashSet<int>();
        var result = new List<string>();
        foreach (var key in originalTargets)
        {
            var type = library.TagLibrary.FindType(key);
            if (type is null || !maxSet.Contains(key) || manualKeys.Contains((imageId, type.TypeId)))
            {
                continue;
            }

            if (isFollowUp)
            {
                // Source options are only for missing/expired fields. Identity rechecks may see
                // the visual values produced by the same operation, so they are not excluded here.
                if (IsSourceTypeKey(key) && activeTypes.Contains(type.TypeId))
                {
                    continue;
                }
            }

            result.Add(type.Key);
        }

        return result;
    }

    public static bool IsTypeStillRequestedForImage(
        LibraryService library,
        Guid imageId,
        string mode,
        string typeKey,
        HashSet<(Guid ImageId, int TypeId)> manualKeys)
    {
        var type = library.TagLibrary.FindType(typeKey);
        return type is not null && IsTypeEligible(type, mode) &&
               !manualKeys.Contains((imageId, type.TypeId));
    }

    public static string BuildUploadDescription(AiConnectionProfile profile)
    {
        if (!AiEndpoint.TryNormalizeBaseUrl(profile.BaseUrl, out var normalized, out _))
        {
            return "目标地址无效";
        }

        var host = Uri.TryCreate(normalized, UriKind.Absolute, out var uri) ? uri.Authority : normalized;
        var mode = AiProfileRules.ModeDisplayName(profile.Mode);
        return $"{mode} · 发送到 {host} · 模型 {profile.Model}";
    }
}
