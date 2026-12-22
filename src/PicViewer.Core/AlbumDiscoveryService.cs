using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PicViewer.Core.Imaging;
using PicViewer.Core.Models;

namespace PicViewer.Core;

/// <summary>
/// In-process, user-triggered album discovery. It runs local multi-signal screening first, freezes
/// a scope snapshot, then uses bounded contact-sheet pages through <see cref="AlbumDiscoveryHarness"/>.
/// It is completely independent from the tag queue and never writes tags.
/// </summary>
public sealed partial class AlbumDiscoveryService : IDisposable
{
    private readonly LibraryService _library;
    private readonly AlbumDiscoveryHarness _harness;
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private readonly Func<AiExecutionBinding, string, CancellationToken, Task<bool>>? _isConnectionCurrent;
    private int _disposed;

    public AlbumDiscoveryService(
        LibraryService library,
        HttpClient? httpClient = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null,
        int maxRateLimitRetries = AlbumDiscoveryBudget.MaxRateLimitRetriesPerRequest,
        Func<AiExecutionBinding, string, CancellationToken, Task<bool>>? isConnectionCurrent = null)
    {
        _library = library;
        _isConnectionCurrent = isConnectionCurrent;
        _harness = new AlbumDiscoveryHarness(httpClient, delay, maxRateLimitRetries);
    }

    public async Task<AlbumDiscoveryPreparation> PrepareAsync(
        AlbumDiscoveryRequest request,
        IProgress<AlbumDiscoveryProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        cancellationToken.ThrowIfCancellationRequested();
        var budget = (request.Budget ?? new AlbumDiscoveryBudget()).Normalize();
        var scanBatchId = string.IsNullOrWhiteSpace(request.ScanBatchId)
            ? Guid.NewGuid().ToString("N")
            : request.ScanBatchId.Trim();

        var allImages = _library.Images.ToList();
        var allById = allImages.ToDictionary(i => i.ImageId);
        var scopeRecords = new List<ImageRecord>();
        var skipped = 0;
        int scopeCount;
        if (request.SelectedImageIds is null)
        {
            scopeRecords.AddRange(allImages);
            scopeCount = allImages.Count;
        }
        else
        {
            var distinct = request.SelectedImageIds.Distinct().ToList();
            scopeCount = distinct.Count;
            foreach (var id in distinct)
            {
                if (allById.TryGetValue(id, out var record))
                {
                    scopeRecords.Add(record);
                }
                else
                {
                    skipped++;
                }
            }
        }

        if (scopeRecords.Count < 2)
        {
            throw new InvalidOperationException(skipped > 0 && scopeCount >= 2
                ? "所选图片中可用的不足两张，无法识别套图。"
                : "套图识别至少需要两张不同的图片。");
        }

        var storeId = _library.StoreId;
        var revision = _library.StoreRevision;
        var records = scopeRecords.OrderBy(r => r.ImageId).ToList();
        var snapshot = new DiscoverySnapshot(
            storeId,
            revision,
            records.ToDictionary(r => r.ImageId, r => r),
            records.ToDictionary(r => r.ImageId, AlbumRules.SignatureOf));

        var features = new Dictionary<Guid, LocalFeature>();
        var readableCount = 0;
        var processed = 0;
        var total = records.Count;
        progress?.Report(new AlbumDiscoveryProgress(
            "正在本机初筛…", 0, total, 0, skipped, 0, 0, 0, 0, budget.TotalRequestBudget, true));
        var parallel = new ParallelOptions
        {
            CancellationToken = cancellationToken,
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 4)
        };
        await Parallel.ForEachAsync(records, parallel, (record, token) =>
        {
            token.ThrowIfCancellationRequested();
            var feature = ExtractFeature(record);
            lock (features)
            {
                features[record.ImageId] = feature;
                if (feature.Readable)
                {
                    readableCount++;
                }

                processed++;
                if (processed == total || processed % 8 == 0)
                {
                    progress?.Report(new AlbumDiscoveryProgress(
                        "正在本机初筛…", processed, total, readableCount, skipped + (processed - readableCount),
                        0, 0, 0, 0, budget.TotalRequestBudget, false));
                }
            }

            return ValueTask.CompletedTask;
        }).ConfigureAwait(false);

        cancellationToken.ThrowIfCancellationRequested();
        var unreadable = features.Values.Count(f => !f.Readable);
        var readableIds = records.Where(r => features[r.ImageId].Readable).Select(r => r.ImageId).ToList();
        var links = BuildLinks(records, features, readableIds, budget, cancellationToken);
        var unmatched = readableIds.Count(id => !links.TryGetValue(id, out var map) || map.Count == 0);
        var pages = PlanPages(records, features, readableIds, links, budget, cancellationToken);
        progress?.Report(new AlbumDiscoveryProgress(
            "本机初筛完成", total, total, readableCount, skipped + unreadable, unmatched, 0, 0, 0,
            budget.TotalRequestBudget, false));

        return new AlbumDiscoveryPreparation(
            scanBatchId,
            snapshot,
            features,
            links,
            pages,
            scopeCount,
            readableCount,
            skipped + unreadable,
            unmatched,
            budget);
    }

    public async Task<AlbumDiscoveryResult> ExecuteAsync(
        AlbumDiscoveryPreparation preparation,
        AiConnectionProfile profile,
        string apiKey,
        IProgress<AlbumDiscoveryProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(preparation);
        ArgumentNullException.ThrowIfNull(profile);
        profile = profile.Clone();
        var profileErrors = AiProfileRules.Validate(profile);
        if (profileErrors.Count > 0)
        {
            throw new AiRequestException(AiErrorCategory.Configuration, string.Join(" ", profileErrors));
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new AiRequestException(AiErrorCategory.Configuration, "未配置本机 API Key。");
        }

        if (!_runGate.Wait(0))
        {
            throw new InvalidOperationException("已有套图识别任务正在运行，请等待完成或先取消。");
        }

        try
        {
            if (_library.StoreId != preparation.StoreId)
            {
                return BuildResult(preparation, cancellationToken.IsCancellationRequested, "图库数据区已切换，任务已停止。",
                    new List<Guid>(), 0, 0, 0);
            }

            var snapshot = preparation.Snapshot;
            var budget = preparation.Budget;
            var totalBudget = budget.TotalRequestBudget;
            var counter = new RequestCounter();
            var failedPages = 0;
            var duplicateSkipped = 0;
            var createdIds = new List<Guid>();
            var proposed = new List<ProposedGroup>();
            var suppressedSets = new List<HashSet<Guid>>();
            var groupPages = preparation.Pages.Count;
            var pageIndex = 0;

            foreach (var album in _library.Albums)
            {
                suppressedSets.Add(album.ImageIds.ToHashSet());
            }

            foreach (var existingCandidate in _library.AlbumCandidates)
            {
                suppressedSets.Add(existingCandidate.ImageIds.ToHashSet());
            }

            var token = cancellationToken;
            progress?.Report(new AlbumDiscoveryProgress(
                "准备上传套图比较页…", 0, groupPages, preparation.ReadableCount, preparation.SkippedCount,
                preparation.UnmatchedCount, 0, 0, 0, totalBudget, false));

            foreach (var page in preparation.Pages)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return BuildResult(preparation, true, null, createdIds, counter.Sent, failedPages, duplicateSkipped);
                }

                if (counter.Sent >= totalBudget)
                {
                    break;
                }

                if (!SnapshotIsCurrent(snapshot, page.ImageIds))
                {
                    return BuildResult(preparation, false, "范围图片已被修改、移除或图库发生切换，任务已停止。",
                        createdIds, counter.Sent, failedPages, duplicateSkipped);
                }

                pageIndex++;
                var requestId = $"page-{pageIndex}-{Guid.NewGuid():N}";
                var slots = page.ImageIds.Select((id, index) => new AlbumPageSlot(index + 1,
                    ResolveCurrentRecord(snapshot, id) ?? snapshot.Records[id])).ToList();
                var cues = BuildRelativeCues(page.ImageIds, preparation.Links, snapshot);
                var pageRequest = new AlbumGroupingPageRequest(requestId, slots, cues);
                AlbumGroupingPageResult pageResult;
                try
                {
                    counter.Sent++;
                    pageResult = await _harness.ComparePageAsync(
                        profile, apiKey, pageRequest, token,
                        attemptToken => ValidateBeforeAttempt(snapshot, page.ImageIds, profile, apiKey, attemptToken))
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return BuildResult(preparation, true, null, createdIds, counter.Sent, failedPages, duplicateSkipped);
                }
                catch (OperationCanceledException ex)
                {
                    return BuildResult(preparation, false, ex.Message, createdIds, counter.Sent, failedPages, duplicateSkipped);
                }
                catch (AiRequestException ex) when (ex.Category is AiErrorCategory.Authentication or AiErrorCategory.Configuration)
                {
                    return BuildResult(preparation, false, ex.Message, createdIds, counter.Sent, failedPages, duplicateSkipped);
                }
                catch (Exception ex) when (ex is AiRequestException or IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    failedPages++;
                    ReportProgress(progress, "比较页失败，继续其他独立页…", pageIndex, groupPages,
                        preparation, failedPages, proposed.Count, counter.Sent, totalBudget);
                    continue;
                }

                foreach (var resultGroup in pageResult.Groups)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        return BuildResult(preparation, true, null, createdIds, counter.Sent, failedPages, duplicateSkipped);
                    }

                    var memberIds = resultGroup.Members
                        .Select(slotNumber => page.ImageIds[slotNumber - 1])
                        .Distinct()
                        .ToList();
                    if (memberIds.Count < 2)
                    {
                        continue;
                    }

                    var coverId = page.ImageIds[resultGroup.Cover - 1];
                    var matchingGroups = proposed
                        .Where(g => !g.Ignored && g.Members.Any(memberIds.Contains))
                        .ToList();
                    var exact = proposed.FirstOrDefault(g =>
                        !g.Ignored && AlbumRules.SameIdSet(g.Members, memberIds));
                    if (exact is not null)
                    {
                        continue;
                    }

                    if (matchingGroups.Count == 0)
                    {
                        if (IsSuppressed(suppressedSets, memberIds))
                        {
                            duplicateSkipped++;
                            continue;
                        }

                        var group = new ProposedGroup(
                            memberIds.ToHashSet(),
                            coverId,
                            resultGroup.Confidence,
                            resultGroup.Evidence,
                            hasAiCover: true);
                        proposed.Add(group);
                        var committed = await CommitGroupAsync(preparation, group, token).ConfigureAwait(false);
                        if (committed is null)
                        {
                            group.Ignored = true;
                            duplicateSkipped++;
                        }
                        else
                        {
                            group.CandidateId = committed.Value;
                            createdIds.Add(committed.Value);
                        }

                        continue;
                    }

                    var strategy = matchingGroups.Count == 1 &&
                                   budget.MaxVerificationRequests > 0
                        ? await TryVerificationMergeAsync(preparation, matchingGroups[0], memberIds, coverId,
                            resultGroup, profile, apiKey, token, counter, budget.TotalRequestBudget,
                            suppressedSets, createdIds).ConfigureAwait(false)
                        : VerificationOutcome.NotAttempted;
                    if (strategy == VerificationOutcome.Canceled)
                    {
                        return BuildResult(preparation, true, null, createdIds, counter.Sent, failedPages, duplicateSkipped);
                    }

                    if (strategy == VerificationOutcome.AuthenticationStopped)
                    {
                        return BuildResult(preparation, false, "AI 连接鉴权失败或配置无效，已停止发送。",
                            createdIds, counter.Sent, failedPages, duplicateSkipped);
                    }

                    if (strategy is VerificationOutcome.Merged or VerificationOutcome.Extended)
                    {
                        continue;
                    }

                    if (IsSuppressed(suppressedSets, memberIds))
                    {
                        duplicateSkipped++;
                        continue;
                    }

                    var separate = new ProposedGroup(
                        memberIds.ToHashSet(),
                        coverId,
                        resultGroup.Confidence,
                        resultGroup.Evidence,
                        hasAiCover: true);
                    proposed.Add(separate);
                    var separateCommitted = await CommitGroupAsync(preparation, separate, token).ConfigureAwait(false);
                    if (separateCommitted is null)
                    {
                        separate.Ignored = true;
                        duplicateSkipped++;
                    }
                    else
                    {
                        separate.CandidateId = separateCommitted.Value;
                        createdIds.Add(separateCommitted.Value);
                    }
                }

                ReportProgress(progress, "正在比较候选套图…", pageIndex, groupPages,
                    preparation, failedPages, proposed.Count(g => !g.Ignored), counter.Sent, totalBudget);
            }

            var finalIds = createdIds.Distinct().ToList();
            var overlapping = CountOverlapping(finalIds);
            var error = groupPages > 0 && failedPages == groupPages
                ? $"全部 {failedPages} 个比较页均失败，请检查网络和模型响应后重试。"
                : null;
            return BuildResult(preparation, false, error, finalIds, counter.Sent, failedPages, duplicateSkipped,
                overlapping);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private enum VerificationOutcome
    {
        NotAttempted,
        Extended,
        Merged,
        NotMerged,
        Canceled,
        AuthenticationStopped
    }

    private async Task<VerificationOutcome> TryVerificationMergeAsync(
        AlbumDiscoveryPreparation preparation,
        ProposedGroup existing,
        IReadOnlyList<Guid> pageMembers,
        Guid pageCover,
        AlbumGroupResult resultGroup,
        AiConnectionProfile profile,
        string apiKey,
        CancellationToken token,
        RequestCounter counter,
        int totalBudget,
        List<HashSet<Guid>> suppressedSets,
        List<Guid> createdIds)
    {
        existing.MergeAttempts++;
        if (existing.MergeAttempts > preparation.Budget.MaxVerificationRequests)
        {
            return VerificationOutcome.NotAttempted;
        }

        if (counter.Sent >= totalBudget ||
            counter.Verification >= preparation.Budget.MaxVerificationRequests)
        {
            return VerificationOutcome.NotAttempted;
        }

        var newUnique = pageMembers.Where(id => !existing.Members.Contains(id)).ToList();
        if (newUnique.Count == 0)
        {
            return VerificationOutcome.NotMerged;
        }

        if (newUnique.Count > 7)
        {
            return VerificationOutcome.NotMerged;
        }

        var refs = new List<Guid>();
        if (existing.Members.Contains(existing.CoverId))
        {
            refs.Add(existing.CoverId);
        }

        foreach (var candidate in existing.Members.OrderBy(id => id.ToString(), StringComparer.Ordinal))
        {
            if (refs.Count >= 2)
            {
                break;
            }

            if (!refs.Contains(candidate))
            {
                refs.Add(candidate);
            }
        }

        if (refs.Count < 2)
        {
            return VerificationOutcome.NotMerged;
        }

        var verifyIds = refs.Concat(newUnique).ToList();
        if (!SnapshotIsCurrent(preparation.Snapshot, verifyIds))
        {
            return VerificationOutcome.Canceled;
        }

        var slots = verifyIds
            .Select((id, index) => new AlbumPageSlot(index + 1,
                ResolveCurrentRecord(preparation.Snapshot, id) ?? preparation.Snapshot.Records[id]))
            .ToList();
        var requestId = $"verify-{Guid.NewGuid():N}";
        var cues = new List<string>
        {
            "slots 1 and 2 are already confirmed members of one set; only extend to other slots when the visible set details corroborate them"
        };
        cues.AddRange(BuildRelativeCues(verifyIds, preparation.Links, preparation.Snapshot).Take(6));
        var request = new AlbumGroupingPageRequest(requestId, slots, cues,
            "Verify whether any additional slots belong to the same photo shoot as reference slots 1 and 2. Return a group containing slots 1 and 2 only when supported by visible evidence; otherwise return no group for them.");
        AlbumGroupingPageResult verifyResult;
        try
        {
            counter.Sent++;
            counter.Verification++;
            verifyResult = await _harness.ComparePageAsync(
                    profile, apiKey, request, token,
                    attemptToken => ValidateBeforeAttempt(preparation.Snapshot, verifyIds, profile, apiKey, attemptToken))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return token.IsCancellationRequested
                ? VerificationOutcome.Canceled
                : VerificationOutcome.NotMerged;
        }
        catch (AiRequestException ex) when (ex.Category is AiErrorCategory.Authentication or AiErrorCategory.Configuration)
        {
            return VerificationOutcome.AuthenticationStopped;
        }
        catch (Exception ex) when (ex is AiRequestException or IOException or InvalidDataException)
        {
            return VerificationOutcome.NotMerged;
        }

        var confirmed = verifyResult.Groups
            .Where(g => g.Members.Contains(1) && g.Members.Contains(2) && g.Members.Length >= 3)
            .SelectMany(g => g.Members.Where(n => n > 2).Select(n => verifyIds[n - 1]))
            .Where(newUnique.Contains)
            .Distinct()
            .ToList();
        if (confirmed.Count == 0)
        {
            return VerificationOutcome.NotMerged;
        }

        // Work on a copy. An unsuccessful merge must leave the committed group available.
        var merged = new ProposedGroup(existing.Members.ToHashSet(), existing.CoverId, existing.Confidence,
            existing.Evidence, existing.HasAiCover);
        foreach (var id in confirmed)
        {
            merged.Members.Add(id);
        }

        merged.Evidence = merged.Evidence
            .Concat(resultGroup.Evidence)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        merged.Confidence = Math.Max(merged.Confidence, resultGroup.Confidence);

        // Re-select cover over the full merged group. Failure keeps the previous cover.
        if (counter.Sent < totalBudget)
        {
            Guid? chosen;
            try
            {
                chosen = await TrySelectCoverAsync(
                        preparation.Snapshot, merged.Members.ToList(), profile, apiKey, token,
                        counter, totalBudget, preparation.Budget.MaxCoverSelectionRequests)
                    .ConfigureAwait(false);
            }
            catch (AiRequestException ex) when (ex.Category is AiErrorCategory.Authentication or AiErrorCategory.Configuration)
            {
                return VerificationOutcome.AuthenticationStopped;
            }

            if (chosen is { } selectedCover)
            {
                merged.CoverId = selectedCover;
                merged.HasAiCover = true;
            }
        }

        var previousId = existing.CandidateId;
        var recommitted = await CommitGroupAsync(preparation, merged, token, previousId).ConfigureAwait(false);
        if (recommitted is not { } newId)
        {
            return VerificationOutcome.NotMerged;
        }

        if (previousId is { } oldId)
        {
            createdIds.Remove(oldId);
        }

        existing.Members.UnionWith(confirmed);
        existing.CoverId = merged.CoverId;
        existing.HasAiCover = merged.HasAiCover;
        existing.Confidence = merged.Confidence;
        existing.Evidence = merged.Evidence;
        existing.CandidateId = newId;
        createdIds.Add(newId);

        // If only part of the page group was verified, keep remaining members as a separate
        // explicit candidate; they are never silently attributed to the verified group.
        var remaining = pageMembers.Where(id => !existing.Members.Contains(id)).ToList();
        if (remaining.Count >= 2 && !IsSuppressed(suppressedSets, remaining))
        {
            var leftover = new ProposedGroup(
                remaining.ToHashSet(),
                remaining.Contains(pageCover) ? pageCover : remaining[0],
                0,
                resultGroup.Evidence,
                hasAiCover: false);
            var committed = await CommitGroupAsync(preparation, leftover, token).ConfigureAwait(false);
            if (committed is { } leftoverId)
            {
                leftover.CandidateId = leftoverId;
                createdIds.Add(leftoverId);
            }
        }

        return confirmed.Count == newUnique.Count
            ? VerificationOutcome.Merged
            : VerificationOutcome.Extended;
    }

    private async Task<Guid?> CommitGroupAsync(
        AlbumDiscoveryPreparation preparation,
        ProposedGroup group,
        CancellationToken token,
        Guid? replaceCandidateId = null)
    {
        if (group.CandidateId is { } existingId)
        {
            return existingId;
        }

        var members = group.Members.ToList();
        if (members.Count < 2 || members.Any(id => !preparation.Snapshot.Records.ContainsKey(id)))
        {
            return null;
        }

        if (!SnapshotIsCurrent(preparation.Snapshot, members))
        {
            return null;
        }

        var ordered = AlbumRules.SortCandidateMembers(members.Select(id => preparation.Snapshot.Records[id]).ToList());
        var cover = ordered.Contains(group.CoverId) ? group.CoverId : ordered[0];
        var hasAiCover = group.HasAiCover && ordered.Contains(group.CoverId);
        var evidence = group.Evidence.Length > 0
            ? group.Evidence
            : new[] { AlbumEvidenceCodes.ShotContinuity };

        foreach (var album in _library.Albums)
        {
            if (AlbumRules.SameIdSet(album.ImageIds, ordered))
            {
                return null;
            }
        }

        foreach (var candidate in _library.AlbumCandidates)
        {
            if (AlbumRules.SameIdSet(candidate.ImageIds, ordered))
            {
                return null;
            }
        }

        var candidateModel = new AlbumCandidate(
            Guid.NewGuid(),
            preparation.ScanBatchId,
            ordered,
            cover,
            group.Confidence,
            evidence,
            ordered.Select((id, position) => new AlbumCandidateMember(
                id, position, preparation.Snapshot.Signatures[id])).ToList(),
            DateTimeOffset.UtcNow.UtcTicks)
        {
            HasAiCover = hasAiCover
        };
        try
        {
            var saved = await _library.SaveAlbumCandidatesAsync([candidateModel], token, replaceCandidateId).ConfigureAwait(false);
            if (saved.Count == 0)
            {
                return null;
            }

            var id = saved[0].CandidateId;
            return id;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<Guid?> TrySelectCoverAsync(
        DiscoverySnapshot snapshot,
        IReadOnlyList<Guid> members,
        AiConnectionProfile profile,
        string apiKey,
        CancellationToken token,
        RequestCounter counter,
        int totalBudget,
        int maxCoverRequests)
    {
        if (members.Count < 2 || counter.Sent >= totalBudget || counter.Cover >= maxCoverRequests)
        {
            return null;
        }

        if (!SnapshotIsCurrent(snapshot, members))
        {
            return null;
        }

        var records = new List<ImageRecord>(members.Count);
        foreach (var id in members)
        {
            var record = ResolveCurrentRecord(snapshot, id);
            if (record is null)
            {
                return null;
            }

            records.Add(record);
        }

        // Every round uses the same rules, including the first. A singleton gets a bye.
        var round = records;
        while (round.Count > 1)
        {
            var winners = new List<ImageRecord>();
            foreach (var chunk in round.Chunk(AlbumDiscoveryBudget.MaxImagesPerPage))
            {
                token.ThrowIfCancellationRequested();
                if (chunk.Length == 1)
                {
                    winners.Add(chunk[0]);
                    continue;
                }

                var ids = chunk.Select(r => r.ImageId).ToArray();
                if (counter.Sent >= totalBudget || counter.Cover >= maxCoverRequests ||
                    !SnapshotIsCurrent(snapshot, ids))
                {
                    return null;
                }

                var slots = chunk.Select((r, index) => new AlbumPageSlot(index + 1,
                    ResolveCurrentRecord(snapshot, r.ImageId) ?? r)).ToArray();
                try
                {
                    counter.Sent++;
                    counter.Cover++;
                    var request = new AlbumCoverPageRequest($"cover-{Guid.NewGuid():N}", slots,
                        round == records ? null : "Choose the final cover among page winners.");
                    var result = await _harness.SelectCoverAsync(profile, apiKey, request, token,
                        attemptToken => ValidateBeforeAttempt(snapshot, ids, profile, apiKey, attemptToken))
                        .ConfigureAwait(false);
                    winners.Add(slots[result.Cover - 1].Record);
                }
                catch (AiRequestException ex) when (ex.Category is AiErrorCategory.Authentication or AiErrorCategory.Configuration)
                {
                    throw;
                }
                catch (Exception ex) when (ex is AiRequestException or IOException or InvalidDataException
                                           or UnauthorizedAccessException or NotSupportedException)
                {
                    return null;
                }
            }

            round = winners;
        }

        return round[0].ImageId;
    }

    public async Task<Guid?> SelectAlbumCoverAsync(
        Guid albumId,
        long expectedRevision,
        bool explicitRestoreManualCover,
        AiConnectionProfile profile,
        string apiKey,
        IProgress<AlbumDiscoveryProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        profile = profile.Clone();
        var album = _library.FindAlbum(albumId);
        if (album is null || album.Revision != expectedRevision)
        {
            return null;
        }

        if (!_runGate.Wait(0))
        {
            throw new InvalidOperationException("已有套图识别任务正在运行，请等待完成或先取消。");
        }

        try
        {
            var memberIds = album.ImageIds.ToHashSet();
            var records = _library.Images.Where(i => memberIds.Contains(i.ImageId)).ToDictionary(i => i.ImageId);
            var snapshot = new DiscoverySnapshot(_library.StoreId, _library.StoreRevision,
                records, records.Values.ToDictionary(i => i.ImageId, AlbumRules.SignatureOf));
            if (snapshot.Records.Count != album.ImageIds.Length)
            {
                return null;
            }

            var budget = new AlbumDiscoveryBudget();
            var counter = new RequestCounter();
            progress?.Report(new AlbumDiscoveryProgress(
                "正在请求 AI 选封…", 0, snapshot.Records.Count, snapshot.Records.Count, 0, 0,
                0, 0, 0, budget.MaxCoverSelectionRequests, false));
            Guid? cover;
            try
            {
                cover = await TrySelectCoverAsync(snapshot, album.ImageIds, profile, apiKey,
                    cancellationToken, counter, budget.MaxCoverSelectionRequests, budget.MaxCoverSelectionRequests)
                    .ConfigureAwait(false);
            }
            catch (AiRequestException ex) when (ex.Category is AiErrorCategory.Authentication or AiErrorCategory.Configuration)
            {
                progress?.Report(new AlbumDiscoveryProgress(
                    ex.Message, 0, snapshot.Records.Count, snapshot.Records.Count, 0, 0,
                    0, 0, counter.Sent, budget.MaxCoverSelectionRequests, false));
                return null;
            }

            if (cover is null)
            {
                return null;
            }

            var applied = await _library.ApplyAiAlbumCoverAsync(
                albumId, cover.Value, expectedRevision, explicitRestoreManualCover, cancellationToken, snapshot.Signatures)
                .ConfigureAwait(false);
            return applied.Succeeded ? cover : null;
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task ValidateBeforeAttempt(DiscoverySnapshot snapshot, IEnumerable<Guid> ids,
        AiConnectionProfile profile, string apiKey, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!SnapshotIsCurrent(snapshot, ids))
        {
            throw new OperationCanceledException("范围图片或图库数据区已变化，任务停止发送。", token);
        }

        if (_isConnectionCurrent is not null &&
            !await _isConnectionCurrent(AiExecutionBinding.ForProfile(profile), apiKey, token).ConfigureAwait(false))
        {
            throw new AiRequestException(AiErrorCategory.Configuration, "模型连接、凭据或暂停状态已变化，任务停止发送。");
        }

        token.ThrowIfCancellationRequested();
    }

    private bool SnapshotIsCurrent(DiscoverySnapshot snapshot, IEnumerable<Guid> ids)
        => ids.All(id => ResolveCurrentRecord(snapshot, id) is { } current && AlbumRules.FileMatches(current, out _));

    private ImageRecord? ResolveCurrentRecord(DiscoverySnapshot snapshot, Guid id)
    {
        if (_library.StoreId != snapshot.StoreId || !snapshot.Records.TryGetValue(id, out var expected))
        {
            return null;
        }

        var actual = _library.FindIndexedImage(id);
        return actual is not null && actual.FileSize == expected.FileSize &&
               actual.ModifiedUtcTicks == expected.ModifiedUtcTicks ? actual : null;
    }

    private AlbumDiscoveryResult BuildResult(
        AlbumDiscoveryPreparation preparation,
        bool cancelled,
        string? error,
        IReadOnlyList<Guid> createdIds,
        int requestsSent,
        int failedPages,
        int duplicateSkipped,
        int? overlapping = null)
    {
        var finalIds = createdIds.Distinct().ToList();
        return new AlbumDiscoveryResult(
            preparation.ScanBatchId,
            preparation.ScopeCount,
            preparation.ReadableCount,
            preparation.SkippedCount,
            preparation.UnmatchedCount,
            failedPages,
            requestsSent,
            finalIds.Count,
            duplicateSkipped,
            overlapping ?? CountOverlapping(finalIds),
            finalIds,
            cancelled,
            error);
    }

    private int CountOverlapping(IReadOnlyList<Guid> candidateIds)
    {
        if (candidateIds.Count == 0)
        {
            return 0;
        }

        var albums = _library.Albums;
        var candidates = _library.AlbumCandidates.Where(c => candidateIds.Contains(c.CandidateId)).ToList();
        var count = 0;
        foreach (var candidate in candidates)
        {
            if (albums.Any(a => a.ImageIds.Any(candidate.ImageIds.Contains)))
            {
                count++;
            }
        }

        return count;
    }

    private static void ReportProgress(
        IProgress<AlbumDiscoveryProgress>? progress,
        string phase,
        int processed,
        int total,
        AlbumDiscoveryPreparation preparation,
        int failed,
        int candidates,
        int requests,
        int budget)
    {
        progress?.Report(new AlbumDiscoveryProgress(
            phase, processed, total, preparation.ReadableCount, preparation.SkippedCount,
            preparation.UnmatchedCount, failed, candidates, requests, budget, false));
    }

    private static bool IsSuppressed(List<HashSet<Guid>> suppressed, IReadOnlyCollection<Guid> ids)
        => suppressed.Any(set => set.Count == ids.Count && ids.All(set.Contains));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _harness.Dispose();
            // An in-flight operation may still release the gate after cancellation.
        }
    }
}

public sealed class AlbumDiscoveryPreparation
{
    internal AlbumDiscoveryPreparation(
        string scanBatchId,
        DiscoverySnapshot snapshot,
        Dictionary<Guid, LocalFeature> features,
        Dictionary<Guid, Dictionary<Guid, NeighborLink>> links,
        List<PlannedPage> pages,
        int scopeCount,
        int readableCount,
        int skippedCount,
        int unmatchedCount,
        AlbumDiscoveryBudget budget)
    {
        ScanBatchId = scanBatchId;
        Snapshot = snapshot;
        Features = features;
        Links = links;
        Pages = pages;
        ScopeCount = scopeCount;
        ReadableCount = readableCount;
        SkippedCount = skippedCount;
        UnmatchedCount = unmatchedCount;
        Budget = budget;
    }

    public string ScanBatchId { get; }
    public Guid StoreId => Snapshot.StoreId;
    public int ScopeCount { get; }
    public int ReadableCount { get; }
    public int SkippedCount { get; }
    public int UnmatchedCount { get; }
    public int PlannedGroupPages => Pages.Count;
    public int PlannedWarmupRequests => Pages.Count;
    public int MaxRateLimitRetriesPerRequest => AlbumDiscoveryBudget.MaxRateLimitRetriesPerRequest;
    public int RequestBudget => Budget.TotalRequestBudget;
    public AlbumDiscoveryBudget Budget { get; }
    public IReadOnlyList<Guid> ScopeImageIds => Snapshot.Records.Keys.OrderBy(id => id).ToArray();
    public IReadOnlyList<AlbumDiscoveryPagePreview> PagePreviews => Pages
        .Select((p, index) => new AlbumDiscoveryPagePreview(index + 1, p.ImageIds.Count,
            "本地初筛建议页"))
        .ToArray();

    internal DiscoverySnapshot Snapshot { get; }
    internal Dictionary<Guid, LocalFeature> Features { get; }
    internal Dictionary<Guid, Dictionary<Guid, NeighborLink>> Links { get; }
    internal List<PlannedPage> Pages { get; }
}

internal sealed class RequestCounter
{
    public int Sent { get; set; }
    public int Verification { get; set; }
    public int Cover { get; set; }
}

internal sealed record DiscoverySnapshot(
    Guid StoreId,
    long LibraryRevision,
    Dictionary<Guid, ImageRecord> Records,
    Dictionary<Guid, string> Signatures);

internal sealed class NeighborLink
{
    public HashSet<string> Channels { get; } = new(StringComparer.Ordinal);
    public double Score { get; set; }
}

internal sealed class LocalFeature
{
    public bool Readable { get; init; }
    public double[] GridColors { get; init; } = Array.Empty<double>();
    public ulong DHash { get; init; }
    public double AverageR { get; init; }
    public double AverageG { get; init; }
    public double AverageB { get; init; }
}

internal sealed class PlannedPage
{
    public PlannedPage(List<Guid> imageIds)
    {
        ImageIds = imageIds;
    }

    public List<Guid> ImageIds { get; }
}

internal sealed class ProposedGroup
{
    public ProposedGroup(HashSet<Guid> members, Guid coverId, double confidence, string[] evidence, bool hasAiCover)
    {
        Members = members;
        CoverId = coverId;
        Confidence = confidence;
        Evidence = evidence;
        HasAiCover = hasAiCover;
    }

    public HashSet<Guid> Members { get; }
    public Guid CoverId { get; set; }
    public double Confidence { get; set; }
    public string[] Evidence { get; set; }
    public bool HasAiCover { get; set; }
    public Guid? CandidateId { get; set; }
    public bool Ignored { get; set; }
    public int MergeAttempts { get; set; }
}
