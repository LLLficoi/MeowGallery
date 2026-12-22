using PicViewer.Core.Models;

namespace PicViewer.Core;

public static class AiTagScope
{
    private static readonly HashSet<string> VisualOpenKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "ip", "character"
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
