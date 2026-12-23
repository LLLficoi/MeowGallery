namespace PicViewer.Core.Models;

public static class AiSetBatchStatuses
{
    public const string Pending = "pending";
    public const string Preparing = "preparing";
    public const string Ready = "ready";
    public const string Failed = "failed";
}

public static class AiSetGroupStatuses
{
    public const string Active = "active";
    public const string Shared = "shared";
    public const string Fallback = "fallback";
}

public sealed record AiSetBatchRecord(
    Guid BatchId,
    string Status,
    IReadOnlyList<Guid> ImageIds,
    string ScreenedJson,
    int ScreeningPages,
    int ComparisonPages,
    int FallbackCount,
    int ReuseCount,
    string? Error,
    long CreatedUtcTicks,
    long UpdatedUtcTicks)
{
    // v14 stored provisional hints here. New batches retain only non-sensitive request metrics.
    public int PreparationRetries
    {
        get
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(ScreenedJson);
                return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object &&
                       doc.RootElement.TryGetProperty("retries", out var value) &&
                       value.ValueKind == System.Text.Json.JsonValueKind.Number &&
                       value.TryGetInt32(out var count) ? Math.Max(0, count) : 0;
            }
            catch (System.Text.Json.JsonException) { return 0; }
        }
    }
}

public sealed record AiSetGroupRecord(
    Guid GroupId,
    Guid BatchId,
    string Kind,
    IReadOnlyList<Guid> Members,
    IReadOnlyList<string> Evidence,
    Guid? RepresentativeImageId,
    Guid? RepresentativeRunId,
    string Status,
    string RepresentativeResultJson,
    long CreatedUtcTicks,
    long UpdatedUtcTicks);

public sealed record AiSetPendingResearch(
    Guid RunId,
    Guid GroupId,
    Guid ImageId,
    Guid OperationId,
    IReadOnlyList<string> SharedTypes,
    bool Held,
    long CreatedUtcTicks,
    long UpdatedUtcTicks);

public sealed record AiSetReusedField(
    string TypeKey,
    string Value,
    bool IsNone,
    double Confidence);

public sealed record AiSetBatchBudget(
    int MaxScreeningPages = 8,
    int MaxComparisonPages = 12,
    int MaxReferenceAlbumsPerImage = 3,
    int MaxReferenceImagesPerAlbum = 2)
{
    public const int MaxImagesPerPage = 9;
    public const int ScreeningMaxDimension = 1024;
    public int MaxPreparationRequests => MaxScreeningPages + MaxComparisonPages;
}

public sealed record AiSetReuseCommit(
    Guid RunId,
    Guid OperationId,
    Guid BatchId,
    Guid GroupId,
    Guid ImageId,
    Guid SourceImageId,
    IReadOnlyList<string> RemainingScope,
    bool CompleteStage,
    IReadOnlyList<ImageTagAssignment> Assignments,
    IReadOnlyList<ImageOpenTagAssignment> OpenAssignments,
    IReadOnlyList<AiUnverifiedTag> UnverifiedMarks,
    IReadOnlyList<int> ClearUnverifiedTypeIds,
    IReadOnlyList<string> ReusedTypeKeys,
    long NowUtcTicks,
    IReadOnlyList<ImageTagAssignment>? AiSources = null,
    IReadOnlyList<ImageOpenTagAssignment>? OpenAiSources = null);

/// <summary>Validated result of one provisional numbered-thumbnail screening page.</summary>
public sealed record AiSetScreenedImage(
    string Kind,
    string? Work,
    bool Cosplay,
    double Confidence,
    int? SubjectCount = null);

public enum AiSetScreenKind
{
    Portrait,
    Illustration,
    GameScreenshot,
    GameCg,
    Comic,
    Other,
    Unknown
}

public static class AiSetScreenKinds
{
    public static bool TryParse(string? value, out AiSetScreenKind kind)
    {
        kind = AiSetScreenKind.Unknown;
        return value?.Trim().ToLowerInvariant() switch
        {
            "portrait" or "photo" or "cosplay" => Set(AiSetScreenKind.Portrait, out kind),
            "illustration" => Set(AiSetScreenKind.Illustration, out kind),
            "game_screenshot" or "screenshot" or "game" => Set(AiSetScreenKind.GameScreenshot, out kind),
            "game_cg" or "cg" => Set(AiSetScreenKind.GameCg, out kind),
            "comic" or "manga" => Set(AiSetScreenKind.Comic, out kind),
            "other" => Set(AiSetScreenKind.Other, out kind),
            "unknown" or "" or null => Set(AiSetScreenKind.Unknown, out kind),
            _ => false
        };
    }

    private static bool Set(AiSetScreenKind value, out AiSetScreenKind target)
    {
        target = value;
        return true;
    }

    public static string ToWire(AiSetScreenKind kind) => kind switch
    {
        AiSetScreenKind.Portrait => "portrait",
        AiSetScreenKind.Illustration => "illustration",
        AiSetScreenKind.GameScreenshot => "game_screenshot",
        AiSetScreenKind.GameCg => "game_cg",
        AiSetScreenKind.Comic => "comic",
        AiSetScreenKind.Other => "other",
        _ => "unknown"
    };

    public static string? ToAlbumKind(AiSetScreenKind kind) => kind switch
    {
        AiSetScreenKind.Portrait => AlbumEvidenceCodes.PortraitShoot,
        AiSetScreenKind.Illustration => AlbumEvidenceCodes.IllustrationVariant,
        AiSetScreenKind.GameScreenshot => AlbumEvidenceCodes.SameGame,
        AiSetScreenKind.GameCg => AlbumEvidenceCodes.OfficialCg,
        AiSetScreenKind.Comic => AlbumEvidenceCodes.SameComic,
        _ => null
    };

    public static AiSetScreenKind FromAlbumKind(string? kind) => kind switch
    {
        AlbumEvidenceCodes.PortraitShoot => AiSetScreenKind.Portrait,
        AlbumEvidenceCodes.IllustrationVariant => AiSetScreenKind.Illustration,
        AlbumEvidenceCodes.SameGame => AiSetScreenKind.GameScreenshot,
        AlbumEvidenceCodes.OfficialCg => AiSetScreenKind.GameCg,
        AlbumEvidenceCodes.SameComic => AiSetScreenKind.Comic,
        _ => AiSetScreenKind.Unknown
    };

    public static AiSetScreenKind FromContentKey(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "photo" => AiSetScreenKind.Portrait,
        "illustration" => AiSetScreenKind.Illustration,
        "game_screenshot" => AiSetScreenKind.GameScreenshot,
        "game_cg" => AiSetScreenKind.GameCg,
        "comic" => AiSetScreenKind.Comic,
        null or "" => AiSetScreenKind.Unknown,
        _ => AiSetScreenKind.Other
    };
}
