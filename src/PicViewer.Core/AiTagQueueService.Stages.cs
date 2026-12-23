using System.IO;
using System.Text;
using System.Text.Json;
using PicViewer.Core.Models;
using PicViewer.Core.Sqlite;
using PicViewer.Core.Storage;

namespace PicViewer.Core;

public sealed partial class AiTagQueueService
{
    private readonly object _claimSync = new();
    private readonly Dictionary<Guid, AiClaimedStageRun> _claims = new();

    private string? _lastScheduledStage;

    public Guid? GetDisplayBatchId() => _library.Store.GetDisplayAiBatchId();

    public IReadOnlyList<AiTagOperation> GetRetryableOperations()
        => _library.Store.LoadAiTagOperations(retryableOnly: true);

    public IReadOnlyList<AiTagOperation> GetOperations(Guid? batchId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _library.Store.LoadAiTagOperations(batchId);
    }

    public IReadOnlyList<AiTagStageRecord> GetStageRecords(Guid? operationId = null, Guid? batchId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _library.Store.LoadAiTagStageRecords(operationId, batchId);
    }

    public IReadOnlyList<AiTagResearchPlan> GetResearchPlans(Guid? operationId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _library.Store.LoadAiTagResearchPlans(operationId);
    }

    public IReadOnlyList<AiUnverifiedTag> GetUnverifiedTags(Guid? imageId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _library.Store.LoadAiUnverifiedTags(imageId);
    }

    public async Task<int> ClearVisualCacheAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _library.Store.ClearAiVisualCache();
            return 0;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AiTagScopedEnqueueResult> EnqueueScopedAsync(
        AppSettings settings,
        AiTagOperationRequest request,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var batchId = Guid.TryParse(request.BatchId, out var parsedBatchId) ? parsedBatchId : Guid.NewGuid();
        if (!AiTagRunReasons.IsKnown(request.Reason))
        {
            return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                Array.Empty<Guid>(), Array.Empty<Guid>(), Array.Empty<Guid>(), "未知的 AI 标签任务原因。");
        }

        if (!AiTagOperations.IsKnown(request.OperationKind))
        {
            return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                Array.Empty<Guid>(), Array.Empty<Guid>(), Array.Empty<Guid>(), "未知的 AI 标签操作。");
        }

        if (!string.Equals(settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
        {
            return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                Array.Empty<Guid>(), Array.Empty<Guid>(), Array.Empty<Guid>(), "当前 AI 引擎不是内置 API。");
        }

        AiTaggingStrategyRules.NormalizeSettings(settings);
        if (AiTaggingStrategyRules.ValidateSettings(settings) is { } validationError)
        {
            return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                Array.Empty<Guid>(), Array.Empty<Guid>(), Array.Empty<Guid>(), validationError);
        }

        var bindings = AiTaggingStrategyRules.ResolveBindings(settings);
        var strategy = bindings.Strategy;
        var explicitStage = request.OperationKind switch
        {
            AiTagOperations.VisualRefresh => AiTagStages.Visual,
            AiTagOperations.ResearchSources => AiTagStages.Research,
            _ => null
        };
        if (explicitStage == AiTagStages.Visual && bindings.Visual is null)
        {
            return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                Array.Empty<Guid>(), Array.Empty<Guid>(), Array.Empty<Guid>(),
                "缺少画面识别连接：请绑定有效的 chat-vision 视觉连接后再重新识别画面。");
        }

        if (explicitStage == AiTagStages.Research && bindings.Research is null)
        {
            return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                Array.Empty<Guid>(), Array.Empty<Guid>(), Array.Empty<Guid>(),
                strategy == AiTaggingStrategies.Quick
                    ? "当前“快速”策略只绑定画面识别连接，不能执行深度研究来源；请绑定研究连接并选择智能或深度策略。"
                    : "缺少联网研究连接：请绑定有效的 deepseek-research 研究连接后再深度研究来源。");
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var distinct = request.ImageIds.Distinct().ToList();
            var excluded = AiTagScope.GetExcludedTypes(_library, request.OperationKind, distinct.ToHashSet());
            var skipped = new List<Guid>();
            var plans = new List<(ImageRecord Record, AiTagOperationPlan Plan, string FirstStage,
                List<string> FirstScope, bool FirstIsFollowUp)>();

            var visualProfile = settings.GetVisualAiProfile();
            var researchProfile = settings.GetResearchAiProfile();
            var visualDestination = visualProfile is null
                ? null
                : AiTaggingStrategyRules.DestinationFingerprint(visualProfile);
            var researchDestination = researchProfile is null
                ? null
                : AiTaggingStrategyRules.DestinationFingerprint(researchProfile);

            foreach (var imageId in distinct)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (_library.FindIndexedImage(imageId) is not { } record)
                {
                    skipped.Add(imageId);
                    continue;
                }

                var plan = AiTagScope.BuildOperationPlan(_library, imageId, strategy, request.OperationKind,
                    out var planError, excluded);
                if (planError is not null)
                {
                    return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                        Array.Empty<Guid>(), Array.Empty<Guid>(), Array.Empty<Guid>(), planError);
                }

                var firstStage = plan.FirstStage;
                var firstScope = plan.FirstStageScope.ToList();
                var firstIsFollowUp = false;
                if (strategy == AiTaggingStrategies.Smart &&
                    request.OperationKind is AiTagOperations.Update or AiTagOperations.FillMissing &&
                    firstScope.Count == 0)
                {
                    var tempOperation = new AiTagOperation(
                        Guid.Empty, batchId, imageId, request.Reason, request.OperationKind, strategy,
                        AiTagOperationStatuses.Queued, plan.MaxTargetTypeKeys,
                        settings.AiSmartRecheckCoser, settings.AiSmartRecheckSourcePlatform,
                        settings.AiSmartRecheckSourceUrl,
                        visualProfile?.Id, visualDestination, researchProfile?.Id, researchDestination,
                        null, null, DateTimeOffset.UtcNow.UtcTicks, DateTimeOffset.UtcNow.UtcTicks, null);
                    var researchOnly = AiTagScope.DecideSmartResearchTypes(
                        _library, imageId, tempOperation, Array.Empty<string>(),
                        Array.Empty<TagSuggestion>());
                    if (researchOnly.Count == 0)
                    {
                        skipped.Add(imageId);
                        continue;
                    }

                    firstStage = AiTagStages.Research;
                    firstScope = researchOnly.ToList();
                    firstIsFollowUp = true;
                }

                if (firstScope.Count == 0)
                {
                    skipped.Add(imageId);
                    continue;
                }

                plans.Add((record, plan, firstStage, firstScope, firstIsFollowUp));
            }

            skipped = skipped.Distinct().ToList();
            if (plans.Count == 0)
            {
                return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                    Array.Empty<Guid>(), Array.Empty<Guid>(), skipped, null);
            }

            var now = DateTimeOffset.UtcNow.UtcTicks;
            var targetSet = plans.Select(p => p.Record.ImageId).ToHashSet();
            var accelerateSets = strategy == AiTaggingStrategies.Smart &&
                                 request.OperationKind is AiTagOperations.Update or AiTagOperations.FillMissing &&
                                 plans.Count(p => p.FirstStage == AiTagStages.Visual) >= 2 &&
                                 (request.SetAcceleration ?? settings.AiSmartSetAcceleration);
            if (accelerateSets)
            {
                _library.Store.CreateAiSetBatch(batchId, plans.Where(p => p.FirstStage == AiTagStages.Visual).Select(p => p.Record.ImageId).ToList(), now);
            }

            var (supersededOps, supersededRuns) = SupersedeOverlappingRunsLocked(targetSet, now);

            var created = new List<AiTagOperation>();
            foreach (var (record, plan, firstStage, firstScope, firstIsFollowUp) in plans)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var operationId = Guid.NewGuid();
                var runId = Guid.NewGuid();
                var operation = new AiTagOperation(
                    operationId,
                    batchId,
                    record.ImageId,
                    request.Reason,
                    request.OperationKind,
                    strategy,
                    AiTagOperationStatuses.Queued,
                    plan.MaxTargetTypeKeys,
                    settings.AiSmartRecheckCoser,
                    settings.AiSmartRecheckSourcePlatform,
                    settings.AiSmartRecheckSourceUrl,
                    visualProfile?.Id,
                    visualDestination,
                    researchProfile?.Id,
                    researchDestination,
                    null,
                    null,
                    now,
                    now,
                    null)
                {
                    SetAcceleration = accelerateSets && firstStage == AiTagStages.Visual
                };
                var binding = firstStage == AiTagStages.Visual ? bindings.Visual : bindings.Research;
                if (binding is null)
                {
                    return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                        Array.Empty<Guid>(), Array.Empty<Guid>(), skipped,
                        firstStage == AiTagStages.Visual
                            ? "缺少画面识别连接，无法创建任务。"
                            : "缺少联网研究连接，无法创建任务。");
                }

                var stage = new AiTagStageRecordDraft
                {
                    RunId = runId,
                    OperationId = operationId,
                    BatchId = batchId,
                    ImageId = record.ImageId,
                    Stage = firstStage,
                    ParentRunId = null,
                    Attempt = 0,
                    Reason = request.Reason,
                    ImageVersion = AiImageVersion.FromRecord(record),
                    OriginalScope = plan.MaxTargetTypeKeys.ToList(),
                    RequestedScope = firstScope,
                    Strategy = strategy,
                    OperationKind = request.OperationKind,
                    LibraryVersion = _library.TagLibrary.Version,
                    DestinationProfileId = binding.ProfileId ?? string.Empty,
                    DestinationAdapter = binding.Adapter,
                    DestinationEndpointHash = binding.EndpointHash,
                    DestinationModel = binding.Model,
                    PromptVersion = binding.PromptVersion,
                    EncoderVersion = firstStage == AiTagStages.Visual
                        ? AiImageEncoder.VisualEncodingVersion
                        : AiImageEncoder.ResearchEncodingVersion,
                    IsFollowUp = firstIsFollowUp,
                    CreatedUtcTicks = now
                };
                try
                {
                    _library.Store.CreateAiTagOperationWithStage(operation, stage);
                    EnsureDirectories();
                    var jobJson = SerializeStageJob(operation, stage);
                    await WriteAtomicAsync(GetOutboxPath(runId), jobJson, cancellationToken).ConfigureAwait(false);
                    created.Add(operation);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _library.Store.UpdateAiTagRunStatus(runId, AiTagRunStatuses.Failed,
                        error: "无法写入 AI 任务文件。", completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                    _library.Store.UpdateAiTagOperationStatus(operationId, AiTagOperationStatuses.Failed,
                        firstStage, "无法写入 AI 任务文件。", DateTimeOffset.UtcNow.UtcTicks);
                }
            }

            NotifyWorkAvailable();
            return new AiTagScopedEnqueueResult(batchId, created, supersededOps, supersededRuns, skipped, null);
        }
        finally
        {
            _gate.Release();
        }
    }

    private string SerializeStageJob(AiTagOperation operation, AiTagStageRecordDraft stage)
    {
        var sb = new StringBuilder();
        var job = TaggingJobCodec.CreateJob(_library, DateTimeOffset.Now, new[] { stage.ImageId },
            stage.RunId.ToString("N"), stage.Reason);
        var scopeSet = stage.RequestedScope.ToHashSet(StringComparer.OrdinalIgnoreCase);
        job.Types = job.Types.Where(t => scopeSet.Contains(t.Key)).ToList();
        job.Execution = new TaggingJobExecution
        {
            Engine = AiEngines.BuiltinApi,
            ProfileId = stage.DestinationProfileId,
            Adapter = stage.DestinationAdapter,
            EndpointHash = stage.DestinationEndpointHash,
            Model = stage.DestinationModel,
            Mode = stage.Stage == AiTagStages.Visual ? AiTagModes.Visual : AiTagModes.Research,
            PromptVersion = stage.PromptVersion,
            TargetTypeKeys = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [stage.ImageId.ToString("N")] = stage.RequestedScope.ToList()
            }
        };
        sb.Append(JsonSerializer.Serialize(job, TaggingJobCodec.JsonOptions));
        return sb.ToString();
    }

    private string SerializeStageJob(AiTagOperation operation, AiTagStageRecord stage)
    {
        var draft = new AiTagStageRecordDraft
        {
            RunId = stage.RunId,
            OperationId = stage.OperationId,
            BatchId = stage.BatchId,
            ImageId = stage.ImageId,
            Stage = stage.Stage,
            ParentRunId = stage.ParentRunId,
            Attempt = stage.Attempt,
            Reason = stage.Reason,
            ImageVersion = stage.ImageVersion,
            OriginalScope = stage.OriginalScope.ToList(),
            RequestedScope = stage.RequestedScope.ToList(),
            Strategy = stage.Strategy,
            OperationKind = stage.OperationKind,
            LibraryVersion = stage.LibraryVersion,
            DestinationProfileId = stage.DestinationProfileId,
            DestinationAdapter = stage.DestinationAdapter,
            DestinationEndpointHash = stage.DestinationEndpointHash,
            DestinationModel = stage.DestinationModel,
            PromptVersion = stage.PromptVersion,
            EncoderVersion = stage.EncoderVersion,
            IsFollowUp = stage.IsFollowUp,
            CreatedUtcTicks = stage.CreatedUtcTicks
        };
        return SerializeStageJob(operation, draft);
    }

    public async Task<int> ReconcilePendingStagesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            EnsureDirectories();
            _library.Store.ReleaseOrphanedSetWaiters();
            var materialized = 0;
            var queuedRuns = _library.Store.LoadAiTagRuns(queuedOnly: true).ToList();
            foreach (var run in queuedRuns)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stage = _library.Store.LoadAiTagStageRecord(run.RunId);
                if (stage is null)
                {
                    continue;
                }

                var operation = _library.Store.LoadAiTagOperations(operationId: stage.OperationId).SingleOrDefault();
                if (operation is null || operation.Status is AiTagOperationStatuses.Cancelled
                        or AiTagOperationStatuses.Superseded or AiTagOperationStatuses.Applied
                        or AiTagOperationStatuses.Failed or AiTagOperationStatuses.ResearchFailed)
                {
                    _library.Store.UpdateAiTagRunStatus(run.RunId, AiTagRunStatuses.Cancelled,
                        error: "AI 标签操作已结束或失效，未发送任务。",
                        completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                    ArchiveRunFiles(run.RunId, SupersededDirectory);
                    continue;
                }

                var plan = _library.Store.LoadAiTagResearchPlans(stage.OperationId).FirstOrDefault();
                if (plan is not null && plan.ChildRunId == run.RunId &&
                    plan.Status == AiTagResearchPlanStatuses.Cancelled)
                {
                    _library.Store.UpdateAiTagRunStatus(run.RunId, AiTagRunStatuses.Cancelled,
                        error: "研究计划已取消，不重建任务文件。",
                        completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                    ArchiveRunFiles(run.RunId, SupersededDirectory);
                    continue;
                }

                if (_library.Store.IsAiSetResearchHeld(run.RunId))
                    continue;

                if (File.Exists(GetInboxPath(run.RunId)))
                {
                    // Existing inbox result wins; do not publish another outbox file.
                    continue;
                }

                if (File.Exists(GetOutboxPath(run.RunId)))
                {
                    if (plan is not null && plan.Status == AiTagResearchPlanStatuses.Pending)
                    {
                        _library.Store.UpdateAiTagResearchPlanStatus(plan.OperationId,
                            AiTagResearchPlanStatuses.Created, DateTimeOffset.UtcNow.UtcTicks);
                    }

                    continue;
                }

                if (!string.Equals(stage.LibraryVersion, _library.TagLibrary.Version, StringComparison.Ordinal))
                {
                    await FailStageForInvalidStateLockedAsync(stage, "标签库已更新，旧任务已取消；请重新提交。",
                        AiTagOperationStatuses.Cancelled, CancellationToken.None).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    var json = SerializeStageJob(operation, stage);
                    await WriteAtomicAsync(GetOutboxPath(run.RunId), json, cancellationToken).ConfigureAwait(false);
                    if (plan is not null && plan.Status == AiTagResearchPlanStatuses.Pending)
                    {
                        _library.Store.UpdateAiTagResearchPlanStatus(plan.OperationId,
                            AiTagResearchPlanStatuses.Created, DateTimeOffset.UtcNow.UtcTicks);
                    }

                    materialized++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Keep queued for a later reconciliation attempt.
                }
            }

            // Archive orphaned outbox files whose ledger run is no longer queued (for example
            // after an image was deleted). A cancelled run or plan can never publish again.
            var queuedIds = queuedRuns.Select(r => r.RunId).ToHashSet();
            var allRuns = _library.Store.LoadAiTagRuns().ToDictionary(r => r.RunId);
            foreach (var file in Directory.EnumerateFiles(OutboxDirectory, "*.json"))
            {
                if (!Guid.TryParse(Path.GetFileNameWithoutExtension(file), out var fileRunId) ||
                    queuedIds.Contains(fileRunId))
                {
                    continue;
                }

                var destinationRoot = allRuns.TryGetValue(fileRunId, out var run) &&
                                      run.Status == AiTagRunStatuses.Failed
                    ? FailedDirectory
                    : SupersededDirectory;
                TryMoveFile(file, Path.Combine(destinationRoot, fileRunId.ToString("N"), "job.json"));
            }

            return materialized;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task MaterializeChildOutboxLockedAsync(AiTagOperation operation, AiTagResearchPlan? plan)
    {
        if (plan?.ChildRunId is not { } childRunId ||
            plan.Status is not (AiTagResearchPlanStatuses.Pending or AiTagResearchPlanStatuses.Created))
        {
            return;
        }

        if (_library.Store.IsAiSetResearchHeld(childRunId))
        {
            return;
        }

        var childRun = _library.Store.LoadAiTagRuns(id: childRunId).SingleOrDefault();
        if (childRun is null || childRun.Status != AiTagRunStatuses.Queued)
        {
            return;
        }

        var stage = _library.Store.LoadAiTagStageRecord(childRunId);
        if (stage is null)
        {
            return;
        }

        if (File.Exists(GetInboxPath(childRunId)))
        {
            return;
        }

        if (File.Exists(GetOutboxPath(childRunId)))
        {
            if (plan.Status == AiTagResearchPlanStatuses.Pending)
            {
                _library.Store.UpdateAiTagResearchPlanStatus(plan.OperationId,
                    AiTagResearchPlanStatuses.Created, DateTimeOffset.UtcNow.UtcTicks);
            }

            return;
        }

        if (operation.Status is AiTagOperationStatuses.Cancelled or AiTagOperationStatuses.Superseded)
        {
            return;
        }

        try
        {
            EnsureDirectories();
            var json = SerializeStageJob(operation, stage);
            await WriteAtomicAsync(GetOutboxPath(childRunId), json, CancellationToken.None).ConfigureAwait(false);
            _library.Store.UpdateAiTagResearchPlanStatus(plan.OperationId,
                AiTagResearchPlanStatuses.Created, DateTimeOffset.UtcNow.UtcTicks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    public async Task<AiClaimedStageRun?> ClaimNextStageAsync(
        IReadOnlyList<AiConnectionClaimPolicy> policies,
        bool requireBound,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow;
            var queuedRuns = _library.Store.LoadAiTagRuns(queuedOnly: true).ToList();
            if (queuedRuns.Count == 0)
            {
                return null;
            }

            var allStageRecords = _library.Store.LoadAiTagStageRecords(queuedOnly: true);
            var stageByRun = allStageRecords.ToDictionary(s => s.RunId);
            var heldSetResearchRuns = _library.Store.LoadHeldAiSetResearchRuns();
            if (heldSetResearchRuns.Count > 0 && _library.Store.ReleaseOrphanedSetWaiters())
                heldSetResearchRuns = _library.Store.LoadHeldAiSetResearchRuns();
            var preparingSetBatches = _library.Store.LoadPendingAiSetBatches()
                .Select(b => b.BatchId).ToHashSet();
            Dictionary<Guid, AiTagOperation>? operationByOperationId = null;
            var pendingVisual = queuedRuns.Any(r =>
                stageByRun.TryGetValue(r.RunId, out var s) && s.Stage == AiTagStages.Visual && !preparingSetBatches.Contains(s.BatchId) &&
                !File.Exists(GetInboxPath(r.RunId)) &&
                policies.Any(p => !p.Paused && (p.CooldownUntil is null || p.CooldownUntil <= now) &&
                    (!p.VisualRefreshOnly || s.OperationKind == AiTagOperations.VisualRefresh) &&
                    FindOperation(s) is { } op && p.Binding.Matches(s, op)));

            AiTagOperation? FindOperation(AiTagStageRecord stage)
            {
                operationByOperationId ??= _library.Store.LoadAiTagOperations(queuedOnly: true)
                    .ToDictionary(o => o.OperationId);
                return operationByOperationId.GetValueOrDefault(stage.OperationId);
            }

            var pendingResearch = queuedRuns.Any(r =>
                stageByRun.TryGetValue(r.RunId, out var s) && s.Stage == AiTagStages.Research &&
                !File.Exists(GetInboxPath(r.RunId)));
            string? preferredStage = null;
            if (pendingVisual && pendingResearch)
            {
                lock (_claimSync)
                {
                    preferredStage = _lastScheduledStage == AiTagStages.Visual
                        ? AiTagStages.Research
                        : AiTagStages.Visual;
                }
            }
            else if (pendingVisual)
            {
                preferredStage = AiTagStages.Visual;
            }
            else if (pendingResearch)
            {
                preferredStage = AiTagStages.Research;
            }

            // The comparison model orders each group with the clearest member first.
            // Prefer that visual stage within its own batch, without waiting for it to succeed.
            var acceleratedVisuals = Enumerable.Range(0, queuedRuns.Count)
                .Where(i => stageByRun.TryGetValue(queuedRuns[i].RunId, out var s) &&
                    s.Stage == AiTagStages.Visual && !preparingSetBatches.Contains(s.BatchId) &&
                    FindOperation(s)?.SetAcceleration == true)
                .GroupBy(i => stageByRun[queuedRuns[i].RunId].BatchId);
            foreach (var batch in acceleratedVisuals)
            {
                var preferred = _library.Store.LoadAiSetGroups(batch.Key)
                    .Where(g => g.Status == AiSetGroupStatuses.Active && g.RepresentativeImageId is null)
                    .Select(g => g.Members.FirstOrDefault()).ToHashSet();
                if (preferred.Count == 0) continue;
                var ordered = batch.Select(i => queuedRuns[i])
                    .OrderByDescending(r => preferred.Contains(stageByRun[r.RunId].ImageId)).ToArray();
                var next = 0;
                foreach (var index in batch) queuedRuns[index] = ordered[next++];
            }

            if (preferredStage is not null)
            {
                // Round-robin between waiting visual/research stages; the first free slot
                // prefers visual when both are waiting. Legacy jobs keep their original order.
                queuedRuns = queuedRuns
                    .OrderBy(r => stageByRun.TryGetValue(r.RunId, out var s) && s.Stage != preferredStage ? 1 : 0)
                    .ToList();
            }

            int ActiveCount()
            {
                lock (_claimSync)
                {
                    return _claims.Count;
                }
            }

            int ActiveResearchCount()
            {
                lock (_claimSync)
                {
                    return _claims.Values.Count(c => c.Stage?.Stage == AiTagStages.Research);
                }
            }

            int ActiveForBinding(string key)
            {
                lock (_claimSync)
                {
                    return _claims.Values.Count(c => string.Equals(c.Binding.EndpointHash + "|" + c.Binding.ProfileId,
                        key, StringComparison.OrdinalIgnoreCase));
                }
            }

            bool IsClaimed(Guid runId)
            {
                lock (_claimSync)
                {
                    return _claims.ContainsKey(runId);
                }
            }

            var globalLimit = policies.Count == 0 ? AiTaggingStrategyRules.DefaultMaxConcurrency : Math.Clamp(policies[0].GlobalLimit <= 0 ? AiTaggingStrategyRules.DefaultMaxConcurrency : policies[0].GlobalLimit, 1, 8);
            var researchLimit = policies.Count == 0 ? 2 : Math.Clamp(policies[0].ResearchLimit <= 0 ? 2 : policies[0].ResearchLimit, 1, globalLimit);
            // Reserve capacity while visual work is eligible, then let research fill idle slots.
            if (pendingVisual) researchLimit = Math.Min(2, researchLimit);
            if (ActiveCount() + _setPrepClaims.Count >= globalLimit)
            {
                return null;
            }

            foreach (var run in queuedRuns)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (File.Exists(GetInboxPath(run.RunId)) || IsClaimed(run.RunId))
                {
                    continue;
                }

                if (!stageByRun.TryGetValue(run.RunId, out var stage))
                {
                    // Legacy single-stage bridge run (kept for compatibility).
                    var legacyBinding = policies
                        .Where(p => !p.VisualRefreshOnly && !p.Paused && (p.CooldownUntil is null || p.CooldownUntil <= now))
                        .Select(p => p.Binding)
                        .FirstOrDefault(binding => TryLegacyMatchLocked(run.RunId, binding, requireBound, out _));
                    if (legacyBinding is null && !requireBound &&
                        TryLegacyMatchLocked(run.RunId, null, false, out var unboundJob) && unboundJob?.Execution is null)
                    {
                        // Unbound legacy jobs are only returned by old direct callers; new host requires binding.
                        continue;
                    }

                    if (legacyBinding is null)
                    {
                        continue;
                    }

                    var policy = policies.First(p => ReferenceEquals(p.Binding, legacyBinding) ||
                        p.Binding == legacyBinding);
                    var bindingKey = legacyBinding.EndpointHash + "|" + legacyBinding.ProfileId;
                    if (ActiveForBinding(bindingKey) >= Math.Max(1, policy.EffectiveLimit))
                    {
                        continue;
                    }

                    TryReadJobLocked(run.RunId, out var legacyJob, out _, out _);
                    if (legacyJob is null)
                    {
                        FailCorruptRunLocked(run.RunId, "AI 标签任务文件缺失或损坏。");
                        continue;
                    }

                    var claimedLegacy = new AiClaimedStageRun(run, null, null, legacyBinding);
                    lock (_claimSync)
                    {
                        _claims[run.RunId] = claimedLegacy;
                        _lastScheduledStage = AiTagStages.Visual;
                    }

                    return claimedLegacy;
                }

                if (FindOperation(stage) is not { } operation)
                {
                    FailStageForInvalidStateLockedAsync(stage, "AI 标签操作不存在。",
                        AiTagOperationStatuses.Cancelled, CancellationToken.None).GetAwaiter().GetResult();
                    continue;
                }

                if (operation.Status is AiTagOperationStatuses.Cancelled or AiTagOperationStatuses.Superseded
                        or AiTagOperationStatuses.Applied or AiTagOperationStatuses.Failed
                        or AiTagOperationStatuses.ResearchFailed)
                {
                    _library.Store.UpdateAiTagRunStatus(run.RunId, AiTagRunStatuses.Cancelled,
                        error: "AI 标签操作已结束或失效，未发送任务。",
                        completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                    ArchiveRunFiles(run.RunId, SupersededDirectory);
                    continue;
                }

                // Accelerated Smart stages wait until batch preparation (screening/comparison)
                // finishes or falls back; held shared-research members do not occupy a slot.
                if (operation.SetAcceleration && preparingSetBatches.Contains(operation.BatchId))
                {
                    continue;
                }

                if (stage.Stage == AiTagStages.Research && heldSetResearchRuns.Contains(run.RunId))
                {
                    continue;
                }

                var policyForStage = policies.FirstOrDefault(p => p.Binding.Matches(stage, operation));
                if (policyForStage is null || policyForStage.Paused ||
                    (policyForStage.VisualRefreshOnly && stage.OperationKind != AiTagOperations.VisualRefresh) ||
                    (policyForStage.CooldownUntil is { } cooldown && cooldown > now))
                {
                    continue;
                }

                if (stage.Stage == AiTagStages.Research && ActiveResearchCount() >= researchLimit)
                {
                    continue;
                }

                var stageKey = policyForStage.Binding.EndpointHash + "|" + policyForStage.Binding.ProfileId;
                if (ActiveForBinding(stageKey) + (stage.Stage == AiTagStages.Visual ? _setPrepClaims.Count : 0)
                    >= Math.Max(1, policyForStage.EffectiveLimit))
                {
                    continue;
                }

                if (!string.Equals(stage.LibraryVersion, _library.TagLibrary.Version, StringComparison.Ordinal))
                {
                    FailStageForInvalidStateLockedAsync(stage, "标签库已更新，旧任务已取消；请重新提交。",
                        AiTagOperationStatuses.Cancelled, CancellationToken.None).GetAwaiter().GetResult();
                    continue;
                }

                var record = _library.FindIndexedImage(stage.ImageId);
                if (record is null || !AiImageVersion.Matches(record, stage.ImageVersion) ||
                    !AiImageVersion.MatchesDisk(record))
                {
                    FailStageForInvalidStateLockedAsync(stage, "图片已变化或不在图库中，旧任务已取消。",
                        AiTagOperationStatuses.Failed, CancellationToken.None).GetAwaiter().GetResult();
                    continue;
                }

                if (File.Exists(GetInboxPath(run.RunId)))
                {
                    continue;
                }

                if (!File.Exists(GetOutboxPath(run.RunId)))
                {
                    try
                    {
                        EnsureDirectories();
                        var json = SerializeStageJob(operation, stage);
                        WriteAtomicAsync(GetOutboxPath(run.RunId), json, CancellationToken.None).GetAwaiter().GetResult();
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        continue;
                    }
                }

                if (!TryReadJobLocked(run.RunId, out var job, out var jobError, out _) || job is null)
                {
                    FailStageForInvalidStateLockedAsync(stage, jobError ?? "AI 标签任务文件缺失或损坏。",
                        AiTagOperationStatuses.Failed, CancellationToken.None).GetAwaiter().GetResult();
                    continue;
                }

                _library.Store.UpdateAiTagOperationStatus(operation.OperationId,
                    AiTagOperationStatuses.Running, null, null, DateTimeOffset.UtcNow.UtcTicks);
                var claimed = new AiClaimedStageRun(run, stage, operation, policyForStage.Binding);
                lock (_claimSync)
                {
                    _claims[run.RunId] = claimed;
                    _lastScheduledStage = stage.Stage;
                }

                return claimed;
            }

            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private bool TryLegacyMatchLocked(Guid runId, AiExecutionBinding? binding, bool requireBound,
        out TaggingJobDocument? job)
    {
        job = null;
        if (File.Exists(GetInboxPath(runId)))
        {
            return false;
        }

        if (!TryReadJobLocked(runId, out job, out var jobError, out _))
        {
            FailCorruptRunLocked(runId, jobError ?? "任务文件缺失或损坏。");
            return false;
        }

        if (job!.Execution is null)
        {
            return !requireBound && binding is null;
        }

        return binding is not null && job.Execution.Matches(binding);
    }

    public void ReleaseClaim(Guid runId)
    {
        lock (_claimSync)
        {
            _claims.Remove(runId);
        }
    }

    public async Task<AiStageSubmission> PrepareStageForSubmissionAsync(
        Guid runId,
        AiExecutionBinding binding,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var run = _library.Store.LoadAiTagRuns(id: runId).SingleOrDefault();
            if (run is null || run.Status != AiTagRunStatuses.Queued || File.Exists(GetInboxPath(runId)))
            {
                return new AiStageSubmission(null, null, null, null, binding, true, "任务已被取消或取代，AI 结果未提交。");
            }

            var stage = _library.Store.LoadAiTagStageRecord(runId);
            if (stage is null)
            {
                return new AiStageSubmission(null, null, null, null, binding, true, "AI 标签阶段记录不存在。");
            }

            var operation = _library.Store.LoadAiTagOperations(operationId: stage.OperationId).SingleOrDefault();
            if (operation is null || operation.Status is AiTagOperationStatuses.Cancelled
                    or AiTagOperationStatuses.Superseded or AiTagOperationStatuses.Applied
                    or AiTagOperationStatuses.Failed or AiTagOperationStatuses.ResearchFailed)
            {
                await FailStageForInvalidStateLockedAsync(stage, "任务已取消或失效，未发送 AI 请求。",
                    AiTagOperationStatuses.Cancelled, cancellationToken).ConfigureAwait(false);
                return new AiStageSubmission(null, stage, operation, null, binding, true,
                    "任务已被取消或取代，未发送或继续发送 AI 请求。");
            }

            if (!binding.Matches(stage, operation))
            {
                return new AiStageSubmission(null, stage, operation, null, binding, true,
                    "任务目标与当前连接不匹配，任务保留等待。");
            }

            if (!string.Equals(stage.LibraryVersion, _library.TagLibrary.Version, StringComparison.Ordinal))
            {
                await FailStageForInvalidStateLockedAsync(stage, "标签库已更新，旧任务已取消；请重新提交。",
                    AiTagOperationStatuses.Cancelled, cancellationToken).ConfigureAwait(false);
                return new AiStageSubmission(null, stage, operation, null, binding, true,
                    "标签库已更新，旧任务已取消；请重新提交。");
            }

            var record = _library.Images.FirstOrDefault(i => i.ImageId == stage.ImageId);
            if (record is null || !AiImageVersion.Matches(record, stage.ImageVersion) || !AiImageVersion.MatchesDisk(record))
            {
                await FailStageForInvalidStateLockedAsync(stage, "图片已变化或不在图库中，未发送 AI 请求。",
                    AiTagOperationStatuses.Failed, cancellationToken).ConfigureAwait(false);
                return new AiStageSubmission(null, stage, operation, null, binding, true,
                    "图片已变化或不在图库中，未发送 AI 请求。");
            }

            var narrowed = NarrowStageScope(stage);
            if (narrowed.Count == 0)
            {
                var terminalStatus = stage.Stage == AiTagStages.Research
                    ? AiTagOperationStatuses.Applied
                    : AiTagOperationStatuses.Superseded;
                const string reason = "目标类型已全部变为人工 Override 或已有有效值，未发送 AI 请求。";
                _library.Store.UpdateAiTagRunStatus(runId, AiTagRunStatuses.Superseded,
                    error: reason, completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                _library.Store.UpdateAiTagOperationStatus(operation.OperationId, terminalStatus,
                    null, reason, DateTimeOffset.UtcNow.UtcTicks);
                ArchiveRunFiles(runId, SupersededDirectory, reason);
                return new AiStageSubmission(null, stage, operation, null, binding, true, reason);
            }

            if (!narrowed.SequenceEqual(stage.RequestedScope, StringComparer.OrdinalIgnoreCase))
            {
                stage = stage with { RequestedScope = narrowed };
                _library.Store.UpdateAiTagStageSubmission(runId, narrowed, stage.Attempt,
                    stage.RetryCount, stage.HttpAttempts, null, 0, DateTimeOffset.UtcNow.UtcTicks);
            }

            var jobJson = SerializeStageJob(operation, stage);
            await WriteAtomicAsync(GetOutboxPath(runId), jobJson, cancellationToken).ConfigureAwait(false);
            var job = JsonSerializer.Deserialize<TaggingJobDocument>(jobJson, TaggingJobCodec.JsonOptions)!;
            var image = job.Images.FirstOrDefault();
            if (image is null)
            {
                return new AiStageSubmission(null, stage, operation, null, binding, true, "任务图片缺失。");
            }

            return new AiStageSubmission(job, stage, operation, image, binding, false, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new AiStageSubmission(null, null, null, null, binding, true, "AI 标签任务文件读写失败。");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateStageSubmissionAsync(
        Guid runId,
        int attempt,
        int retryCount,
        int httpAttempts,
        long? sentUtcTicks,
        long? queueMilliseconds,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stage = _library.Store.LoadAiTagStageRecord(runId);
            if (stage is null)
            {
                return;
            }

            _library.Store.UpdateAiTagStageSubmission(runId, stage.RequestedScope, attempt, retryCount,
                httpAttempts, sentUtcTicks, queueMilliseconds ?? stage.QueueMilliseconds,
                DateTimeOffset.UtcNow.UtcTicks);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateStageMetricsAsync(
        Guid runId,
        AiTagStageMetricsUpdate metrics,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _library.Store.UpdateAiTagStageMetrics(runId, metrics.EncodeMilliseconds, metrics.HttpMilliseconds,
                metrics.BackoffMilliseconds, metrics.ValidationMilliseconds, metrics.WritebackMilliseconds,
                metrics.RetryCount, metrics.HttpAttempts, metrics.ErrorCategory, DateTimeOffset.UtcNow.UtcTicks);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AiVisualCacheHit> TryBuildVisualCacheHitAsync(
        Guid runId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stage = _library.Store.LoadAiTagStageRecord(runId);
            if (stage is null || stage.Stage != AiTagStages.Visual ||
                stage.OperationKind is AiTagOperations.VisualRefresh)
            {
                return new AiVisualCacheHit(false, null, "不适用复用。");
            }

            if (stage.Reason != AiTagRunReasons.AutoImport &&
                stage.OperationKind != AiTagOperations.FillMissing)
            {
                return new AiVisualCacheHit(false, null, "仅自动导入和补全可复用。");
            }

            if (!string.Equals(stage.LibraryVersion, _library.TagLibrary.Version, StringComparison.Ordinal))
            {
                return new AiVisualCacheHit(false, null, "标签库版本不一致。");
            }

            var record = _library.Images.FirstOrDefault(i => i.ImageId == stage.ImageId);
            if (record is null || !AiImageVersion.Matches(record, stage.ImageVersion) ||
                !AiImageVersion.MatchesDisk(record) || !File.Exists(record.FilePath))
            {
                return new AiVisualCacheHit(false, null, "图片已变化。");
            }

            string fileHash;
            try
            {
                fileHash = await AiVisualReuse.ComputeFileSha256Async(record.FilePath, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new AiVisualCacheHit(false, null, "无法读取图片内容。");
            }

            var current = _library.Images.FirstOrDefault(i => i.ImageId == stage.ImageId);
            if (!AiImageVersion.Matches(current, stage.ImageVersion) || !AiImageVersion.MatchesDisk(current))
            {
                return new AiVisualCacheHit(false, null, "读取期间图片已变化。");
            }

            var binding = new AiExecutionBinding(
                AiEngines.BuiltinApi, stage.DestinationProfileId, stage.DestinationAdapter,
                stage.DestinationEndpointHash, stage.DestinationModel, AiTagModes.Visual,
                stage.PromptVersion, ApplyBuiltinScope: true);
            var scope = stage.RequestedScope.ToList();
            var key = AiVisualReuse.ComputeKey(
                fileHash, binding, stage.EncoderVersion, stage.PromptVersion, _library.TagLibrary.Version,
                TagLibraryRules.ComputeDefinitionDigest(_library.TagLibrary), scope);
            try
            {
                var cached = _library.Store.LoadAiVisualCache(key);
                if (cached is null)
                {
                    return new AiVisualCacheHit(false, null, "无匹配缓存。");
                }

                if (!string.Equals(cached.FileSha256, fileHash, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(cached.ProfileId, stage.DestinationProfileId, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(cached.EndpointHash, stage.DestinationEndpointHash, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(cached.Adapter, stage.DestinationAdapter, StringComparison.OrdinalIgnoreCase) ||
                    !string.Equals(cached.Model, stage.DestinationModel, StringComparison.Ordinal) ||
                    !string.Equals(cached.EncoderVersion, stage.EncoderVersion, StringComparison.Ordinal) ||
                    !string.Equals(cached.PromptVersion, stage.PromptVersion, StringComparison.Ordinal) ||
                    !string.Equals(cached.LibraryVersion, _library.TagLibrary.Version, StringComparison.Ordinal) ||
                    !string.Equals(cached.DefinitionDigest,
                        TagLibraryRules.ComputeDefinitionDigest(_library.TagLibrary), StringComparison.Ordinal))
                {
                    return new AiVisualCacheHit(false, null, "缓存元数据不匹配。");
                }

                var doc = AiVisualReuse.TryBuildCachedResult(cached, runId, stage.ImageId.ToString("N"),
                    _library.TagLibrary.Version, scope, _library.TagLibrary, out var error);
                if (doc is null)
                {
                    return new AiVisualCacheHit(false, null, error ?? "缓存损坏。");
                }

                return new AiVisualCacheHit(true,
                    JsonSerializer.Serialize(doc, TaggingJobCodec.JsonOptions), null);
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException)
            {
                return new AiVisualCacheHit(false, null, "缓存损坏，按未命中处理。");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task EnsureStageActiveForSubmissionAsync(
        Guid runId,
        AiExecutionBinding binding,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var run = _library.Store.LoadAiTagRuns(id: runId).SingleOrDefault();
            if (run is null || run.Status != AiTagRunStatuses.Queued)
            {
                throw new AiSubmissionStoppedException("任务已被取消或取代，未发送或继续发送 AI 请求。");
            }

            var stage = _library.Store.LoadAiTagStageRecord(runId);
            if (stage is null)
            {
                throw new AiSubmissionStoppedException("AI 标签阶段记录不存在，未发送请求。");
            }

            var operation = _library.Store.LoadAiTagOperations(operationId: stage.OperationId).SingleOrDefault();
            if (operation is null || operation.Status is AiTagOperationStatuses.Cancelled
                    or AiTagOperationStatuses.Superseded or AiTagOperationStatuses.Applied
                    or AiTagOperationStatuses.Failed or AiTagOperationStatuses.ResearchFailed)
            {
                throw new AiSubmissionStoppedException("AI 标签操作已取消或失效，未发送请求。");
            }

            if (!binding.Matches(stage, operation))
            {
                throw new AiSubmissionStoppedException("任务目标与当前连接不匹配，未发送请求。");
            }

            if (!string.Equals(stage.LibraryVersion, _library.TagLibrary.Version, StringComparison.Ordinal))
            {
                await FailStageForInvalidStateLockedAsync(stage, "标签库已更新，旧任务已取消；请重新提交。",
                    AiTagOperationStatuses.Cancelled, cancellationToken).ConfigureAwait(false);
                throw new AiSubmissionStoppedException("标签库已更新，旧任务已取消；请重新提交。");
            }

            var record = _library.Images.FirstOrDefault(i => i.ImageId == stage.ImageId);
            if (record is null || !AiImageVersion.Matches(record, stage.ImageVersion) || !AiImageVersion.MatchesDisk(record))
            {
                await FailStageForInvalidStateLockedAsync(stage, "图片已变化或不在图库中，未发送 AI 请求。",
                    AiTagOperationStatuses.Failed, cancellationToken).ConfigureAwait(false);
                throw new AiSubmissionStoppedException("图片已变化或不在图库中，未发送 AI 请求。");
            }

            var narrowed = NarrowStageScope(stage);
            if (narrowed.Count == 0)
            {
                var terminalStatus = stage.Stage == AiTagStages.Research
                    ? AiTagOperationStatuses.Applied
                    : AiTagOperationStatuses.Superseded;
                const string reason = "目标类型已全部变为人工 Override 或已有有效值，未发送 AI 请求。";
                _library.Store.UpdateAiTagRunStatus(runId, AiTagRunStatuses.Superseded,
                    error: reason, completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                _library.Store.UpdateAiTagOperationStatus(operation.OperationId, terminalStatus,
                    null, reason, DateTimeOffset.UtcNow.UtcTicks);
                ArchiveRunFiles(runId, SupersededDirectory, reason);
                throw new AiSubmissionStoppedException(reason);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<string> NarrowStageScope(AiTagStageRecord stage)
    {
        var scoped = AiTagScope.FilterFollowUpTargets(
            _library, stage.ImageId, stage.RequestedScope, stage.OriginalScope, stage.IsFollowUp).ToList();
        var fillSemantics = stage.OperationKind == AiTagOperations.FillMissing ||
                            stage.Reason == AiTagRunReasons.AutoImport;
        if (fillSemantics && stage.ParentRunId is null && scoped.Count > 0)
        {
            var activeAi = AiTagScope.GetActiveAiTypeIds(_library, stage.ImageId);
            scoped = scoped.Where(key =>
            {
                var type = _library.TagLibrary.FindType(key);
                return type is not null && !activeAi.Contains(type.TypeId);
            }).ToList();
        }

        return scoped;
    }

    public async Task MarkStageFailedAsync(
        Guid runId,
        string error,
        string? errorCategory,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var stage = _library.Store.LoadAiTagStageRecord(runId);
            if (stage is null)
            {
                return;
            }

            await _library.FailAiTagStageAsync(stage, error, errorCategory, 0, cancellationToken)
                .ConfigureAwait(false);
            ArchiveRunFiles(runId, FailedDirectory, error);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ReleaseStageToWaitingAsync(Guid runId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var run = _library.Store.LoadAiTagRuns(id: runId).SingleOrDefault();
            if (run is null || run.Status != AiTagRunStatuses.Queued)
            {
                return;
            }

            var stage = _library.Store.LoadAiTagStageRecord(runId);
            if (stage is null)
            {
                return;
            }

            var operation = _library.Store.LoadAiTagOperations(operationId: stage.OperationId).SingleOrDefault();
            if (operation is null || AiTagOperationStatuses.IsTerminal(operation.Status))
            {
                return;
            }

            var waitingStatus = stage.Stage == AiTagStages.Research && stage.IsFollowUp &&
                                stage.ParentRunId is not null
                ? AiTagOperationStatuses.ResearchPending
                : AiTagOperationStatuses.Queued;
            _library.Store.UpdateAiTagOperationStatus(operation.OperationId, waitingStatus, null, null,
                DateTimeOffset.UtcNow.UtcTicks);
        }
        finally
        {
            _gate.Release();
        }
    }

    public AiTagStageRecord? GetStageRecord(Guid runId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _library.Store.LoadAiTagStageRecord(runId);
    }

    public AiTagOperation? GetOperation(Guid operationId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return _library.Store.LoadAiTagOperations(operationId: operationId).SingleOrDefault();
    }

    private async Task FailStageForInvalidStateLockedAsync(
        AiTagStageRecord stage,
        string error,
        string operationStatus,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow.UtcTicks;
        try
        {
            if (operationStatus == AiTagOperationStatuses.Cancelled)
            {
                _library.Store.UpdateAiTagRunStatus(stage.RunId, AiTagRunStatuses.Cancelled,
                    error: error, completedUtcTicks: now);
                _library.Store.UpdateAiTagOperationStatus(stage.OperationId, operationStatus,
                    stage.Stage, error, now);
                var plan = _library.Store.LoadAiTagResearchPlans(stage.OperationId).FirstOrDefault();
                if (plan is not null)
                {
                    _library.Store.UpdateAiTagResearchPlanStatus(plan.OperationId,
                        AiTagResearchPlanStatuses.Cancelled, now);
                }

                ArchiveRunFiles(stage.RunId, SupersededDirectory, error);
                return;
            }

            await _library.FailAiTagStageAsync(stage, error, "stale", 0, cancellationToken)
                .ConfigureAwait(false);
            ArchiveRunFiles(stage.RunId, FailedDirectory, error);
        }
        catch (Exception)
        {
        }
    }

    public async Task<AiTagScopedEnqueueResult> RetryFailedStageAsync(
        Guid operationId,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var batchId = Guid.NewGuid();
            // Recheck while holding the same gate as enqueue, even for direct callers.
            var operation = _library.Store.LoadAiTagOperations(operationId: operationId, retryableOnly: true)
                .SingleOrDefault();
            if (operation is null)
            {
                return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                    Array.Empty<Guid>(), Array.Empty<Guid>(), Array.Empty<Guid>(), "只能重试该图片最近一次失败的操作。");
            }

            var failureStage = operation.FailureStage ?? (operation.Status == AiTagOperationStatuses.ResearchFailed
                ? AiTagStages.Research
                : AiTagStages.Visual);
            var stages = _library.Store.LoadAiTagStageRecords(operation.OperationId);
            var previous = stages.Where(s => s.Stage == failureStage)
                .OrderByDescending(s => s.CreatedUtcTicks).FirstOrDefault();
            if (previous is null)
            {
                return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                    Array.Empty<Guid>(), Array.Empty<Guid>(), Array.Empty<Guid>(), "找不到可重试的失败阶段。");
            }

            if (!string.Equals(previous.LibraryVersion, _library.TagLibrary.Version, StringComparison.Ordinal))
            {
                return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                    Array.Empty<Guid>(), Array.Empty<Guid>(), new[] { operation.ImageId },
                    "标签库已变化，请重新提交操作。");
            }

            var record = _library.Images.FirstOrDefault(i => i.ImageId == operation.ImageId);
            if (record is null || !AiImageVersion.Matches(record, previous.ImageVersion) ||
                !AiImageVersion.MatchesDisk(record))
            {
                return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                    Array.Empty<Guid>(), Array.Empty<Guid>(), new[] { operation.ImageId },
                    "图片已变化或不在图库中，无法重试失败阶段。");
            }

            var targets = previous.RequestedScope.ToList();
            var manualKeys = AiTagScope.GetManualKeys(_library);
            var activeAi = failureStage == AiTagStages.Visual &&
                           (operation.Kind == AiTagOperations.FillMissing ||
                            operation.Reason == AiTagRunReasons.AutoImport)
                ? AiTagScope.GetActiveAiTypeIds(_library, operation.ImageId)
                : new HashSet<int>();
            var filtered = new List<string>();
            foreach (var key in targets)
            {
                var type = _library.TagLibrary.FindType(key);
                if (type is null || manualKeys.Contains((operation.ImageId, type.TypeId)))
                {
                    continue;
                }

                if (activeAi.Contains(type.TypeId))
                {
                    continue;
                }

                var keepMissingSemantics = operation.Kind == AiTagOperations.FillMissing ||
                                            operation.Reason == AiTagRunReasons.AutoImport ||
                                            (operation.Strategy == AiTaggingStrategies.Smart &&
                                             operation.Kind == AiTagOperations.Update);
                if (failureStage == AiTagStages.Research && keepMissingSemantics &&
                    AiTagScope.IsSourceTypeKey(key) &&
                    AiTagScope.GetActiveTypeIds(_library, operation.ImageId).Contains(type.TypeId))
                {
                    continue;
                }

                filtered.Add(type.Key);
            }

            if (filtered.Count == 0)
            {
                var terminal = failureStage == AiTagStages.Research
                    ? AiTagOperationStatuses.Applied
                    : AiTagOperationStatuses.Superseded;
                var message = failureStage == AiTagStages.Research
                    ? "失败的研究目标已无需补查，画面结果保留。"
                    : "目标类型已全部变为人工 Override 或已有有效值，未发送 AI 请求。";
                _library.Store.UpdateAiTagOperationStatus(operation.OperationId, terminal, null, message,
                    DateTimeOffset.UtcNow.UtcTicks);
                return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                    Array.Empty<Guid>(), Array.Empty<Guid>(), new[] { operation.ImageId }, null);
            }

            var binding = failureStage == AiTagStages.Visual
                ? AiExecutionBindingForDestination(operation.VisualProfileId, operation.VisualDestination,
                    AiTagModes.Visual, AiTaggingStrategies.Quick)
                : AiExecutionBindingForDestination(operation.ResearchProfileId, operation.ResearchDestination,
                    AiTagModes.Research, operation.Strategy);
            if (binding is null)
            {
                return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                    Array.Empty<Guid>(), Array.Empty<Guid>(), new[] { operation.ImageId },
                    "失败阶段缺少有效的目标连接，未创建重试。");
            }

            var runId = Guid.NewGuid();
            var now = DateTimeOffset.UtcNow.UtcTicks;
            var parentRunId = failureStage == AiTagStages.Research
                ? stages.Where(s => s.Stage == AiTagStages.Visual)
                    .OrderByDescending(s => s.CreatedUtcTicks).Select(s => (Guid?)s.RunId).FirstOrDefault()
                : null;
            var draft = new AiTagStageRecordDraft
            {
                RunId = runId,
                OperationId = operation.OperationId,
                BatchId = operation.BatchId,
                ImageId = operation.ImageId,
                Stage = failureStage,
                ParentRunId = parentRunId,
                Attempt = 0,
                Reason = operation.Reason,
                ImageVersion = previous.ImageVersion,
                OriginalScope = operation.MaxTargetTypes.ToList(),
                RequestedScope = filtered,
                Strategy = operation.Strategy,
                OperationKind = operation.Kind,
                LibraryVersion = _library.TagLibrary.Version,
                DestinationProfileId = binding.ProfileId ?? string.Empty,
                DestinationAdapter = binding.Adapter,
                DestinationEndpointHash = binding.EndpointHash,
                DestinationModel = binding.Model,
                PromptVersion = binding.PromptVersion,
                EncoderVersion = failureStage == AiTagStages.Visual
                    ? AiImageEncoder.VisualEncodingVersion
                    : AiImageEncoder.ResearchEncodingVersion,
                IsFollowUp = failureStage == AiTagStages.Research && previous.IsFollowUp,
                CreatedUtcTicks = now
            };
            var newOperationStatus = failureStage == AiTagStages.Research &&
                                     operation.Strategy == AiTaggingStrategies.Smart &&
                                     operation.Kind is AiTagOperations.Update or AiTagOperations.FillMissing
                ? AiTagOperationStatuses.ResearchPending
                : AiTagOperationStatuses.Queued;
            _library.Store.CreateAiTagStageForExistingOperation(operation.OperationId, newOperationStatus,
                draft, now);
            try
            {
                EnsureDirectories();
                var updatedOperation = operation with
                {
                    Status = newOperationStatus,
                    FailureStage = null,
                    Error = null,
                    CompletedUtcTicks = null,
                    UpdatedUtcTicks = now
                };
                await WriteAtomicAsync(GetOutboxPath(runId), SerializeStageJob(updatedOperation, draft),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _library.Store.UpdateAiTagRunStatus(runId, AiTagRunStatuses.Failed,
                    error: "无法写入 AI 任务文件。", completedUtcTicks: DateTimeOffset.UtcNow.UtcTicks);
                _library.Store.UpdateAiTagOperationStatus(operation.OperationId, AiTagOperationStatuses.Failed,
                    failureStage, "无法写入 AI 任务文件。", DateTimeOffset.UtcNow.UtcTicks);
                return new AiTagScopedEnqueueResult(batchId, Array.Empty<AiTagOperation>(),
                    Array.Empty<Guid>(), Array.Empty<Guid>(), new[] { operation.ImageId },
                    "无法写入重试任务文件。");
            }

            NotifyWorkAvailable();
            var refreshed = _library.Store.LoadAiTagOperations(operationId: operation.OperationId).SingleOrDefault();
            return new AiTagScopedEnqueueResult(operation.BatchId,
                refreshed is null ? Array.Empty<AiTagOperation>() : new[] { refreshed },
                Array.Empty<Guid>(), Array.Empty<Guid>(), Array.Empty<Guid>(), null);
        }
        finally
        {
            _gate.Release();
        }
    }

    private static AiExecutionBinding? AiExecutionBindingForDestination(
        string? profileId, string? destination, string mode, string strategy)
    {
        if (string.IsNullOrWhiteSpace(profileId) || string.IsNullOrWhiteSpace(destination))
        {
            return null;
        }

        var parts = destination.Split('|');
        if (parts.Length < 4)
        {
            return null;
        }

        return new AiExecutionBinding(AiEngines.BuiltinApi, profileId, parts[2], parts[1],
            string.Join("|", parts.Skip(3)), mode, AiProfileRules.PromptVersion, ApplyBuiltinScope: true);
    }

    public AiTagBatchSummary GetBatchSummary(
        Guid? batchId = null,
        int pausedCount = 0,
        bool allPaused = false,
        DateTimeOffset? now = null,
        int concurrency = 4,
        IReadOnlySet<string>? pausedProfiles = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var asOf = now ?? DateTimeOffset.UtcNow;
        var operations = _library.Store.LoadAiTagOperations(batchId);
        var stages = _library.Store.LoadAiTagStageRecords(batchId: batchId);
        var runs = _library.Store.LoadAiTagRuns(batchId: batchId).ToDictionary(r => r.RunId);

        bool StageApplied(Guid runId)
            => runs.TryGetValue(runId, out var run) && run.Status == AiTagRunStatuses.Applied;

        var visualAvailableOps = stages.Where(s => s.Stage == AiTagStages.Visual && StageApplied(s.RunId))
            .Select(s => s.OperationId).ToHashSet();
        var queued = operations.Count(o => o.Status == AiTagOperationStatuses.Queued);
        var running = operations.Count(o => o.Status == AiTagOperationStatuses.Running);
        var researchPending = operations.Count(o => o.Status == AiTagOperationStatuses.ResearchPending);
        if (pausedProfiles is not null)
        {
            var waiting = stages.Where(s => runs.TryGetValue(s.RunId, out var r) &&
                                            r.Status == AiTagRunStatuses.Queued).ToList();
            pausedCount = waiting.Count(s => pausedProfiles.Contains(s.DestinationProfileId));
            allPaused = waiting.Count > 0 && pausedCount == waiting.Count;
        }
        var completed = operations.Count(o => o.Status == AiTagOperationStatuses.Applied);
        var failed = operations.Count(o => o.Status is AiTagOperationStatuses.Failed
            or AiTagOperationStatuses.ResearchFailed);
        var cancelledOrSuperseded = operations.Count(o => o.Status is AiTagOperationStatuses.Cancelled
            or AiTagOperationStatuses.Superseded);
        var visualFailed = operations.Count(o => o.Status == AiTagOperationStatuses.Failed);
        var researchFailed = operations.Count(o => o.Status == AiTagOperationStatuses.ResearchFailed);
        var visualRequestCount = 0;
        var researchRequestCount = 0;
        var retryCount = 0;
        var stageMetricSamples = new Dictionary<string, List<AiTagStageRecord>>(StringComparer.OrdinalIgnoreCase)
        {
            [AiTagStages.Visual] = new(),
            [AiTagStages.Research] = new()
        };
        foreach (var stage in stages)
        {
            retryCount += stage.RetryCount;
            var requests = stage.HttpAttempts > 0
                ? stage.HttpAttempts
                : (stage.SentUtcTicks.HasValue ? 1 : 0);
            if (stage.Stage == AiTagStages.Visual)
            {
                visualRequestCount += requests;
            }
            else
            {
                researchRequestCount += requests;
            }

            if (runs.TryGetValue(stage.RunId, out var run) &&
                run.Status is AiTagRunStatuses.Applied or AiTagRunStatuses.Failed &&
                stage.SentUtcTicks.HasValue)
            {
                stageMetricSamples.TryGetValue(stage.Stage, out var list);
                list?.Add(stage);
            }
        }

        var durations = new Dictionary<string, AiTagStageMetrics>(StringComparer.OrdinalIgnoreCase);
        foreach (var (stageName, samples) in stageMetricSamples)
        {
            if (samples.Count == 0)
            {
                durations[stageName] = new AiTagStageMetrics(Guid.Empty, stageName, 0, 0, 0, 0, 0, 0, 0, 0);
                continue;
            }

            durations[stageName] = new AiTagStageMetrics(
                Guid.Empty,
                stageName,
                (long)samples.Average(s => s.QueueMilliseconds),
                (long)samples.Average(s => s.EncodeMilliseconds),
                (long)samples.Average(s => s.HttpMilliseconds),
                (long)samples.Average(s => s.BackoffMilliseconds),
                (long)samples.Average(s => s.ValidationMilliseconds),
                (long)samples.Average(s => s.WritebackMilliseconds),
                samples.Sum(s => s.RetryCount),
                samples.Sum(s => s.HttpAttempts));
        }

        double? throughput = null;
        if (completed > 0 && operations.Count > 0)
        {
            var earliest = operations.Min(o => o.CreatedUtcTicks);
            var latest = operations.Where(o => o.CompletedUtcTicks.HasValue)
                .Select(o => o.CompletedUtcTicks!.Value).DefaultIfEmpty(asOf.UtcTicks).Max();
            var span = TimeSpan.FromTicks(Math.Max(0, latest - earliest));
            if (span.TotalMinutes > 0)
            {
                throughput = completed / span.TotalMinutes;
            }
            else if (span == TimeSpan.Zero)
            {
                throughput = null;
            }
        }

        double? successRate = completed + failed > 0
            ? (double)completed / (completed + failed)
            : null;

        var remainingVisual = stages.Count(s =>
            s.Stage == AiTagStages.Visual &&
            runs.TryGetValue(s.RunId, out var r) && r.Status == AiTagRunStatuses.Queued);
        var remainingResearch = stages.Count(s =>
            s.Stage == AiTagStages.Research &&
            runs.TryGetValue(s.RunId, out var r) && r.Status == AiTagRunStatuses.Queued);
        var estimateUnavailable = false;
        TimeSpan? estimate = null;
        if (operations.Count == 0)
        {
            estimateUnavailable = true;
        }
        else if (allPaused)
        {
            estimateUnavailable = true;
        }
        else if (remainingVisual == 0 && remainingResearch == 0)
        {
            estimate = TimeSpan.Zero;
        }
        else
        {
            var visualAvg = AverageStageDuration(stageMetricSamples[AiTagStages.Visual], runs);
            var researchAvg = AverageStageDuration(stageMetricSamples[AiTagStages.Research], runs);
            if ((remainingVisual > 0 && visualAvg is null) ||
                (remainingResearch > 0 && researchAvg is null))
            {
                estimateUnavailable = true;
            }
            else
            {
                var visualParallel = Math.Max(1, Math.Clamp(concurrency <= 0 ? AiTaggingStrategyRules.DefaultMaxConcurrency : concurrency, 1, 8));
                var researchParallel = remainingVisual > 0 ? Math.Min(2, visualParallel) : visualParallel;
                var visualSeconds = remainingVisual > 0
                    ? visualAvg!.Value.TotalSeconds * remainingVisual / visualParallel
                    : 0;
                var researchSeconds = remainingResearch > 0
                    ? researchAvg!.Value.TotalSeconds * remainingResearch / researchParallel
                    : 0;
                estimate = TimeSpan.FromSeconds(Math.Max(visualSeconds, researchSeconds));
            }
        }

        var setBatch = batchId.HasValue ? _library.Store.LoadAiSetBatch(batchId.Value) : null;
        return new AiTagBatchSummary(
            operations.Count,
            queued,
            running,
            visualAvailableOps.Count,
            researchPending,
            pausedCount,
            failed,
            visualFailed,
            researchFailed,
            completed,
            visualRequestCount,
            researchRequestCount,
            retryCount + (setBatch?.PreparationRetries ?? 0),
            throughput,
            successRate,
            estimate,
            estimateUnavailable,
            allPaused,
            "仅含已确定任务；不包含未勾选或被人工保护的字段。",
            durations)
        {
            SetAccelerationEnabled = setBatch is not null,
            SetScreeningRequestCount = setBatch?.ScreeningPages ?? 0,
            SetComparisonRequestCount = setBatch?.ComparisonPages ?? 0,
            SetReusedFieldCount = setBatch?.ReuseCount ?? 0,
            SetFallbackCount = setBatch?.FallbackCount ?? 0,
            CancelledOrSupersededCount = cancelledOrSuperseded
        };
    }

    private static TimeSpan? AverageStageDuration(
        List<AiTagStageRecord> samples,
        Dictionary<Guid, AiTagRun> runs)
    {
        var durations = samples
            .Where(s => s.SentUtcTicks.HasValue)
            .Select(s => s.QueueMilliseconds + s.EncodeMilliseconds + s.HttpMilliseconds +
                         s.BackoffMilliseconds + s.ValidationMilliseconds + s.WritebackMilliseconds)
            .Where(ms => ms > 0)
            .ToList();
        if (durations.Count == 0)
        {
            return null;
        }

        return TimeSpan.FromMilliseconds(durations.Average());
    }

    public async Task<AiTagStageApplyOutcome?> ApplyStageInboxLockedAsync(
        AiTagStageRecord stage,
        TaggingResultDocument document,
        CancellationToken cancellationToken)
    {
        var allowed = stage.RequestedScope.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (allowed.Count == 0)
        {
            throw new InvalidDataException("阶段请求范围为空，无法校验结果。");
        }

        var strict = AiResultValidator.ValidateStrict(
            document, _library.TagLibrary, stage.RunId.ToString("N"), stage.LibraryVersion,
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [stage.ImageId.ToString("N")] = stage.RequestedScope.ToList()
            });
        if (strict.Errors.Count > 0)
        {
            throw new InvalidDataException(
                "内置 API 阶段结果未通过范围/格式校验（InvalidResult）：" + string.Join("；", strict.Errors.Take(4)));
        }

        if (strict.Suggestions.Count == 0)
        {
            throw new InvalidDataException("内置 API 结果为空（InvalidResult），未应用任何标签。");
        }

        var writebackWatch = System.Diagnostics.Stopwatch.StartNew();
        var reviewed = SourceAttribution.ReviewInbox(document, _library.TagLibrary, strict.Suggestions);
        var outcome = await _library.ApplyAiTagStageResultAsync(stage, reviewed.Tags, cancellationToken,
                reviewed.Pending)
            .ConfigureAwait(false);
        writebackWatch.Stop();
        _library.Store.UpdateAiTagStageWriteback(stage.RunId, writebackWatch.ElapsedMilliseconds,
            DateTimeOffset.UtcNow.UtcTicks);
        if (outcome is not null)
        {
            if (outcome.Plan is not null && stage.Stage == AiTagStages.Research &&
                _library.Store.LoadAiTagOperations(operationId: stage.OperationId).SingleOrDefault() is { SetAcceleration: true })
            {
                await _library.ProcessAiSetReuseAfterResearchAsync(stage, outcome.AppliedSuggestions, cancellationToken)
                    .ConfigureAwait(false);
                NotifyWorkAvailable();
            }

            if (outcome.Plan?.ChildRunId is { } childRunId && outcome.Plan is not null)
            {
                if (_library.Store.IsAiSetResearchHeld(childRunId))
                {
                    // A representative result may already be available (for example a later
                    // member finishes visual after the representative completed).
                    await _library.ProcessAiSetReuseForPendingMemberAsync(stage.BatchId, stage.ImageId, childRunId,
                        cancellationToken).ConfigureAwait(false);
                    if (!_library.Store.IsAiSetResearchHeld(childRunId))
                    {
                        await MaterializeChildOutboxLockedAsync(outcome.Operation, outcome.Plan).ConfigureAwait(false);
                        NotifyWorkAvailable();
                    }
                }
                else
                {
                    await MaterializeChildOutboxLockedAsync(outcome.Operation, outcome.Plan).ConfigureAwait(false);
                }
            }
        }

        return outcome;
    }
}

internal static class AiStageBindingMatchExtensions
{
    public static bool Matches(this AiExecutionBinding binding, AiTagStageRecord stage, AiTagOperation operation)
    {
        if (!string.Equals(binding.Engine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(binding.ProfileId, stage.DestinationProfileId, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(binding.EndpointHash, stage.DestinationEndpointHash, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(binding.Adapter, stage.DestinationAdapter, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(binding.Model, stage.DestinationModel, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (stage.Stage == AiTagStages.Visual)
        {
            if (!string.Equals(binding.Mode, AiTagModes.Visual, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }
        else if (!string.Equals(binding.Mode, AiTagModes.Research, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (operation.Strategy == AiTaggingStrategies.Quick &&
            stage.Stage == AiTagStages.Research)
        {
            return false;
        }

        if (operation.Strategy == AiTaggingStrategies.Deep &&
            stage.Stage == AiTagStages.Visual &&
            operation.Kind != AiTagOperations.VisualRefresh)
        {
            return false;
        }

        // Smart task stages are only consumed by research bindings when the strategy actually
        // binds research; explicit source research and visual refresh use their own stage.
        return true;
    }
}
