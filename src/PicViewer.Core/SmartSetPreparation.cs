using System.IO;
using System.Net.Http;
using PicViewer.Core.Models;

namespace PicViewer.Core;

/// <summary>Uses the local discovery planner without starting a scan or creating album suggestions.</summary>
internal sealed class SmartSetPreparation : IDisposable
{
    private readonly LibraryService _library;
    private readonly AiTagQueueService _queue;
    private readonly SmartSetHarness _screening;
    private readonly AlbumDiscoveryHarness _album;
    private readonly AiSetBatchBudget _budget;

    public SmartSetPreparation(LibraryService library, AiTagQueueService queue, HttpClient? httpClient = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null, AiSetBatchBudget? budget = null,
        int maxRetries = AiApiTransport.DefaultMaxRateLimitRetries)
    {
        _library = library;
        _queue = queue;
        _budget = budget ?? new AiSetBatchBudget();
        _screening = new SmartSetHarness(httpClient, delay, maxRetries);
        _album = new AlbumDiscoveryHarness(httpClient, delay, maxRetries);
    }

    public async Task<IReadOnlyList<AiSetPreparedGroup>> PrepareAsync(
        AiSetPreparationWork work, AiConnectionProfile profile, string apiKey,
        Func<bool> canSend, CancellationToken token)
    {
        var binding = AiExecutionBinding.ForProfile(profile);
        var records = new Dictionary<Guid, ImageRecord>();
        foreach (var (id, stage) in work.Stages)
        {
            token.ThrowIfCancellationRequested();
            if (_library.FindIndexedImage(id) is { } image && AiImageVersion.Matches(image, stage.ImageVersion)
                && AiImageVersion.MatchesDisk(image))
                records[id] = image;
        }
        if (records.Count < 2) return [];

        var retries = work.Batch.PreparationRetries;
        Func<CancellationToken, Task> Guard(List<AlbumPageSlot> slots, bool screening)
        {
            var attempts = 0;
            return async ct =>
            {
                await _queue.ValidateSetPageAsync(work, binding, slots, ct).ConfigureAwait(false);
                if (!canSend()) throw new AiSubmissionStoppedException("套图连接已变化或暂停。");
                ct.ThrowIfCancellationRequested();
                if (attempts++ > 0) retries++;
                _library.Store.RecordSetAttempt(work.Batch.BatchId, screening, retries, DateTimeOffset.UtcNow.UtcTicks);
            };
        }

        List<AlbumPageSlot> Slots(IEnumerable<Guid> ids) =>
            ids.Select((id, index) => new AlbumPageSlot(index + 1, records[id])).ToList();

        using var local = new AlbumDiscoveryService(_library);
        var albums = _library.Albums.ToList();
        var references = albums.Select(a => (Album: a, Refs: a.ImageIds.Prepend(a.CoverImageId)
            .Distinct().Take(_budget.MaxReferenceImagesPerAlbum).ToArray())).ToList();
        // References outside the batch may nominate matches by local title or release only.
        // They never enter records, slots or the set of writable operations.
        var signals = local.ReadSignals(records.Keys.Concat(references.SelectMany(a => a.Refs)).Distinct());
        var unknown = records.Keys.Where(id => signals[id].Kind is null)
            .OrderBy(id => records[id].FileName, NaturalStringComparer.Instance).ThenBy(id => id);
        foreach (var chunk in unknown.Chunk(AiSetBatchBudget.MaxImagesPerPage).Take(_budget.MaxScreeningPages))
        {
            token.ThrowIfCancellationRequested();
            var slots = Slots(chunk);
            try
            {
                var result = await _screening.ScreenPageAsync(profile, apiKey, $"smart-screen-{Guid.NewGuid():N}",
                    slots, token, Guard(slots, true)).ConfigureAwait(false);
                for (var i = 0; i < chunk.Length; i++)
                {
                    var hint = result[i];
                    if (hint.Confidence < AiTagScope.SmartConfidenceThreshold ||
                        !AiSetScreenKinds.TryParse(hint.Kind, out var kind)) continue;
                    var signal = signals[chunk[i]];
                    signal.Kind = AiSetScreenKinds.ToAlbumKind(kind);
                    if (signal.Titles.Count == 0 && !string.IsNullOrWhiteSpace(hint.Work))
                        signal.Titles.Add(hint.Work);
                }
            }
            catch (Exception ex) when (IsPageFailure(ex))
            {
                _library.Store.IncrementAiSetBatchFallback(work.Batch.BatchId, DateTimeOffset.UtcNow.UtcTicks);
            }
        }

        var features = new Dictionary<Guid, LocalFeature>();
        foreach (var operation in work.Operations)
        {
            token.ThrowIfCancellationRequested();
            var id = operation.ImageId;
            if (!records.TryGetValue(id, out var record)) continue;
            var signal = signals[id];
            // Unverified CGs go through the normal, individually authorized source checks.
            // A portrait without a checkable provenance field has no safely shareable target.
            if (signal.Kind is null or AlbumSignals.Excluded ||
                signal.Kind == AlbumEvidenceCodes.OfficialCg && signal.Releases.Count == 0 ||
                signal.Kind == AlbumEvidenceCodes.PortraitShoot && !operation.SmartRecheckSourcePlatform)
                continue;
            var feature = AlbumDiscoveryService.ExtractFeature(record, signal);
            if (feature.Readable) features[id] = feature;
        }
        if (features.Count < 2) return [];

        var budget = new AlbumDiscoveryBudget(MaxGroupPages: _budget.MaxComparisonPages);
        var inputs = features.Keys.Select(id => records[id]).ToList();
        var links = local.BuildLinks(inputs, features, features.Keys.ToList(), budget, token);
        var pages = 0;
        var groups = new List<AiSetPreparedGroup>();
        var matched = new HashSet<Guid>();
        var seen = new HashSet<string>();

        async Task CompareAsync(IEnumerable<Guid> candidates, HashSet<Guid>? referencesOnPage = null)
        {
            var ids = candidates.Distinct().Where(id => !matched.Contains(id)).ToList();
            if (ids.Count < 2 || pages >= _budget.MaxComparisonPages ||
                !seen.Add(string.Join(",", ids.Order()))) return;
            var slots = Slots(ids);
            var cues = new List<string>();
            if (referencesOnPage is not null)
                cues.Add($"The first {ids.Count(referencesOnPage.Contains)} slots are existing album references. Link only visually verified additions.");
            if (signals[ids[0]].Kind == AlbumEvidenceCodes.OfficialCg &&
                AlbumDiscoveryService.SupportsGroup(ids, AlbumEvidenceCodes.OfficialCg, features))
                cues.Add("All slots share one verified official CG set release.");
            var request = new AlbumGroupingPageRequest($"smart-set-{Guid.NewGuid():N}", slots, cues,
                "Temporary research groups only. Omit uncertain matches.");
            AlbumGroupingPageResult result;
            try
            {
                pages++;
                result = await _album.ComparePageAsync(profile, apiKey, request, token,
                    Guard(slots, false), includeThinking: false).ConfigureAwait(false);
                await _queue.ValidateSetPageAsync(work, binding, slots, token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsPageFailure(ex))
            {
                _library.Store.IncrementAiSetBatchFallback(work.Batch.BatchId, DateTimeOffset.UtcNow.UtcTicks);
                return;
            }

            foreach (var proposal in result.Groups)
            {
                if (proposal.Confidence < AiTagScope.SmartConfidenceThreshold) continue;
                var kind = proposal.Evidence.Single(AlbumEvidenceCodes.IsGroupKind);
                var members = proposal.Members.Select(n => ids[n - 1]).ToList();
                if (referencesOnPage is not null && (!members.Any(referencesOnPage.Contains) ||
                    members.All(referencesOnPage.Contains))) continue;
                if (!AlbumDiscoveryService.SupportsGroup(members, kind, features,
                        requireSameWork: kind == AlbumEvidenceCodes.IllustrationVariant)) continue;
                // Never transfer evidence along AB -> BC. Only directly compared members share a group.
                var cover = ids[proposal.Cover - 1];
                groups.Add(new AiSetPreparedGroup(kind, members.OrderByDescending(id => id == cover).ToList(),
                    proposal.Evidence));
                matched.UnionWith(members);
            }
        }

        // Build bounded local lookups once. Never compare every pair of batch members.
        var assigned = albums.SelectMany(a => a.ImageIds).ToHashSet();
        var byReference = references.SelectMany(a => a.Refs.Select(id => (id, a.Album.AlbumId)))
            .ToLookup(x => x.id, x => x.AlbumId);
        IEnumerable<string> Keys(Guid id) => signals[id].Releases.Select(url => "r:" + url)
            .Concat(signals[id].Titles.Select(title => "t:" + title.ToUpperInvariant()));
        var byKey = references.SelectMany(a => a.Refs.SelectMany(Keys)
            .Select(key => (key, a.Album.AlbumId))).ToLookup(x => x.key, x => x.AlbumId);
        var nominations = new Dictionary<Guid, List<Guid>>();
        var ambiguous = new HashSet<Guid>();
        foreach (var id in features.Keys.Where(id => !assigned.Contains(id)))
        {
            token.ThrowIfCancellationRequested();
            var nearby = links.TryGetValue(id, out var neighbours)
                ? neighbours.OrderByDescending(p => p.Value.Score).SelectMany(p => byReference[p.Key])
                : Enumerable.Empty<Guid>();
            var matches = Keys(id).SelectMany(key => byKey[key]).Concat(nearby)
                .Distinct().Take(_budget.MaxReferenceAlbumsPerImage).ToList();
            if (matches.Count > 1)
            {
                ambiguous.Add(id);
                continue;
            }
            if (matches.Count == 1)
            {
                if (!nominations.TryGetValue(matches[0], out var list)) nominations[matches[0]] = list = [];
                list.Add(id);
            }
        }

        foreach (var (album, refs) in references)
        {
            if (pages >= _budget.MaxComparisonPages) break;
            token.ThrowIfCancellationRequested();
            var additions = nominations.GetValueOrDefault(album.AlbumId) ?? [];
            var existing = album.ImageIds.Where(features.ContainsKey).ToList();
            foreach (var kind in existing.Concat(additions).GroupBy(id => signals[id].Kind))
            {
                var authorized = refs.Where(id => features.ContainsKey(id) && signals[id].Kind == kind.Key)
                    .Where(id => !matched.Contains(id)).ToHashSet();
                var fresh = kind.Where(id => !assigned.Contains(id)).ToList();
                if (fresh.Count > 0)
                    await CompareAsync(authorized.Concat(fresh).Take(AiSetBatchBudget.MaxImagesPerPage),
                        authorized.Count == 0 ? null : authorized).ConfigureAwait(false);
                foreach (var chunk in kind.Where(assigned.Contains).Chunk(AiSetBatchBudget.MaxImagesPerPage))
                    await CompareAsync(chunk).ConfigureAwait(false);
            }
        }

        foreach (var kind in features.Keys.Where(id => !matched.Contains(id) && !assigned.Contains(id) &&
                     !ambiguous.Contains(id)).GroupBy(id => signals[id].Kind))
        {
            if (pages >= _budget.MaxComparisonPages) break;
            var available = kind.ToHashSet();
            var localLinks = links.Where(p => available.Contains(p.Key)).ToDictionary(p => p.Key,
                p => p.Value.Where(item => available.Contains(item.Key)).ToDictionary());
            foreach (var page in AlbumDiscoveryService.PlanPages(inputs, features, kind.ToList(), localLinks,
                         budget with { MaxGroupPages = _budget.MaxComparisonPages - pages }, token))
                await CompareAsync(page.ImageIds).ConfigureAwait(false);
        }
        return groups;
    }

    private static bool IsPageFailure(Exception ex) => ex is InvalidDataException or IOException or
        UnauthorizedAccessException or AiRequestException { Category: not (AiErrorCategory.Authentication
            or AiErrorCategory.Configuration or AiErrorCategory.RateLimited) };

    public void Dispose()
    {
        _screening.Dispose();
        _album.Dispose();
    }
}
