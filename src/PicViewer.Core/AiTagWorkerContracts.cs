using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed record AiTagWorkerOutcome(
    Guid RunId,
    bool Success,
    string? Error,
    bool Paused = false)
{
    public bool PausedForAuthentication { get; init; }
    public bool PausedForMissingCredential { get; init; }
    public bool Delivered { get; init; }
    public bool Deferred { get; init; }
    public TimeSpan? RetryAfter { get; init; }
}

public sealed record AiRunPreparation(
    TaggingJobDocument? Job,
    bool Stopped,
    bool Failed,
    string? Error);

public sealed class AiSubmissionStoppedException : Exception
{
    public AiSubmissionStoppedException(string message) : base(message)
    {
    }
}

public sealed record AiOperationResult(bool Success, string? Error);

/// <summary>Worker placeholder for an unknown legacy engine waiting for explicit selection.</summary>
public sealed class UnavailableAiTaggingWorker : IAiTaggingWorker
{
    public UnavailableAiTaggingWorker(string status)
    {
        DisplayStatus = status;
    }

    public string DisplayStatus { get; }

    public Task<AiTagRun?> FindNextQueuedRunAsync(CancellationToken cancellationToken = default)
        => Task.FromResult<AiTagRun?>(null);

    public Task<AiTagWorkerOutcome> ProcessRunAsync(AiTagRun run, CancellationToken cancellationToken = default)
        => Task.FromResult(new AiTagWorkerOutcome(run.RunId, false, DisplayStatus, Paused: true));
}

/// <summary>
/// A local AI worker that consumes queued runs. The first implementation drives the installed
/// DSH CLI headlessly; a future API-key provider can implement the same contract.
/// </summary>
public interface IAiTaggingWorker
{
    string DisplayStatus { get; }
    Task<AiTagRun?> FindNextQueuedRunAsync(CancellationToken cancellationToken = default);
    Task<AiTagWorkerOutcome> ProcessRunAsync(AiTagRun run, CancellationToken cancellationToken = default);
}
