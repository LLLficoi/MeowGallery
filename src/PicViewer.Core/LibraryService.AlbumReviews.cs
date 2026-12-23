using System.Collections.Immutable;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed partial class LibraryService
{
    // Keep original rows until the user decides. Components include chains across
    // multiple scans and disjoint batches of additions to the same album revision.
    private static ImmutableList<AlbumCandidate> ConsolidateReviews(IEnumerable<AlbumCandidate> source)
    {
        var rows = source.ToArray();
        var parent = Enumerable.Range(0, rows.Length).ToArray();
        var byImage = new Dictionary<Guid, int>();
        var byTarget = new Dictionary<(Guid, long?), int>();

        int Root(int i)
        {
            while (parent[i] != i)
            {
                parent[i] = parent[parent[i]];
                i = parent[i];
            }
            return i;
        }

        void Connect<TKey>(Dictionary<TKey, int> map, TKey key, int i) where TKey : notnull
        {
            if (!map.TryAdd(key, i)) parent[Root(i)] = Root(map[key]);
        }

        for (var i = 0; i < rows.Length; i++)
        {
            foreach (var id in rows[i].ImageIds) Connect(byImage, id, i);
            if (rows[i].TargetAlbumId is { } target) Connect(byTarget, (target, rows[i].TargetRevision), i);
        }

        return Enumerable.Range(0, rows.Length).GroupBy(Root).Select(indices =>
        {
            var parts = indices.Select(i => rows[i]).ToList();
            var first = parts[0];
            if (parts.Count == 1) return first;
            var target = parts.FirstOrDefault(p => p.IsAddition);
            var members = parts.SelectMany(p => p.Members).DistinctBy(m => m.ImageId)
                .Select((m, i) => m with { Position = i }).ToArray();
            var cover = parts.FirstOrDefault(p => p.HasAiCover) ?? first;
            return first with
            {
                SourceIds = parts.SelectMany(p => p.SourceIds).ToArray(),
                ImageIds = members.Select(m => m.ImageId).ToArray(),
                Members = members,
                Confidence = parts.Min(p => p.Confidence),
                Evidence = parts.SelectMany(p => p.Evidence).Distinct().ToArray(),
                SuggestedCoverImageId = cover.SuggestedCoverImageId,
                HasAiCover = target is null && cover.HasAiCover,
                TargetAlbumId = target?.TargetAlbumId,
                TargetRevision = target?.TargetRevision
            };
        }).ToImmutableList();
    }

    // Older scans stored full sets. Project only the unassigned portion when a
    // single album owns the overlap. Never guess between independent manual albums.
    public AlbumCandidate? FindReviewCandidate(Guid id)
    {
        var candidate = FindAlbumCandidate(id);
        if (candidate is null) return null;
        var overlaps = GetOverlappingAlbums(candidate.ImageIds);
        if (overlaps.Count == 0) return candidate;
        if (overlaps.Count != 1 || (candidate.IsAddition && candidate.TargetAlbumId != overlaps[0].AlbumId))
            return null;
        var target = overlaps[0];
        var additions = candidate.ImageIds.Except(target.ImageIds).ToArray();
        if (additions.Length == 0) return null;
        return candidate with
        {
            TargetAlbumId = target.AlbumId,
            TargetRevision = candidate.TargetRevision ?? target.Revision,
            ImageIds = additions,
            Members = candidate.Members.Where(m => additions.Contains(m.ImageId))
                .Select((m, i) => m with { Position = i }).ToArray(),
            SuggestedCoverImageId = additions[0],
            HasAiCover = false
        };
    }
}
