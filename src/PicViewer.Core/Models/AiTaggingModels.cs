namespace PicViewer.Core.Models;

public static class AiTaggingStrategies
{
    public const string Quick = "quick";
    public const string Smart = "smart";
    public const string Deep = "deep";

    public static bool IsKnown(string? value)
        => value is Quick or Smart or Deep;

    public static string Normalize(string? value)
    {
        var normalized = (value ?? string.Empty).Trim().ToLowerInvariant();
        return IsKnown(normalized) ? normalized : string.Empty;
    }

    public static string DisplayName(string? value) => value switch
    {
        Quick => "快速",
        Smart => "智能",
        Deep => "深度",
        _ => "未设置"
    };
}

public static class AiTagOperations
{
    public const string Update = "update";
    public const string FillMissing = "fill-missing";
    public const string VisualRefresh = "visual-refresh";
    public const string ResearchSources = "research-sources";

    public static bool IsKnown(string? value)
        => value is Update or FillMissing or VisualRefresh or ResearchSources;

    public static string DisplayName(string? value) => value switch
    {
        Update => "更新 AI 标签",
        FillMissing => "补全缺失标签",
        VisualRefresh => "重新识别画面",
        ResearchSources => "深度研究来源",
        _ => "AI 标签"
    };
}

public static class AiTagStages
{
    public const string Visual = "visual";
    public const string Research = "research";
}

public static class AiTagOperationStatuses
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string VisualAvailable = "visual-available";
    public const string ResearchPending = "research-pending";
    public const string Applied = "applied";
    public const string Failed = "failed";
    public const string ResearchFailed = "research-failed";
    public const string Cancelled = "cancelled";
    public const string Superseded = "superseded";

    public static bool IsKnown(string? value)
        => value is Queued or Running or VisualAvailable or ResearchPending or Applied or Failed or
            ResearchFailed or Cancelled or Superseded;

    public static bool IsTerminal(string? value)
        => value is Applied or Failed or ResearchFailed or Cancelled or Superseded;
}

public static class AiTagFailureCategories
{
    public const string Visual = "visual";
    public const string Research = "research";
    public const string Configuration = "configuration";
}

public sealed record AiTagOperation(
    Guid OperationId,
    Guid BatchId,
    Guid ImageId,
    string Reason,
    string Kind,
    string Strategy,
    string Status,
    IReadOnlyList<string> MaxTargetTypes,
    bool SmartRecheckCoser,
    bool SmartRecheckSourcePlatform,
    bool SmartRecheckSourceUrl,
    string? VisualProfileId,
    string? VisualDestination,
    string? ResearchProfileId,
    string? ResearchDestination,
    string? FailureStage,
    string? Error,
    long CreatedUtcTicks,
    long UpdatedUtcTicks,
    long? CompletedUtcTicks)
{
    /// <summary>Explicit opt-in for temporary set grouping inside a Smart batch.</summary>
    public bool SetAcceleration { get; init; }
}

public sealed record AiTagStageRecord(
    Guid RunId,
    Guid OperationId,
    Guid BatchId,
    Guid ImageId,
    string Stage,
    Guid? ParentRunId,
    int Attempt,
    string Reason,
    string ImageVersion,
    IReadOnlyList<string> OriginalScope,
    IReadOnlyList<string> RequestedScope,
    string Strategy,
    string OperationKind,
    string LibraryVersion,
    string DestinationProfileId,
    string DestinationAdapter,
    string DestinationEndpointHash,
    string DestinationModel,
    string PromptVersion,
    string EncoderVersion,
    bool IsFollowUp,
    long CreatedUtcTicks,
    long UpdatedUtcTicks,
    long? SentUtcTicks,
    long QueueMilliseconds,
    long EncodeMilliseconds,
    long HttpMilliseconds,
    long BackoffMilliseconds,
    long ValidationMilliseconds,
    long WritebackMilliseconds,
    int RetryCount,
    int HttpAttempts,
    string? ErrorCategory);

public sealed class AiTagStageRecordDraft
{
    public Guid RunId { get; set; }
    public Guid OperationId { get; set; }
    public Guid BatchId { get; set; }
    public Guid ImageId { get; set; }
    public string Stage { get; set; } = AiTagStages.Visual;
    public Guid? ParentRunId { get; set; }
    public int Attempt { get; set; }
    public string Reason { get; set; } = string.Empty;
    public string ImageVersion { get; set; } = string.Empty;
    public List<string> OriginalScope { get; set; } = new();
    public List<string> RequestedScope { get; set; } = new();
    public string Strategy { get; set; } = AiTaggingStrategies.Quick;
    public string OperationKind { get; set; } = AiTagOperations.Update;
    public string LibraryVersion { get; set; } = string.Empty;
    public string DestinationProfileId { get; set; } = string.Empty;
    public string DestinationAdapter { get; set; } = string.Empty;
    public string DestinationEndpointHash { get; set; } = string.Empty;
    public string DestinationModel { get; set; } = string.Empty;
    public string PromptVersion { get; set; } = string.Empty;
    public string EncoderVersion { get; set; } = string.Empty;
    public bool IsFollowUp { get; set; }
    public int RetryCount { get; set; }
    public int HttpAttempts { get; set; }
    public long CreatedUtcTicks { get; set; }
}

public sealed record AiTagResearchPlan(
    Guid OperationId,
    Guid? ParentRunId,
    Guid? ChildRunId,
    IReadOnlyList<string> TargetTypes,
    string Status,
    long CreatedUtcTicks,
    long UpdatedUtcTicks);

public static class AiTagResearchPlanStatuses
{
    public const string Pending = "pending";
    public const string Created = "created";
    public const string Completed = "completed";
    public const string NoResearch = "none";
    public const string Cancelled = "cancelled";
}

public sealed record AiTagStageMetrics(
    Guid RunId,
    string Stage,
    long QueueMilliseconds,
    long EncodeMilliseconds,
    long HttpMilliseconds,
    long BackoffMilliseconds,
    long ValidationMilliseconds,
    long WritebackMilliseconds,
    int RetryCount,
    int HttpAttempts);

public sealed record AiTagBatchSummary(
    int ImageCount,
    int QueuedCount,
    int RunningCount,
    int VisualAvailableCount,
    int ResearchPendingCount,
    int PausedCount,
    int FailedCount,
    int VisualFailedCount,
    int ResearchFailedCount,
    int CompletedCount,
    int VisualRequestCount,
    int ResearchRequestCount,
    int RetryCount,
    double? ImagesPerMinute,
    double? SuccessRate,
    TimeSpan? EstimatedRemaining,
    bool EstimateUnavailable,
    bool AllPaused,
    string EstimateNote,
    IReadOnlyDictionary<string, AiTagStageMetrics> StageDurations)
{
    public int SetScreeningRequestCount { get; init; }
    public int SetComparisonRequestCount { get; init; }
    public int SetReusedFieldCount { get; init; }
    public int SetFallbackCount { get; init; }
    public bool SetAccelerationEnabled { get; init; }
    public int CancelledOrSupersededCount { get; init; }
    public int ResolvedCount => CompletedCount + FailedCount + CancelledOrSupersededCount;
}

public sealed record AiTaggingStrategyDraft(
    string Strategy,
    string? VisualProfileId,
    string? ResearchProfileId,
    bool RecheckCoser,
    bool RecheckSourcePlatform,
    bool RecheckSourceUrl,
    int MaxConcurrency,
    string Disclosure,
    bool SetAcceleration = false);

public sealed record AiTagOperationRequest(
    IReadOnlyList<Guid> ImageIds,
    string Reason,
    string OperationKind,
    string? BatchId = null,
    bool? SetAcceleration = null);

public sealed record AiTagEnqueueFailure(string? Error);

public sealed record AiTagScopedEnqueueResult(
    Guid BatchId,
    IReadOnlyList<AiTagOperation> Operations,
    IReadOnlyList<Guid> SupersededOperationIds,
    IReadOnlyList<Guid> SupersededRunIds,
    IReadOnlyList<Guid> SkippedImageIds,
    string? Error)
{
    public bool Success => Error is null && Operations.Count > 0;
    public int OperationCount => Operations.Count;
}

public sealed record AiVisualCacheRecord(
    string CacheKey,
    string FileSha256,
    string ProfileId,
    string EndpointHash,
    string Adapter,
    string Model,
    string EncoderVersion,
    string PromptVersion,
    string LibraryVersion,
    string DefinitionDigest,
    IReadOnlyList<string> TargetScope,
    string PayloadJson,
    long CreatedUtcTicks);

public sealed record AiUnverifiedTag(
    Guid ImageId,
    int TypeId,
    string ValueKey,
    bool IsNone,
    double? Confidence,
    long MarkedUtcTicks);

public sealed record AiConnectionClaimPolicy(
    AiExecutionBinding Binding,
    int EffectiveLimit,
    DateTimeOffset? CooldownUntil,
    bool Paused,
    int GlobalLimit,
    int ResearchLimit,
    bool VisualRefreshOnly = false);

public sealed record AiClaimedStageRun(
    AiTagRun Run,
    AiTagStageRecord? Stage,
    AiTagOperation? Operation,
    AiExecutionBinding Binding);

public sealed record AiStageSubmission(
    TaggingJobDocument? Job,
    AiTagStageRecord? Stage,
    AiTagOperation? Operation,
    TaggingJobImage? Image,
    AiExecutionBinding? Binding,
    bool Stopped,
    string? Error);

public sealed record AiVisualCacheHit(
    bool Hit,
    string? DocumentJson,
    string? Reason);

public sealed record AiTagStageMetricsUpdate(
    long EncodeMilliseconds,
    long HttpMilliseconds,
    long BackoffMilliseconds,
    long ValidationMilliseconds,
    long WritebackMilliseconds,
    int RetryCount,
    int HttpAttempts,
    string? ErrorCategory);

public sealed record AiTagStageCommit(
    Guid RunId,
    Guid OperationId,
    Guid ImageId,
    bool MarkRunApplied,
    int AppliedCount,
    int SkippedManualCount,
    int UnknownCount,
    IReadOnlyList<ImageTagAssignment> Assignments,
    IReadOnlyList<ImageOpenTagAssignment> OpenAssignments,
    string NewOperationStatus,
    string? FailureStage,
    string? Error,
    AiTagResearchPlan? Plan,
    AiTagStageRecordDraft? ChildStage,
    string? ChildReason,
    string? ChildStageJson,
    long NowUtcTicks,
    AiVisualCacheRecord? CacheRecord,
    IReadOnlyList<AiUnverifiedTag> UnverifiedMarks,
    IReadOnlyList<int> ClearUnverifiedTypeIds,
    long WritebackMilliseconds,
    IReadOnlyList<ImageTagAssignment>? AiSources = null,
    IReadOnlyList<ImageOpenTagAssignment>? OpenAiSources = null,
    IReadOnlyList<SourceHistory>? SourceHistory = null);
