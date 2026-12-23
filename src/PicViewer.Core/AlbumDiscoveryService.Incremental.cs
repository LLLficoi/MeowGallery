using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed partial class AlbumDiscoveryService
{
    private bool PageMembershipIsCurrent(PlannedPage page, IEnumerable<Guid> ids)
    {
        if (page.Target is { } target && _library.FindAlbum(target.AlbumId)?.Revision != target.Revision)
            return false;
        return _library.GetOverlappingAlbums(ids.Skip(page.ReferenceCount).ToArray()).Count == 0;
    }

    private static List<PlannedPage> PlanIncrementalPages(
        IReadOnlyList<ImageRecord> records, Dictionary<Guid, LocalFeature> features,
        List<Guid> unassigned, IReadOnlyList<PhotoAlbum> albums,
        Dictionary<Guid, Dictionary<Guid, NeighborLink>> links, AlbumDiscoveryBudget budget,
        CancellationToken token)
    {
        if (albums.Count == 0) return PlanPages(records, features, unassigned, links, budget, token);
        var pages = new List<PlannedPage>();
        var available = unassigned.ToHashSet();
        var references = albums.Select(a => (Album: a, Ids: ReferenceIds(a)
            .Where(id => features.TryGetValue(id, out var f) && f.Readable).ToArray()))
            .Where(item => item.Ids.Length > 0).ToList();
        var plans = new List<(int Rank, double Score, Guid ImageId, PhotoAlbum Album, Guid[] Refs)>();
        foreach (var id in unassigned)
        {
            token.ThrowIfCancellationRequested();
            var matches = new List<(double Score, PhotoAlbum Album, Guid[] Refs)>();
            var image = features[id];
            links.TryGetValue(id, out var neighbours);
            foreach (var (album, refs) in references)
            {
                var score = double.NegativeInfinity;
                foreach (var reference in refs)
                {
                    var sample = features[reference];
                    if (!CanCompare(image, sample)) continue;
                    var weight = neighbours?.GetValueOrDefault(reference)?.Score ?? 0;
                    if (image.Signals.Titles.Overlaps(sample.Signals.Titles)) weight += 3;
                    if (image.Signals.Releases.Overlaps(sample.Signals.Releases)) weight += 6;
                    score = Math.Max(score, weight + 1 - VisualDistance(image, sample));
                }

                if (double.IsFinite(score)) matches.Add((score, album, refs));
            }

            // Give each image its best match before any second-choice comparison.
            var rank = 0;
            foreach (var match in matches.OrderByDescending(m => m.Score).Take(3))
                plans.Add((rank++, match.Score, id, match.Album, match.Refs));
        }

        foreach (var batch in plans.OrderBy(m => m.Rank).ThenByDescending(m => m.Score)
                     .GroupBy(m => (m.Rank, m.Album.AlbumId)))
        {
            var first = batch.First();
            foreach (var chunk in batch.Chunk(AlbumDiscoveryBudget.MaxImagesPerPage - first.Refs.Length))
            {
                if (pages.Count >= budget.MaxGroupPages) return pages;
                pages.Add(new PlannedPage([.. first.Refs, .. chunk.Select(m => m.ImageId)])
                {
                    Target = first.Album,
                    ReferenceCount = first.Refs.Length
                });
            }
        }

        if (pages.Count < budget.MaxGroupPages && unassigned.Count >= 2)
        {
            var freeLinks = links.Where(pair => available.Contains(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value.Where(p => available.Contains(p.Key))
                    .ToDictionary(p => p.Key, p => p.Value));
            pages.AddRange(PlanPages(records, features, unassigned, freeLinks,
                budget with { MaxGroupPages = budget.MaxGroupPages - pages.Count }, token));
        }

        return pages;
    }

    private static IEnumerable<Guid> ReferenceIds(PhotoAlbum album) =>
        new[] { album.CoverImageId, album.ImageIds.First(id => id != album.CoverImageId) };

    private async Task<Guid?> SaveAdditionAsync(AlbumDiscoveryPreparation preparation,
        PhotoAlbum album, List<Guid> additions, AlbumGroupResult result, CancellationToken token)
    {
        if (additions.Count == 0 || _library.FindAlbum(album.AlbumId)?.Revision != album.Revision)
            return null;

        var group = new ProposedGroup(additions.ToHashSet(), additions[0], result.Confidence,
            result.Evidence, hasAiCover: false);
        return await CommitGroupAsync(preparation, group, token, target: album).ConfigureAwait(false);
    }
}
