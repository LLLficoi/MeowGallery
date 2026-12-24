using System.IO;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed record AiTagStageApplyOutcome(
    TagApplyResult Result,
    IReadOnlyList<TagSuggestion> AppliedSuggestions,
    AiTagOperation Operation,
    AiTagResearchPlan? Plan,
    IReadOnlyList<AiUnverifiedTag> UnverifiedMarks);

public sealed partial class LibraryService
{
    public async Task<AiTagStageApplyOutcome?> ApplyAiTagStageResultAsync(
        AiTagStageRecord stage,
        IReadOnlyList<TagSuggestion> suggestions,
        CancellationToken cancellationToken = default,
        IReadOnlyList<AiUnverifiedTag>? pendingSources = null,
        TaggingResultDocument? sourceDocument = null)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!string.Equals(stage.LibraryVersion, _tagLibrary.Version, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("标签库已更新，旧阶段结果不能应用。");
            }

            if (!_recordsById.TryGetValue(stage.ImageId, out var record) ||
                !AiImageVersion.Matches(record, stage.ImageVersion) ||
                !AiImageVersion.MatchesDisk(record))
            {
                throw new InvalidOperationException("图片已变化或不在图库中，旧阶段结果不能应用。");
            }

            var operation = _store.LoadAiTagOperations(operationId: stage.OperationId).SingleOrDefault()
                ?? throw new InvalidOperationException("AI 标签操作不存在。");
            if (operation.Status is AiTagOperationStatuses.Cancelled or AiTagOperationStatuses.Superseded)
            {
                throw new InvalidOperationException("AI 标签操作已取消或被取代。");
            }

            RemoveExpiredAssignmentsForImages(new[] { stage.ImageId }, DateTimeOffset.UtcNow.UtcTicks, cancellationToken);

            List<SourceHistory>? history = null;
            if (sourceDocument != null)
                (suggestions, pendingSources, history) = ReviewSources(stage.RunId, sourceDocument, suggestions);
            var manualKeys = AiTagScope.GetManualKeys(this);
            var filtered = new List<TagSuggestion>();
            var unverifiedMarks = new List<AiUnverifiedTag>();
            var preservedTypes = new HashSet<int>();
            var preserveIdentityNone = stage.Stage == AiTagStages.Research && stage.IsFollowUp &&
                                       operation.Strategy == AiTaggingStrategies.Smart &&
                                       operation.Kind is AiTagOperations.Update or AiTagOperations.FillMissing;
            foreach (var suggestion in suggestions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var type = _tagLibrary.FindType(suggestion.TypeKey);
                if (type is null || manualKeys.Contains((stage.ImageId, type.TypeId)))
                {
                    filtered.Add(suggestion);
                    continue;
                }

                if (preserveIdentityNone && type.IsOpen && type.Key is "ip" or "character" &&
                    OpenTagRules.IsNoneKey(type, suggestion.ValueKey))
                {
                    var positives = _openTagAssignments
                        .Where(a => a.ImageId == stage.ImageId && a.TypeId == type.TypeId &&
                                    a.IsAi && !a.IsNone &&
                                    !TagLibraryRules.IsOpenAssignmentExpired(_tagLibrary, a))
                        .ToList();
                    if (positives.Count > 0)
                    {
                        preservedTypes.Add(type.TypeId);
                        foreach (var positive in positives)
                        {
                            unverifiedMarks.Add(new AiUnverifiedTag(
                                stage.ImageId, type.TypeId, positive.Value, false, positive.Confidence,
                                DateTimeOffset.UtcNow.UtcTicks));
                        }

                        continue;
                    }
                }

                filtered.Add(suggestion);
            }

            var (applied, appliedOpen, aiSources, openAiSources, skippedManual, unknown, now) =
                ResolveAiAssignments(filtered, cancellationToken);
            var appliedTypeIds = applied.Select(a => a.TypeId)
                .Concat(appliedOpen.Select(a => a.TypeId))
                .ToHashSet();
            var appliedSuggestions = filtered
                .Where(s =>
                {
                    var type = _tagLibrary.FindType(s.TypeKey);
                    return type is not null && appliedTypeIds.Contains(type.TypeId);
                })
                .ToList();
            var clearUnverifiedTypeIds = appliedTypeIds.Where(id => !preservedTypes.Contains(id)).ToList();
            if (pendingSources != null)
                unverifiedMarks.AddRange(pendingSources.Where(p => p.ImageId == stage.ImageId &&
                    appliedOpen.Any(a => a.TypeId == p.TypeId)));

            AiTagResearchPlan? plan = null;
            AiTagStageRecordDraft? childStage = null;
            string? childReason = null;
            var newOperationStatus = AiTagOperationStatuses.Applied;
            string? failureStage = null;
            string? error = null;
            SetSharePlan sharePlan = default;

            if (stage.Stage == AiTagStages.Visual)
            {
                if (operation.Strategy == AiTaggingStrategies.Smart &&
                    operation.Kind is AiTagOperations.Update or AiTagOperations.FillMissing)
                {
                    var researchTargets = AiTagScope.DecideSmartResearchTypes(
                        this, stage.ImageId, operation, stage.RequestedScope, appliedSuggestions);
                    if (researchTargets.Count > 0)
                    {
                        if (operation.SetAcceleration)
                        {
                            sharePlan = PlanAiSetResearchForVisual(operation, stage, researchTargets,
                                appliedSuggestions, now);
                        }

                        if (TryParseDestination(operation.ResearchProfileId, operation.ResearchDestination,
                                out var profileId, out var endpointHash, out var adapter, out var model))
                        {
                            var childId = Guid.NewGuid();
                            var scope = researchTargets.ToList();
                            childStage = new AiTagStageRecordDraft
                            {
                                RunId = childId,
                                OperationId = stage.OperationId,
                                BatchId = stage.BatchId,
                                ImageId = stage.ImageId,
                                Stage = AiTagStages.Research,
                                ParentRunId = stage.RunId,
                                Attempt = 0,
                                Reason = stage.Reason,
                                ImageVersion = stage.ImageVersion,
                                OriginalScope = operation.MaxTargetTypes.ToList(),
                                RequestedScope = scope,
                                Strategy = operation.Strategy,
                                OperationKind = operation.Kind,
                                LibraryVersion = stage.LibraryVersion,
                                DestinationProfileId = profileId,
                                DestinationAdapter = adapter,
                                DestinationEndpointHash = endpointHash,
                                DestinationModel = model,
                                PromptVersion = AiProfileRules.PromptVersion,
                                EncoderVersion = AiImageEncoder.ResearchEncodingVersion,
                                IsFollowUp = true,
                                CreatedUtcTicks = now
                            };
                            plan = new AiTagResearchPlan(
                                stage.OperationId, stage.RunId, childId, scope,
                                AiTagResearchPlanStatuses.Pending, now, now);
                            childReason = stage.Reason;
                            newOperationStatus = AiTagOperationStatuses.ResearchPending;
                        }
                        else
                        {
                            newOperationStatus = AiTagOperationStatuses.ResearchFailed;
                            failureStage = AiTagStages.Research;
                            error = "画面标签已保存，但缺少有效的联网研究连接，未创建补查任务。";
                            plan = new AiTagResearchPlan(
                                stage.OperationId, stage.RunId, null, Array.Empty<string>(),
                                AiTagResearchPlanStatuses.NoResearch, now, now);
                        }
                    }
                    else
                    {
                        plan = new AiTagResearchPlan(
                            stage.OperationId, stage.RunId, null, Array.Empty<string>(),
                            AiTagResearchPlanStatuses.NoResearch, now, now);
                    }
                }
                else
                {
                    // Every visual commit records a terminal no-follow-up decision in the
                    // same transaction, even when the strategy never performs research.
                    plan = new AiTagResearchPlan(
                        stage.OperationId, stage.RunId, null, Array.Empty<string>(),
                        AiTagResearchPlanStatuses.NoResearch, now, now);
                }
            }
            else if (stage.Stage == AiTagStages.Research)
            {
                var existingPlan = _store.LoadAiTagResearchPlans(stage.OperationId).FirstOrDefault();
                if (existingPlan is not null)
                {
                    plan = existingPlan with
                    {
                        Status = AiTagResearchPlanStatuses.Completed,
                        UpdatedUtcTicks = now
                    };
                }
            }

            var cacheRecord = stage.Stage == AiTagStages.Visual
                ? await TryBuildCacheRecordAsync(stage, operation, appliedSuggestions, record, cancellationToken)
                    .ConfigureAwait(false)
                : null;

            var commit = new AiTagStageCommit(
                stage.RunId,
                stage.OperationId,
                stage.ImageId,
                MarkRunApplied: true,
                AppliedCount: applied.Count + appliedOpen.Count,
                SkippedManualCount: skippedManual,
                UnknownCount: unknown,
                Assignments: applied,
                OpenAssignments: appliedOpen,
                NewOperationStatus: newOperationStatus,
                FailureStage: failureStage,
                Error: error,
                Plan: plan,
                ChildStage: childStage,
                ChildReason: childReason,
                ChildStageJson: null,
                NowUtcTicks: now,
                CacheRecord: cacheRecord,
                UnverifiedMarks: unverifiedMarks,
                ClearUnverifiedTypeIds: clearUnverifiedTypeIds,
                WritebackMilliseconds: 0,
                AiSources: aiSources,
                OpenAiSources: openAiSources,
                SourceHistory: history);
            await Task.Run(() => _store.ApplyAiTagStageResult(commit), cancellationToken).ConfigureAwait(false);

            if (sharePlan.Group is { } shareGroup && childStage is not null)
            {
                if (sharePlan.IsRepresentative)
                {
                    _store.UpdateAiSetGroupRepresentative(shareGroup.GroupId, stage.ImageId, childStage.RunId, now);
                }
                else if (sharePlan.Hold)
                {
                    _store.CreateAiSetPending(new AiSetPendingResearch(
                        childStage.RunId, shareGroup.GroupId, stage.ImageId, stage.OperationId,
                        sharePlan.SharedTypes, Held: true, now, now));
                }
            }

            if (applied.Count > 0)
            {
                ReplaceMemoryAssignments(applied);
            }

            if (appliedOpen.Count > 0)
            {
                ReplaceMemoryOpenAssignments(appliedOpen);
            }

            if (aiSources.Count > 0)
            {
                ReplaceMemoryAiSources(aiSources);
            }

            if (openAiSources.Count > 0)
            {
                ReplaceMemoryOpenAiSources(openAiSources);
            }

            if (clearUnverifiedTypeIds.Count > 0)
            {
                _unverifiedTags = _unverifiedTags
                    .Where(u => !(u.ImageId == stage.ImageId && clearUnverifiedTypeIds.Contains(u.TypeId)))
                    .ToList();
                PublishUnverifiedTagLookup();
            }

            if (unverifiedMarks.Count > 0)
            {
                var replaced = unverifiedMarks.Select(u => (u.ImageId, u.TypeId)).ToHashSet();
                _unverifiedTags = _unverifiedTags
                    .Where(u => !replaced.Contains((u.ImageId, u.TypeId)))
                    .Concat(unverifiedMarks)
                    .ToList();
                PublishUnverifiedTagLookup();
            }

            var updatedOperation = _store.LoadAiTagOperations(operationId: stage.OperationId).SingleOrDefault() ?? operation;
            return new AiTagStageApplyOutcome(
                new TagApplyResult(applied.Count + appliedOpen.Count, skippedManual, unknown, Array.Empty<string>()),
                appliedSuggestions,
                updatedOperation,
                plan,
                unverifiedMarks);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task FailAiTagStageAsync(
        AiTagStageRecord stage,
        string error,
        string? errorCategory,
        long writebackMilliseconds,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var operation = _store.LoadAiTagOperations(operationId: stage.OperationId).SingleOrDefault();
            if (operation is null || operation.Status is AiTagOperationStatuses.Cancelled
                    or AiTagOperationStatuses.Superseded)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow.UtcTicks;
            var bounded = string.IsNullOrWhiteSpace(error) ? "AI 标签处理失败。" : error.Trim();
            if (bounded.Length > 4000)
            {
                bounded = bounded[^4000..];
            }

            var isResearch = stage.Stage == AiTagStages.Research;
            var newStatus = isResearch
                ? AiTagOperationStatuses.ResearchFailed
                : AiTagOperationStatuses.Failed;
            var failureStage = isResearch ? AiTagStages.Research : AiTagStages.Visual;
            AiTagResearchPlan? plan = null;
            if (isResearch)
            {
                var existingPlan = _store.LoadAiTagResearchPlans(stage.OperationId).FirstOrDefault();
                if (existingPlan is not null)
                {
                    plan = existingPlan with { Status = "failed", UpdatedUtcTicks = now };
                }
            }

            var commit = new AiTagStageCommit(
                stage.RunId,
                stage.OperationId,
                stage.ImageId,
                MarkRunApplied: false,
                AppliedCount: 0,
                SkippedManualCount: 0,
                UnknownCount: 0,
                Assignments: Array.Empty<ImageTagAssignment>(),
                OpenAssignments: Array.Empty<ImageOpenTagAssignment>(),
                NewOperationStatus: newStatus,
                FailureStage: failureStage,
                Error: bounded,
                Plan: plan,
                ChildStage: null,
                ChildReason: null,
                ChildStageJson: null,
                NowUtcTicks: now,
                CacheRecord: null,
                UnverifiedMarks: Array.Empty<AiUnverifiedTag>(),
                ClearUnverifiedTypeIds: Array.Empty<int>(),
                WritebackMilliseconds: writebackMilliseconds);
            await Task.Run(() => _store.ApplyAiTagStageResult(commit), cancellationToken).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(errorCategory))
            {
                _store.UpdateAiTagStageMetrics(stage.RunId, stage.EncodeMilliseconds, stage.HttpMilliseconds,
                    stage.BackoffMilliseconds, stage.ValidationMilliseconds, writebackMilliseconds,
                    stage.RetryCount, stage.HttpAttempts, errorCategory, now);
            }

            ReleaseAiSetWaitersAfterFailure(stage, now);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private async Task<AiVisualCacheRecord?> TryBuildCacheRecordAsync(
        AiTagStageRecord stage,
        AiTagOperation operation,
        IReadOnlyList<TagSuggestion> appliedSuggestions,
        ImageRecord record,
        CancellationToken cancellationToken)
    {
        if (stage.OperationKind == AiTagOperations.VisualRefresh ||
            !(stage.Reason == AiTagRunReasons.AutoImport || stage.OperationKind == AiTagOperations.FillMissing) ||
            appliedSuggestions.Count == 0)
        {
            return null;
        }

        try
        {
            if (!AiImageVersion.Matches(record, stage.ImageVersion) || !File.Exists(record.FilePath))
            {
                return null;
            }

            var fileHash = await AiVisualReuse.ComputeFileSha256Async(record.FilePath, cancellationToken)
                .ConfigureAwait(false);
            var current = _recordsById.GetValueOrDefault(stage.ImageId);
            if (!AiImageVersion.Matches(current, stage.ImageVersion))
            {
                return null;
            }

            var binding = new AiExecutionBinding(
                AiEngines.BuiltinApi,
                stage.DestinationProfileId,
                stage.DestinationAdapter,
                stage.DestinationEndpointHash,
                stage.DestinationModel,
                AiTagModes.Visual,
                stage.PromptVersion,
                ApplyBuiltinScope: true);
            var definitionDigest = TagLibraryRules.ComputeDefinitionDigest(_tagLibrary);
            var scope = stage.RequestedScope
                .Where(k => !string.IsNullOrWhiteSpace(k))
                .Select(k => k.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var cacheKey = AiVisualReuse.ComputeKey(
                fileHash, binding, stage.EncoderVersion, stage.PromptVersion, _tagLibrary.Version,
                definitionDigest, scope);
            return new AiVisualCacheRecord(
                cacheKey,
                fileHash,
                stage.DestinationProfileId,
                stage.DestinationEndpointHash,
                stage.DestinationAdapter,
                stage.DestinationModel,
                stage.EncoderVersion,
                stage.PromptVersion,
                _tagLibrary.Version,
                definitionDigest,
                scope,
                AiVisualReuse.SerializeSuggestions(appliedSuggestions),
                DateTimeOffset.UtcNow.UtcTicks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private static bool TryParseDestination(
        string? profileId,
        string? destination,
        out string outProfileId,
        out string endpointHash,
        out string adapter,
        out string model)
    {
        outProfileId = profileId ?? string.Empty;
        endpointHash = string.Empty;
        adapter = string.Empty;
        model = string.Empty;
        if (string.IsNullOrWhiteSpace(profileId) || string.IsNullOrWhiteSpace(destination))
        {
            return false;
        }

        var parts = destination.Split('|');
        if (parts.Length < 4)
        {
            return false;
        }

        outProfileId = parts[0].Trim();
        endpointHash = parts[1].Trim();
        adapter = parts[2].Trim();
        model = string.Join("|", parts.Skip(3)).Trim();
        return outProfileId.Length > 0 && endpointHash.Length > 0 && adapter.Length > 0 && model.Length > 0 &&
               string.Equals(outProfileId, profileId, StringComparison.OrdinalIgnoreCase);
    }
}
