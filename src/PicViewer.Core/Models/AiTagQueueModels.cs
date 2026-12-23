namespace PicViewer.Core.Models;

public static class AiTagRunStatuses
{
    public const string Queued = "queued";
    public const string Applied = "applied";
    public const string Failed = "failed";
    public const string Superseded = "superseded";
    public const string Cancelled = "cancelled";

    public static bool IsKnown(string? status) => status is Queued or Applied or Failed or Superseded or Cancelled;
}

public static class AiTagRunReasons
{
    public const string AutoImport = "auto-import";
    public const string SingleUpdate = "single-update";
    public const string BatchUpdate = "batch-update";
    public const string CliExport = "cli-export";

    public static bool IsKnown(string? reason) => reason is AutoImport or SingleUpdate or BatchUpdate or CliExport;
}

public sealed record AiTagRun(
    Guid RunId,
    string Reason,
    string Status,
    long CreatedUtcTicks,
    long? CompletedUtcTicks,
    int ImageCount,
    int AppliedCount,
    int SkippedManualCount,
    int UnknownCount,
    string? Error);

public sealed record AiTagEnqueueResult(
    AiTagRun? Run,
    IReadOnlyList<Guid> SupersededRunIds,
    IReadOnlyList<Guid> SkippedAllManualImageIds);

public sealed record AiTagPollResult(
    int QueuedCount,
    int AppliedThisPoll,
    int FailedThisPoll,
    int FailedTotal,
    int AppliedTotal,
    IReadOnlyList<Guid> AppliedRunIds)
{
    public IReadOnlyList<Guid> AppliedImageIds { get; init; } = Array.Empty<Guid>();
}

public sealed record AiTagQueueSummary(
    int QueuedCount,
    int AppliedCount,
    int FailedCount,
    int CancelledOrSupersededCount);
