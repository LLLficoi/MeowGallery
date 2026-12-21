using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed record AiTagWorkerOutcome(Guid RunId, bool Success, string? Error);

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
