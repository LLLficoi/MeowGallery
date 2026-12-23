using PicViewer.Core.Models;
using static PicViewer.Core.Models.AlbumEvidenceCodes;

namespace PicViewer.Core;

public sealed partial class AlbumDiscoveryService
{
    private const double MinimumReleaseConfidence = 0.90;
    private const double MinimumEdgeAlignment = 0.78;
    private const double MaximumAspectRatioChange = 1.06;

    internal Dictionary<Guid, AlbumSignals> ReadSignals(IEnumerable<Guid> ids)
    {
        var signals = ids.ToDictionary(id => id, _ => new AlbumSignals());
        var library = _library.TagLibrary;
        if (library.FindType("content") is { IsOpen: false } content)
        {
            foreach (var row in _library.TagAssignments)
            {
                if (row.TypeId != content.TypeId || !signals.TryGetValue(row.ImageId, out var image) ||
                    TagLibraryRules.IsAssignmentExpired(library, row))
                    continue;

                var kind = content.FindValue(row.ValueId)?.Key.ToLowerInvariant() switch
                {
                    "photo" => PortraitShoot,
                    "illustration" => IllustrationVariant,
                    "game_screenshot" => SameGame,
                    "game_cg" => OfficialCg,
                    "comic" => SameComic,
                    _ => AlbumSignals.Excluded
                };
                image.Kind = image.Kind is null || image.Kind == kind ? kind : AlbumSignals.Excluded;
            }
        }

        var ip = library.FindType("ip")?.TypeId;
        var official = library.FindType("official_cg_url")?.TypeId;
        var unverified = _library.UnverifiedTags.Select(t => (t.ImageId, t.TypeId)).ToHashSet();
        foreach (var row in _library.OpenTagAssignments)
        {
            if ((row.TypeId != ip && row.TypeId != official) || row.IsNone ||
                !signals.TryGetValue(row.ImageId, out var image) ||
                (!row.IsManual && unverified.Contains((row.ImageId, row.TypeId))) ||
                TagLibraryRules.IsOpenAssignmentExpired(library, row))
                continue;

            if (row.TypeId == ip)
            {
                if (row.IsManual || row.Confidence >= AiTagScope.SmartConfidenceThreshold)
                    image.Titles.Add(row.Value.Trim());
            }
            else if ((row.IsManual || row.Confidence >= MinimumReleaseConfidence) &&
                     OpenTagRules.IsValidSource("official_cg_url", row.Value))
            {
                // URI normalizes the host. Path, query and fragment can all distinguish releases.
                image.Releases.Add(new Uri(row.Value).AbsoluteUri);
            }
        }

        return signals;
    }

    private static bool CanCompare(LocalFeature a, LocalFeature b)
    {
        var left = a.Signals;
        var right = b.Signals;
        if (left.Kind != null && right.Kind != null && left.Kind != right.Kind) return false;
        var kind = left.Kind ?? right.Kind;
        return kind switch
        {
            AlbumSignals.Excluded => false,
            IllustrationVariant => SameComposition(a, b),
            OfficialCg => left.Releases.Overlaps(right.Releases),
            SameGame or SameComic => left.Titles.Count == 0 || right.Titles.Count == 0 ||
                                     left.Titles.Overlaps(right.Titles),
            _ => true
        };
    }

    // Apply to complete groups, including the union after verification. Pairwise aliases
    // or shared neighbours do not prove there is one title/release for the entire set.
    internal static bool SupportsGroup(IReadOnlyList<Guid> ids, string kind,
        Dictionary<Guid, LocalFeature> features, Dictionary<Guid, AlbumSignals>? current = null, bool requireSameWork = false)
    {
        HashSet<string>? common = null;
        for (var i = 0; i < ids.Count; i++)
        {
            var feature = features[ids[i]];
            var image = current is null ? feature.Signals : current[ids[i]];
            if (image.Kind != null && image.Kind != kind) return false;
            if (kind == IllustrationVariant)
            {
                for (var j = 0; j < i; j++)
                    if (!SameComposition(feature, features[ids[j]])) return false;
            }

            if (requireSameWork || kind is SameGame or SameComic or OfficialCg)
            {
                var values = kind == OfficialCg ? image.Releases : image.Titles;
                if (kind != OfficialCg && values.Count == 0) continue;
                if (common is null) common = new HashSet<string>(values, values.Comparer);
                else common.IntersectWith(values);
                if (common.Count == 0) return false;
            }
        }

        return ids.Count >= 2;
    }

    // Average luminance before measuring edges so texture and palette changes have less
    // influence than the positions of silhouettes. Cap strong edges to limit local edits.
    private const int GridSide = 16;

    private static float[] CompositionEdges(byte[] bgra, int width, int height)
    {
        Span<int> sums = stackalloc int[GridSide * GridSide];
        Span<int> counts = stackalloc int[GridSide * GridSide];
        sums.Clear();
        counts.Clear();
        for (var y = 0; y < height; y++)
        for (var x = 0; x < width; x++)
        {
            var cell = (y * GridSide / height) * GridSide + x * GridSide / width;
            var offset = (y * width + x) * 4;
            sums[cell] += (bgra[offset] + 2 * bgra[offset + 1] + bgra[offset + 2]) / 4;
            counts[cell]++;
        }

        for (var i = 0; i < sums.Length; i++) sums[i] /= Math.Max(1, counts[i]);
        var edges = new float[2 * sums.Length];
        for (var i = 0; i < sums.Length; i++)
        {
            if (i % GridSide != 0) edges[2 * i] = Math.Clamp(sums[i] - sums[i - 1], -48, 48);
            if (i >= GridSide) edges[2 * i + 1] = Math.Clamp(sums[i] - sums[i - GridSide], -48, 48);
        }

        return edges;
    }

    private static bool SameComposition(LocalFeature a, LocalFeature b)
    {
        if (a.Edges.Length == 0 || a.Edges.Length != b.Edges.Length) return false;
        if (Math.Max(a.Aspect, b.Aspect) > MaximumAspectRatioChange * Math.Min(a.Aspect, b.Aspect)) return false;
        double aligned = 0, energyA = 0, energyB = 0;
        for (var i = 0; i < a.Edges.Length; i += 2)
        {
            var ax = a.Edges[i];
            var ay = a.Edges[i + 1];
            var bx = b.Edges[i];
            var by = b.Edges[i + 1];
            aligned += Math.Abs(ax * bx + ay * by);
            energyA += ax * ax + ay * ay;
            energyB += bx * bx + by * by;
        }

        // Blank images have no usable layout. Compare gradient directions irrespective
        // of contrast polarity so recolouring and even contrast reversal are allowed.
        return Math.Min(energyA, energyB) >= 4096 && aligned >= MinimumEdgeAlignment * Math.Sqrt(energyA * energyB);
    }
}

internal sealed class AlbumSignals
{
    public const string Excluded = "excluded";
    public string? Kind { get; set; } // null = no active content tag, require explicit visual classification
    public HashSet<string> Titles { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Releases { get; } = new(StringComparer.Ordinal);
}
