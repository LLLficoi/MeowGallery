using PicViewer.Core.Models;

namespace PicViewer.Core.Models;

public sealed record AlbumDiscoveryBudget(
    int MaxGroupPages = 64,
    int MaxVerificationRequests = 64,
    int MaxCoverSelectionRequests = 24,
    int MaxNeighborsPerImage = 12)
{
    public const int MaxImagesPerPage = 9;
    public const int MaxRateLimitRetriesPerRequest = 2;
    public const int ContactSheetMaxDimension = 1600;

    public AlbumDiscoveryBudget Normalize() => new(
        Math.Clamp(MaxGroupPages, 1, 512),
        Math.Clamp(MaxVerificationRequests, 0, 512),
        Math.Clamp(MaxCoverSelectionRequests, 0, 256),
        Math.Clamp(MaxNeighborsPerImage, 2, 32));

    public int TotalRequestBudget => MaxGroupPages + MaxVerificationRequests + MaxCoverSelectionRequests;
}

public sealed class AlbumDiscoveryRequest
{
    /// <summary>Null snapshots every indexed photo; otherwise the exact distinct selected IDs.</summary>
    public IReadOnlyList<Guid>? SelectedImageIds { get; init; }
    public string? ScanBatchId { get; init; }
    public AlbumDiscoveryBudget Budget { get; init; } = new();
}

public sealed record AlbumDiscoveryPagePreview(
    int PageNumber,
    int SlotCount,
    string Summary);

public sealed record AlbumDiscoveryProgress(
    string Phase,
    int Processed,
    int Total,
    int Readable,
    int Skipped,
    int Unmatched,
    int FailedPages,
    int CandidateGroups,
    int RequestsSent,
    int RequestBudget,
    bool IsIndeterminate);

public sealed record AlbumDiscoveryResult(
    string ScanBatchId,
    int ScopeCount,
    int ReadableCount,
    int SkippedCount,
    int UnmatchedCount,
    int FailedPages,
    int RequestsSent,
    int CreatedCandidates,
    int DuplicateGroupsSkipped,
    int OverlappingCandidates,
    IReadOnlyList<Guid> CandidateIds,
    bool Cancelled = false,
    string? Error = null);

public sealed record AlbumPageSlot(int Number, ImageRecord Record);

public sealed record AlbumGroupingPageRequest(
    string RequestId,
    IReadOnlyList<AlbumPageSlot> Slots,
    IReadOnlyList<string> RelativeCues,
    string? VerificationNote = null);

public sealed record AlbumGroupResult(
    int[] Members,
    int Cover,
    double Confidence,
    string[] Evidence);

public sealed record AlbumGroupingPageResult(
    string RequestId,
    IReadOnlyList<AlbumGroupResult> Groups);

public sealed record AlbumCoverPageRequest(
    string RequestId,
    IReadOnlyList<AlbumPageSlot> Slots,
    string? InstructionNote = null);

public sealed record AlbumCoverPageResult(
    string RequestId,
    int Cover,
    double Confidence,
    string[] Evidence);

public static class AlbumDiscoveryFormat
{
    public const string TaskGrouping = "album-grouping";
    public const string TaskVerify = "album-verify";
    public const string TaskCover = "album-cover";
    public const int SchemaVersion = 1;
    public const string RulesVersion = "album-rules-v3";
}
