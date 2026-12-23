using System.IO;
using PicViewer.Core.Models;

namespace PicViewer.Core;

internal sealed record AiSetPreparationWork(
    AiSetBatchRecord Batch,
    IReadOnlyList<AiTagOperation> Operations,
    IReadOnlyDictionary<Guid, AiTagStageRecord> Stages);

internal sealed record AiSetPreparedGroup(
    string Kind,
    IReadOnlyList<Guid> Members,
    IReadOnlyList<string> Evidence);

public sealed partial class AiTagQueueService
{
    private readonly HashSet<Guid> _setPrepClaims = new();

    public AiSetBatchRecord? LoadAiSetBatch(Guid batchId) => _library.Store.LoadAiSetBatch(batchId);

    public IReadOnlyList<AiSetGroupRecord> GetAiSetGroups(Guid batchId)
        => _library.Store.LoadAiSetGroups(batchId);

    public IReadOnlyList<AiSetPendingResearch> GetAiSetPending(Guid? groupId = null)
        => _library.Store.LoadAiSetPending(groupId);

    public int GetAiSetReuseCount(Guid batchId) => _library.Store.LoadAiSetReuseCount(batchId);

    internal async Task<AiSetPreparationWork?> TryClaimNextSetBatchAsync(
        AiConnectionClaimPolicy policy, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow.UtcTicks;
            lock (_claimSync)
            {
                if (_setPrepClaims.Count > 0 || _claims.Count >= policy.GlobalLimit ||
                    _claims.Values.Count(c => c.Binding == policy.Binding) >= policy.EffectiveLimit)
                    return null;
            }
            foreach (var batch in _library.Store.LoadPendingAiSetBatches())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (batch.Status != AiSetBatchStatuses.Pending)
                {
                    continue;
                }

                var operations = _library.Store.LoadAiTagOperations(batch.BatchId)
                    .Where(o => o.SetAcceleration && !AiTagOperationStatuses.IsTerminal(o.Status))
                    .ToList();
                var stages = _library.Store.LoadAiTagStageRecords(batchId: batch.BatchId, queuedOnly: true)
                    .Where(s => s.Stage == AiTagStages.Visual && !File.Exists(GetInboxPath(s.RunId)))
                    .ToDictionary(s => s.OperationId);
                operations.RemoveAll(o => !stages.ContainsKey(o.OperationId));
                if (operations.Count == 0)
                {
                    _library.Store.CompleteAiSetBatch(batch.BatchId, AiSetBatchStatuses.Ready,
                        batch.ScreenedJson, batch.ScreeningPages, batch.ComparisonPages,
                        "没有需要准备的套图任务。", Array.Empty<AiSetGroupRecord>(), now);
                    continue;
                }

                // Leave work bound to another destination queued without blocking other batches.
                if (operations.Any(o => !policy.Binding.Matches(stages[o.OperationId], o)))
                    continue;

                if (!_library.Store.TryClaimAiSetBatch(batch.BatchId, now))
                {
                    continue;
                }

                _setPrepClaims.Add(batch.BatchId);
                return new AiSetPreparationWork(batch with { Status = AiSetBatchStatuses.Preparing }, operations,
                    operations.ToDictionary(o => o.ImageId, o => stages[o.OperationId]));
            }

            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task ValidateSetPageAsync(AiSetPreparationWork work, AiExecutionBinding binding,
        IReadOnlyList<AlbumPageSlot> slots, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!_setPrepClaims.Contains(work.Batch.BatchId))
                throw new AiSubmissionStoppedException("套图准备任务已结束。");

            foreach (var slot in slots)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var id = slot.Record.ImageId;
                var stage = work.Stages[id];
                var operation = _library.Store.LoadAiTagOperations(operationId: stage.OperationId).SingleOrDefault();
                var current = _library.FindIndexedImage(id);
                if (operation is not { SetAcceleration: true } || AiTagOperationStatuses.IsTerminal(operation.Status) ||
                    !binding.Matches(stage, operation) || stage.LibraryVersion != _library.TagLibrary.Version ||
                    _library.Store.LoadAiTagRuns(id: stage.RunId).SingleOrDefault()?.Status != AiTagRunStatuses.Queued ||
                    File.Exists(GetInboxPath(stage.RunId)) || current is null ||
                    current.FilePath != slot.Record.FilePath || !AiImageVersion.Matches(current, stage.ImageVersion) ||
                    !AiImageVersion.MatchesDisk(current) || NarrowStageScope(stage).Count == 0)
                    throw new AiSubmissionStoppedException("套图准备范围已失效，停止发送。");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task ReleaseAiSetBatchClaimAsync(Guid batchId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_setPrepClaims.Remove(batchId))
                _library.Store.ReleaseAiSetBatchClaim(batchId, DateTimeOffset.UtcNow.UtcTicks);
        }
        finally
        {
            _gate.Release();
        }
    }

    internal async Task CompleteAiSetBatchAsync(
        Guid batchId,
        bool failed,
        string? error,
        IReadOnlyList<AiSetPreparedGroup> groups)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow.UtcTicks;
            var records = new List<AiSetGroupRecord>();
            try
            {
                if (!failed)
                {
                    foreach (var group in groups)
                    {
                        if (group.Members.Count < 2)
                        {
                            continue;
                        }

                        records.Add(new AiSetGroupRecord(
                            Guid.NewGuid(), batchId, group.Kind, group.Members.ToList(),
                            group.Evidence.ToList(), null, null, AiSetGroupStatuses.Active,
                            "{}", now, now));
                    }
                }

                var batch = _library.Store.LoadAiSetBatch(batchId)!;
                _library.Store.CompleteAiSetBatch(batchId,
                    failed ? AiSetBatchStatuses.Failed : AiSetBatchStatuses.Ready,
                    batch.ScreenedJson, batch.ScreeningPages, batch.ComparisonPages, error, records, now);
            }
            finally
            {
                _setPrepClaims.Remove(batchId);
            }

            NotifyWorkAvailable();
        }
        finally
        {
            _gate.Release();
        }
    }
}
