using System.IO;
using System.Text.Json;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed partial class LibraryService
{
    private readonly record struct SetSharePlan(
        AiSetGroupRecord? Group,
        IReadOnlyList<string> SharedTypes,
        bool Hold,
        bool IsRepresentative);

    private SetSharePlan PlanAiSetResearchForVisual(
        AiTagOperation operation,
        AiTagStageRecord stage,
        IReadOnlyList<string> researchTargets,
        IReadOnlyList<TagSuggestion> appliedSuggestions,
        long now)
    {
        var group = _store.FindAiSetGroupForImage(operation.BatchId, stage.ImageId);
        if (group is null || group.Status == AiSetGroupStatuses.Fallback)
        {
            return default;
        }

        if (!VisualMatchesGroupKind(group.Kind, stage.ImageId, appliedSuggestions))
        {
            _store.RemoveAiSetGroupMember(group.GroupId, stage.ImageId, now);
            return default;
        }

        var shared = ShareableKeysForGroup(group, researchTargets);
        if (shared.Count == 0)
        {
            return default;
        }

        if (group.RepresentativeImageId is null)
        {
            // Parallel visuals may finish in any order. Wait only for the single chosen cover,
            // never for another follower. An absent or finished cover cannot create a dependency.
            var preferred = group.Members[0];
            if (preferred != stage.ImageId && _store.LoadAiTagStageRecords(batchId: group.BatchId, queuedOnly: true)
                .FirstOrDefault(s => s.ImageId == preferred && s.Stage == AiTagStages.Visual) is { } visual)
            {
                _store.UpdateAiSetGroupRepresentative(group.GroupId, preferred, visual.RunId, now);
                return new SetSharePlan(group, shared, Hold: true, IsRepresentative: false);
            }
            return new SetSharePlan(group, shared, Hold: false, IsRepresentative: true);
        }

        if (group.RepresentativeImageId == stage.ImageId)
            return new SetSharePlan(group, shared, Hold: false, IsRepresentative: group.RepresentativeRunId == stage.RunId);

        // Wait for the representative's own research. The child stage is created as normal
        // but is held out of the scheduler until the representative completes or fails.
        return new SetSharePlan(group, shared, Hold: true, IsRepresentative: false);
    }

    private static List<string> ShareableKeysForGroup(
        AiSetGroupRecord group, IReadOnlyList<string> targets)
    {
        var targetSet = targets.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ShareableFieldKeysForGroup(group)
            .Where(targetSet.Contains)
            .ToList();
    }

    private static IReadOnlyList<string> ShareableFieldKeysForGroup(AiSetGroupRecord group)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // A shared shoot cannot establish who appears in each image. Official CG URLs
        // are per-image proof and must never be supplied by the representative.
        if (group.Kind is AlbumEvidenceCodes.SameGame or AlbumEvidenceCodes.SameComic or
            AlbumEvidenceCodes.IllustrationVariant or AlbumEvidenceCodes.OfficialCg)
            keys.Add("ip");

        if (group.Evidence.Contains(AlbumEvidenceCodes.SharedSource, StringComparer.OrdinalIgnoreCase))
        {
            keys.Add("source_platform");
        }

        return keys.ToList();
    }

    private bool VisualMatchesGroupKind(
        string groupKind, Guid imageId, IReadOnlyList<TagSuggestion>? appliedSuggestions)
    {
        var expected = groupKind switch
        {
            AlbumEvidenceCodes.PortraitShoot => "photo",
            AlbumEvidenceCodes.IllustrationVariant => "illustration",
            AlbumEvidenceCodes.SameGame => "game_screenshot",
            AlbumEvidenceCodes.OfficialCg => "game_cg",
            AlbumEvidenceCodes.SameComic => "comic",
            _ => null
        };
        if (expected is null)
        {
            return false;
        }

        var contentKey = appliedSuggestions?
            .LastOrDefault(s => string.Equals(s.TypeKey, "content", StringComparison.OrdinalIgnoreCase) &&
                                s.ImageId == imageId)?.ValueKey;
        contentKey ??= ActiveContentKey(imageId);
        return contentKey is not null && string.Equals(contentKey, expected, StringComparison.OrdinalIgnoreCase);
    }

    private string? ActiveContentKey(Guid imageId)
    {
        var content = _tagLibrary.FindType("content");
        if (content is null)
        {
            return null;
        }

        var assignment = _tagAssignments
            .Where(a => a.ImageId == imageId && a.TypeId == content.TypeId &&
                        !TagLibraryRules.IsAssignmentExpired(_tagLibrary, a))
            .OrderByDescending(a => a.AssignedUtcTicks)
            .FirstOrDefault();
        return assignment is null ? null : content.FindValue(assignment.ValueId)?.Key;
    }

    private List<AiSetReusedField> BuildSetResearchFields(
        AiSetGroupRecord group, IReadOnlyList<TagSuggestion> suggestions)
    {
        var shareable = ShareableFieldKeysForGroup(group).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fields = new List<AiSetReusedField>();
        foreach (var suggestion in suggestions)
        {
            if (!shareable.Contains(suggestion.TypeKey))
            {
                continue;
            }

            var type = _tagLibrary.FindType(suggestion.TypeKey);
            if (type is null || !type.IsOpen)
            {
                continue;
            }

            if (OpenTagRules.IsNoneKey(type, suggestion.ValueKey) ||
                string.IsNullOrWhiteSpace(suggestion.ValueKey) ||
                suggestion.Confidence is not (>= AiTagScope.SmartConfidenceThreshold and <= 1)) continue;

            fields.Add(new AiSetReusedField(type.Key, suggestion.ValueKey.Trim(), false, suggestion.Confidence.Value));
        }

        return fields;
    }

    public async Task ProcessAiSetReuseAfterResearchAsync(
        AiTagStageRecord stage,
        IReadOnlyList<TagSuggestion> appliedSuggestions,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow.UtcTicks;
            var group = _store.LoadAiSetGroups(stage.BatchId).FirstOrDefault(g =>
                g.RepresentativeRunId == stage.RunId);
            if (group is null)
            {
                if (_store.LoadAiSetPending(runId: stage.RunId).Count > 0)
                {
                    _store.DeleteAiSetPending(stage.RunId);
                }

                return;
            }

            if (group.Status == AiSetGroupStatuses.Fallback)
            {
                return;
            }

            var fields = BuildSetResearchFields(group, appliedSuggestions);
            if (fields.Count == 0)
            {
                _store.FallbackAiSetGroup(group.GroupId, now);
                return;
            }
            var resultJson = JsonSerializer.Serialize(fields);
            _store.UpdateAiSetGroupResult(group.GroupId, AiSetGroupStatuses.Shared, resultJson, now);
            var sharedGroup = group with
            {
                Status = AiSetGroupStatuses.Shared,
                RepresentativeResultJson = resultJson,
                UpdatedUtcTicks = now
            };

            var unresolved = 0;
            foreach (var pending in _store.LoadAiSetPending(group.GroupId).Where(p => p.Held))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await ResolveAiSetPendingMemberAsync(pending, sharedGroup, fields, now, cancellationToken)
                        .ConfigureAwait(false))
                    unresolved++;
            }

            // An individual mismatch must not invalidate verified evidence for later members.
            if (unresolved > 0) _store.IncrementAiSetBatchFallback(group.BatchId, now, unresolved);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    public async Task ProcessAiSetReuseForPendingMemberAsync(
        Guid batchId,
        Guid imageId,
        Guid childRunId,
        CancellationToken cancellationToken = default)
    {
        await _scanGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.UtcNow.UtcTicks;
            var pending = _store.LoadAiSetPending(runId: childRunId).FirstOrDefault();
            if (pending is null)
            {
                return;
            }

            var group = _store.LoadAiSetGroups(groupId: pending.GroupId).FirstOrDefault();
            if (group is null || group.Status == AiSetGroupStatuses.Fallback)
            {
                _store.DeleteAiSetPending(childRunId);
                return;
            }

            var fields = ParseSetResearchFields(group.RepresentativeResultJson);
            if (group.Status == AiSetGroupStatuses.Shared && fields.Count > 0)
            {
                var reused = await ResolveAiSetPendingMemberAsync(pending, group, fields, now, cancellationToken)
                    .ConfigureAwait(false);
                if (!reused)
                {
                    _store.IncrementAiSetBatchFallback(group.BatchId, now);
                }

                return;
            }

            if (group.RepresentativeRunId is { } repRunId)
            {
                var repRun = _store.LoadAiTagRuns(id: repRunId).SingleOrDefault();
                if (repRun is null || repRun.Status != AiTagRunStatuses.Queued)
                {
                    _store.FallbackAiSetGroup(group.GroupId, now);
                    _store.DeleteAiSetPending(childRunId);
                }
            }
        }
        finally
        {
            _scanGate.Release();
        }
    }

    private static List<AiSetReusedField> ParseSetResearchFields(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json == "{}")
        {
            return new List<AiSetReusedField>();
        }

        try
        {
            return JsonSerializer.Deserialize<List<AiSetReusedField>>(json) ?? new List<AiSetReusedField>();
        }
        catch (JsonException)
        {
            return new List<AiSetReusedField>();
        }
    }

    private async Task<bool> ResolveAiSetPendingMemberAsync(
        AiSetPendingResearch pending,
        AiSetGroupRecord group,
        IReadOnlyList<AiSetReusedField> fields,
        long now,
        CancellationToken cancellationToken)
    {
        var stage = _store.LoadAiTagStageRecord(pending.RunId);
        if (stage is null)
        {
            _store.DeleteAiSetPending(pending.RunId);
            return false;
        }

        var operation = _store.LoadAiTagOperations(operationId: pending.OperationId).SingleOrDefault();
        if (operation is null || AiTagOperationStatuses.IsTerminal(operation.Status))
        {
            _store.DeleteAiSetPending(pending.RunId);
            return false;
        }

        if (!string.Equals(stage.LibraryVersion, _tagLibrary.Version, StringComparison.Ordinal) ||
            !_recordsById.TryGetValue(stage.ImageId, out var record) ||
            !AiImageVersion.Matches(record, stage.ImageVersion) ||
            !AiImageVersion.MatchesDisk(record))
        {
            _store.DeleteAiSetPending(pending.RunId);
            return false;
        }

        if (!VisualMatchesGroupKind(group.Kind, stage.ImageId, null))
        {
            _store.RemoveAiSetGroupMember(group.GroupId, stage.ImageId, now);
            _store.DeleteAiSetPending(pending.RunId);
            return false;
        }

        // Only a queued member of this same batch may receive a shared result.
        if (stage.BatchId != group.BatchId || stage.ImageId != pending.ImageId ||
            stage.OperationId != operation.OperationId || !operation.SetAcceleration ||
            _store.LoadAiTagRuns(id: stage.RunId).SingleOrDefault()?.Status != AiTagRunStatuses.Queued)
        {
            _store.DeleteAiSetPending(pending.RunId);
            return false;
        }

        var remaining = AiTagScope.FilterFollowUpTargets(this, stage.ImageId, stage.RequestedScope,
            operation.MaxTargetTypes, stage.IsFollowUp).ToList();
        var suggestions = new List<TagSuggestion>();
        var resolvedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in pending.SharedTypes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!remaining.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var type = _tagLibrary.FindType(key);
            if (type is null || !type.IsOpen)
            {
                continue;
            }

            var fieldList = fields
                .Where(f => string.Equals(f.TypeKey, key, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (fieldList.Count == 0)
            {
                continue;
            }

            if (!CanReuseFieldForMember(group, stage, key, fieldList)) continue;
            foreach (var field in fieldList)
                suggestions.Add(new TagSuggestion(stage.ImageId, key, field.Value, field.Confidence));
            resolvedKeys.Add(key);
        }

        if (resolvedKeys.Count == 0)
        {
            _store.DeleteAiSetPending(pending.RunId);
            return false;
        }

        remaining = remaining
            .Where(k => !resolvedKeys.Contains(k))
            .ToList();
        var (applied, appliedOpen, aiSources, openAiSources, skippedManual, unknown, assignNow) =
            ResolveAiAssignments(suggestions, cancellationToken);
        var appliedTypeIds = applied.Select(a => a.TypeId)
            .Concat(appliedOpen.Select(a => a.TypeId))
            .ToHashSet();
        var clearTypes = appliedTypeIds.ToList();

        var complete = remaining.Count == 0;
        var commit = new AiSetReuseCommit(
            pending.RunId,
            pending.OperationId,
            group.BatchId,
            group.GroupId,
            stage.ImageId,
            group.RepresentativeImageId ?? Guid.Empty,
            remaining,
            complete,
            applied,
            appliedOpen,
            Array.Empty<AiUnverifiedTag>(),
            clearTypes,
            resolvedKeys.ToList(),
            assignNow,
            aiSources,
            openAiSources);
        await Task.Run(() => _store.ApplyAiSetReuse(commit), cancellationToken).ConfigureAwait(false);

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

        if (clearTypes.Count > 0)
        {
            _unverifiedTags = _unverifiedTags
                .Where(u => !(u.ImageId == stage.ImageId && clearTypes.Contains(u.TypeId)))
                .ToList();
        }

        return resolvedKeys.Count > 0;
    }

    private bool CanReuseFieldForMember(AiSetGroupRecord group, AiTagStageRecord recipient,
        string key, IReadOnlyList<AiSetReusedField> fields)
    {
        if (group.RepresentativeImageId is not { } source || group.RepresentativeRunId is not { } run ||
            source == recipient.ImageId || !group.Members.Contains(recipient.ImageId) ||
            !group.Members.Contains(source) || !ShareableFieldKeysForGroup(group).Contains(key) ||
            !VisualMatchesGroupKind(group.Kind, source, null) ||
            _store.LoadAiTagStageRecord(run) is not { } stage || stage.ImageId != source ||
            stage.BatchId != recipient.BatchId || stage.LibraryVersion != _tagLibrary.Version ||
            !_recordsById.TryGetValue(source, out var record) ||
            !AiImageVersion.Matches(record, stage.ImageVersion) || !AiImageVersion.MatchesDisk(record) ||
            fields.Any(f => f.IsNone || string.IsNullOrWhiteSpace(f.Value) ||
                f.Confidence is not (>= AiTagScope.SmartConfidenceThreshold and <= 1)))
            return false;

        // Recheck direct assignments, including manual edits made after the representative finished.
        var type = _tagLibrary.FindType(key)!;
        var direct = _openTagAssignments.Where(a => a.ImageId == source && a.TypeId == type.TypeId &&
            a.IsAi && !a.IsNone && !TagLibraryRules.IsOpenAssignmentExpired(_tagLibrary, a)).ToList();
        if (fields.Any(f => !direct.Any(a => a.Value == f.Value && a.AssignedUtcTicks >= stage.CreatedUtcTicks)))
            return false;

        HashSet<string> VerifiedLinks(Guid image, string field, double threshold)
        {
            var typeId = _tagLibrary.FindType(field)?.TypeId;
            return _openTagAssignments.Where(a => a.ImageId == image && a.TypeId == typeId &&
                !a.IsNone && !TagLibraryRules.IsOpenAssignmentExpired(_tagLibrary, a) &&
                (a.IsManual || a.Confidence >= threshold &&
                    !_unverifiedTags.Any(u => u.ImageId == image && u.TypeId == typeId)) &&
                OpenTagRules.IsValidSource(field, a.Value))
                .Select(a => new Uri(a.Value).AbsoluteUri).ToHashSet(StringComparer.Ordinal);
        }

        if (group.Kind == AlbumEvidenceCodes.OfficialCg &&
            !VerifiedLinks(source, "official_cg_url", 0.90).Overlaps(
                VerifiedLinks(recipient.ImageId, "official_cg_url", 0.90)))
            return false;

        if (key == "source_platform")
            return VerifiedLinks(source, "source_url", 0.90).Overlaps(
                VerifiedLinks(recipient.ImageId, "source_url", 0.90));

        if (key != "ip") return false;
        var positives = _openTagAssignments.Where(a => a.ImageId == recipient.ImageId &&
            a.TypeId == type.TypeId && !a.IsNone && !TagLibraryRules.IsOpenAssignmentExpired(_tagLibrary, a))
            .Select(a => a.Value.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A new conflicting title, even an uncertain one, deserves its own research.
        return positives.Count == 0
            ? group.Kind is AlbumEvidenceCodes.SameGame or AlbumEvidenceCodes.SameComic or AlbumEvidenceCodes.OfficialCg
            : positives.SetEquals(fields.Select(f => f.Value));
    }

    private void ReleaseAiSetWaitersAfterFailure(AiTagStageRecord stage, long now)
    {
        if (stage.Stage is AiTagStages.Research or AiTagStages.Visual)
        {
            foreach (var group in _store.LoadAiSetGroups(stage.BatchId)
                         .Where(g => g.RepresentativeRunId == stage.RunId &&
                                     g.Status == AiSetGroupStatuses.Active))
            {
                _store.FallbackAiSetGroup(group.GroupId, now);
            }

            if (_store.LoadAiSetPending(runId: stage.RunId).Count > 0)
            {
                _store.DeleteAiSetPending(stage.RunId);
            }
        }
    }
}
