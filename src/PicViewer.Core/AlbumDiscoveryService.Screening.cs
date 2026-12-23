using System.IO;
using System.Numerics;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PicViewer.Core.Imaging;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed partial class AlbumDiscoveryService
{
    private static readonly Regex TrailingDigitsRegex = new(@"^(.*?)(\d+)$", RegexOptions.Compiled);

    internal static LocalFeature ExtractFeature(ImageRecord record, AlbumSignals signals)
    {
        try
        {
            var decoded = ImageDecodeHelper.DecodeOriented(record, 96, verifySignature: true);
            BitmapSource bgra = decoded.Format == PixelFormats.Bgra32
                ? decoded
                : new FormatConvertedBitmap(decoded, PixelFormats.Bgra32, null, 0);
            var width = bgra.PixelWidth;
            var height = bgra.PixelHeight;
            if (width <= 0 || height <= 0)
            {
                return new LocalFeature { Signals = signals, Readable = false };
            }

            var stride = width * 4;
            var pixels = new byte[height * stride];
            bgra.CopyPixels(pixels, stride, 0);

            // 4x4 average color grid for retrieval, plus a 9x8 grayscale difference hash.
            var grid = new double[48];
            var cellWidth = Math.Max(1, width / 4);
            var cellHeight = Math.Max(1, height / 4);
            for (var gy = 0; gy < 4; gy++)
            {
                for (var gx = 0; gx < 4; gx++)
                {
                    long sumB = 0, sumG = 0, sumR = 0;
                    long count = 0;
                    var y0 = gy * cellHeight;
                    var y1 = gy == 3 ? height : Math.Min(height, (gy + 1) * cellHeight);
                    var x0 = gx * cellWidth;
                    var x1 = gx == 3 ? width : Math.Min(width, (gx + 1) * cellWidth);
                    for (var y = y0; y < y1; y += 2)
                    {
                        var rowOffset = y * stride;
                        for (var x = x0; x < x1; x += 2)
                        {
                            var offset = rowOffset + x * 4;
                            sumB += pixels[offset];
                            sumG += pixels[offset + 1];
                            sumR += pixels[offset + 2];
                            count++;
                        }
                    }

                    if (count == 0)
                    {
                        count = 1;
                    }

                    var idx = (gy * 4 + gx) * 3;
                    grid[idx] = (double)sumR / count;
                    grid[idx + 1] = (double)sumG / count;
                    grid[idx + 2] = (double)sumB / count;
                }
            }

            var gray = new double[9 * 8];
            for (var gy = 0; gy < 8; gy++)
            {
                var y0 = gy * height / 8;
                var y1 = Math.Max(y0 + 1, (gy + 1) * height / 8);
                for (var gx = 0; gx < 9; gx++)
                {
                    var x0 = gx * width / 9;
                    var x1 = Math.Max(x0 + 1, (gx + 1) * width / 9);
                    double sum = 0;
                    long count = 0;
                    for (var y = y0; y < y1 && y < height; y += 2)
                    {
                        var rowOffset = y * stride;
                        for (var x = x0; x < x1 && x < width; x += 2)
                        {
                            var offset = rowOffset + x * 4;
                            sum += 0.114 * pixels[offset] + 0.587 * pixels[offset + 1] + 0.299 * pixels[offset + 2];
                            count++;
                        }
                    }

                    gray[gy * 9 + gx] = count == 0 ? 0 : sum / count;
                }
            }

            ulong hash = 0;
            var bit = 0;
            for (var gy = 0; gy < 8; gy++)
            {
                for (var gx = 0; gx < 8; gx++)
                {
                    if (gray[gy * 9 + gx] > gray[gy * 9 + gx + 1])
                    {
                        hash |= 1UL << bit;
                    }

                    bit++;
                }
            }

            return new LocalFeature
            {
                Signals = signals,
                Readable = true,
                Aspect = (double)width / height,
                Edges = signals.Kind is null or AlbumEvidenceCodes.IllustrationVariant
                    ? CompositionEdges(pixels, width, height) : [],
                GridColors = grid,
                DHash = hash,
                AverageR = (grid[0] + grid[3] + grid[6] + grid[9] + grid[12] + grid[15] +
                            grid[18] + grid[21] + grid[24] + grid[27] + grid[30] + grid[33] +
                            grid[36] + grid[39] + grid[42] + grid[45]) / 16.0,
                AverageG = (grid[1] + grid[4] + grid[7] + grid[10] + grid[13] + grid[16] +
                            grid[19] + grid[22] + grid[25] + grid[28] + grid[31] + grid[34] +
                            grid[37] + grid[40] + grid[43] + grid[46]) / 16.0,
                AverageB = (grid[2] + grid[5] + grid[8] + grid[11] + grid[14] + grid[17] +
                            grid[20] + grid[23] + grid[26] + grid[29] + grid[32] + grid[35] +
                            grid[38] + grid[41] + grid[44] + grid[47]) / 16.0
            };
        }
        catch (Exception)
        {
            return new LocalFeature { Signals = signals, Readable = false };
        }
    }

    internal Dictionary<Guid, Dictionary<Guid, NeighborLink>> BuildLinks(
        IReadOnlyList<ImageRecord> records,
        Dictionary<Guid, LocalFeature> features,
        IReadOnlyList<Guid> readableIds,
        AlbumDiscoveryBudget budget,
        CancellationToken cancellationToken)
    {
        var recordsById = records.ToDictionary(r => r.ImageId);
        var links = new Dictionary<Guid, Dictionary<Guid, NeighborLink>>();
        void AddLink(Guid a, Guid b, string channel, double weight)
        {
            if (a == b || !CanCompare(features[a], features[b]))
            {
                return;
            }

            if (!links.TryGetValue(a, out var mapA))
            {
                mapA = new Dictionary<Guid, NeighborLink>();
                links[a] = mapA;
            }

            if (!mapA.TryGetValue(b, out var link))
            {
                link = new NeighborLink();
                mapA[b] = link;
            }

            if (link.Channels.Add(channel))
            {
                link.Score += weight;
            }

            if (!links.TryGetValue(b, out var mapB))
            {
                mapB = new Dictionary<Guid, NeighborLink>();
                links[b] = mapB;
            }

            if (!mapB.TryGetValue(a, out var reverse))
            {
                reverse = new NeighborLink();
                mapB[a] = reverse;
            }

            if (reverse.Channels.Add(channel))
            {
                reverse.Score += weight;
            }
        }

        // Nominate the same exact title or release across directories, regardless of colour,
        // filename, scene or save time. Bound even a very large title to a sliding window.
        var works = new Dictionary<(string Kind, string Key), List<Guid>>();
        foreach (var id in readableIds)
        {
            var signals = features[id].Signals;
            var kind = signals.Kind;
            if (kind is not (AlbumEvidenceCodes.SameGame or AlbumEvidenceCodes.SameComic or AlbumEvidenceCodes.OfficialCg))
                continue;

            var official = kind == AlbumEvidenceCodes.OfficialCg;
            foreach (var value in official ? signals.Releases : signals.Titles)
            {
                var key = (kind, official ? value : value.ToUpperInvariant());
                if (!works.TryGetValue(key, out var bucket)) works[key] = bucket = [];
                bucket.Add(id);
            }
        }

        foreach (var ((kind, _), bucket) in works)
        {
            bucket.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(recordsById[a].FilePath, recordsById[b].FilePath));
            for (var i = 0; i < bucket.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                for (var j = i + 1; j < Math.Min(bucket.Count, i + AlbumDiscoveryBudget.MaxImagesPerPage); j++)
                    AddLink(bucket[i], bucket[j], kind == AlbumEvidenceCodes.OfficialCg ? "release" : "work", 5);
            }
        }

        // Channel 1: capture-time proximity (EXIF capture time only).
        var withCapture = readableIds
            .Select(id => recordsById[id])
            .Where(r => r.CapturedAt.HasValue)
            .OrderBy(r => r.CapturedAt!.Value.UtcTicks)
            .ThenBy(r => r.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.ImageId)
            .ToList();
        for (var i = 0; i < withCapture.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = withCapture[i];
            var currentTicks = current.CapturedAt!.Value.UtcTicks;
            for (var j = i - 1; j >= 0 && i - j <= 3; j--)
            {
                var other = withCapture[j];
                var diff = currentTicks - other.CapturedAt!.Value.UtcTicks;
                if (diff > TimeSpan.FromMinutes(15).Ticks)
                {
                    break;
                }

                var weight = 1.0 - 0.35 * (diff / (double)TimeSpan.FromMinutes(15).Ticks);
                if (!string.IsNullOrWhiteSpace(current.CameraModel) &&
                    string.Equals(current.CameraModel, other.CameraModel, StringComparison.OrdinalIgnoreCase))
                {
                    weight += 0.15;
                }

                AddLink(current.ImageId, other.ImageId, "capture", weight);
            }
        }

        // Channel 2: local save sequence by directory + natural numeric suffix and adjacent file times.
        var byDirectory = readableIds
            .Select(id => recordsById[id])
            .GroupBy(r => (Path.GetDirectoryName(r.FilePath) ?? string.Empty).ToUpperInvariant());
        foreach (var group in byDirectory)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var items = group.OrderBy(r => r.FileName, NaturalStringComparer.Instance)
                .ThenBy(r => r.ImageId).ToList();
            var allSameCreated = items.Count > 2 &&
                                 items.Select(r => r.CreatedUtcTicks).Distinct().Count() == 1;

            var byPrefix = new Dictionary<string, List<(ImageRecord Record, int Number)>>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in items)
            {
                var stem = Path.GetFileNameWithoutExtension(item.FileName);
                var match = TrailingDigitsRegex.Match(stem);
                if (!match.Success || !int.TryParse(match.Groups[2].Value, out var number))
                {
                    continue;
                }

                var prefix = match.Groups[1].Value.TrimEnd('_', '-', ' ').ToLowerInvariant();
                if (!byPrefix.TryGetValue(prefix, out var list))
                {
                    list = new List<(ImageRecord, int)>();
                    byPrefix[prefix] = list;
                }

                list.Add((item, number));
            }

            foreach (var list in byPrefix.Values)
            {
                list.Sort((x, y) =>
                {
                    var cmp = x.Number.CompareTo(y.Number);
                    if (cmp != 0) return cmp;
                    cmp = NaturalStringComparer.Instance.Compare(x.Record.FileName, y.Record.FileName);
                    return cmp != 0 ? cmp : x.Record.ImageId.CompareTo(y.Record.ImageId);
                });
                for (var i = 0; i < list.Count; i++)
                {
                    for (var j = i + 1; j < list.Count && j <= i + 2; j++)
                    {
                        var delta = list[j].Number - list[i].Number;
                        if (delta > 2)
                        {
                            break;
                        }

                        AddLink(list[i].Record.ImageId, list[j].Record.ImageId, "sequence",
                            allSameCreated ? 0.5 : 0.95);
                    }
                }
            }

            // Adjacent files in creation/modification windows even when filenames are unrelated.
            var byTime = items
                .Select(r => (Record: r, Time: r.CreatedUtcTicks > 0 ? r.CreatedUtcTicks : r.ModifiedUtcTicks))
                .Where(x => x.Time > 0)
                .OrderBy(x => x.Time)
                .ThenBy(x => x.Record.FileName, NaturalStringComparer.Instance)
                .ToList();
            for (var i = 0; i < byTime.Count; i++)
            {
                for (var j = i + 1; j < byTime.Count && j <= i + 2; j++)
                {
                    var diff = byTime[j].Time - byTime[i].Time;
                    if (diff > TimeSpan.FromMinutes(10).Ticks)
                    {
                        break;
                    }

                    var weight = allSameCreated ? 0.35 : 0.75 - 0.3 * (diff / (double)TimeSpan.FromMinutes(10).Ticks);
                    AddLink(byTime[i].Record.ImageId, byTime[j].Record.ImageId, "sequence", weight);
                }
            }
        }

        // Channel 3: existing active tags (inverted buckets). Tags only nominate candidates.
        var buckets = new Dictionary<string, List<Guid>>(StringComparer.OrdinalIgnoreCase);
        var readableSet = readableIds.ToHashSet();
        var tagLibrary = _library.TagLibrary;
        var materializedTags = new Dictionary<Guid, HashSet<string>>();
        void AddTagValue(Guid imageId, string bucketKey)
        {
            if (!materializedTags.TryGetValue(imageId, out var bucketsForImage))
            {
                bucketsForImage = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                materializedTags[imageId] = bucketsForImage;
            }

            if (!bucketsForImage.Add(bucketKey))
            {
                return;
            }

            if (!buckets.TryGetValue(bucketKey, out var bucketList))
            {
                bucketList = new List<Guid>();
                buckets[bucketKey] = bucketList;
            }

            bucketList.Add(imageId);
        }

        foreach (var type in tagLibrary.Types)
        {
            var key = type.Key.ToLowerInvariant();
            if (type.IsOpen)
            {
                if (key is not ("coser" or "character" or "source_url"))
                {
                    continue;
                }

                foreach (var assignment in _library.OpenTagAssignments)
                {
                    if (assignment.TypeId != type.TypeId || assignment.IsNone ||
                        !readableSet.Contains(assignment.ImageId) ||
                        TagLibraryRules.IsOpenAssignmentExpired(tagLibrary, assignment))
                    {
                        continue;
                    }

                    var value = assignment.Value.Trim().ToLowerInvariant();
                    if (value.Length == 0 ||
                        (key == "source_url" && !OpenTagRules.IsHttpUrl(assignment.Value)))
                    {
                        continue;
                    }

                    AddTagValue(assignment.ImageId, key + ":" + value);
                }
            }
            else if (key == "outfit")
            {
                var outfitByImage = new Dictionary<Guid, SortedSet<string>>();
                foreach (var assignment in _library.TagAssignments)
                {
                    if (assignment.TypeId != type.TypeId ||
                        !readableSet.Contains(assignment.ImageId) ||
                        TagLibraryRules.IsAssignmentExpired(tagLibrary, assignment))
                    {
                        continue;
                    }

                    var value = type.FindValue(assignment.ValueId);
                    if (value is null || value.IsNone)
                    {
                        continue;
                    }

                    if (!outfitByImage.TryGetValue(assignment.ImageId, out var set))
                    {
                        set = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
                        outfitByImage[assignment.ImageId] = set;
                    }

                    set.Add(value.Key.ToLowerInvariant());
                }

                foreach (var (imageId, set) in outfitByImage)
                {
                    foreach (var value in set)
                    {
                        AddTagValue(imageId, "outfit:" + value);
                    }

                    if (set.Count >= 2)
                    {
                        AddTagValue(imageId, "outfit-combo:" + string.Join("+", set));
                    }
                }
            }
        }

        foreach (var (bucketKey, bucketIds) in buckets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bucketIds.Count < 2)
            {
                continue;
            }

            var distinctIds = bucketIds.Distinct().ToList();
            distinctIds.Sort((a, b) =>
            {
                var cmp = string.Compare(recordsById[a].FilePath, recordsById[b].FilePath, StringComparison.OrdinalIgnoreCase);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
            var weight = bucketKey.StartsWith("outfit-combo:", StringComparison.Ordinal) ? 0.5
                : bucketKey.StartsWith("outfit:", StringComparison.Ordinal) ? 0.3
                : 0.4;
            for (var i = 0; i < distinctIds.Count; i++)
            {
                for (var j = i + 1; j < distinctIds.Count && j <= i + 4; j++)
                {
                    AddLink(distinctIds[i], distinctIds[j], "tags", weight);
                }
            }
        }

        // Channel 4: bounded visual retrieval by quantized color / perceptual hash buckets.
        var colorBuckets = new Dictionary<string, List<Guid>>();
        var hashBuckets = new Dictionary<string, List<Guid>>();
        foreach (var id in readableIds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var feature = features[id];
            var colorKey = $"{(int)(feature.AverageR / 32):0}{(int)(feature.AverageG / 32):0}{(int)(feature.AverageB / 32):0}";

            if (!colorBuckets.TryGetValue(colorKey, out var colorList))
            {
                colorList = new List<Guid>();
                colorBuckets[colorKey] = colorList;
            }

            colorList.Add(id);
            // A local edit can change the first hash band and a restyle can change
            // the entire palette. Search independent bands for illustration variants.
            var bands = feature.Signals.Kind is null or AlbumEvidenceCodes.IllustrationVariant ? 4 : 1;
            for (var band = 0; band < bands; band++)
            {
                var bits = (feature.DHash >> (52 - band * 16)) & 0xFFF;
                var hashKey = $"{band}:{bits:X3}";
                if (!hashBuckets.TryGetValue(hashKey, out var hashList)) hashBuckets[hashKey] = hashList = [];
                hashList.Add(id);
            }
        }

        var visualCandidates = new Dictionary<Guid, List<(Guid Other, double Distance)>>();
        void ScanBucket(List<Guid> bucket, bool hashBucket)
        {
            if (bucket.Count < 2)
            {
                return;
            }

            bucket.Sort((a, b) =>
            {
                var cmp = string.Compare(recordsById[a].FilePath, recordsById[b].FilePath, StringComparison.OrdinalIgnoreCase);
                return cmp != 0 ? cmp : a.CompareTo(b);
            });
            for (var i = 0; i < bucket.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var limit = Math.Min(bucket.Count, i + (hashBucket ? 24 : 32));
                for (var j = i + 1; j < limit; j++)
                {
                    var a = bucket[i];
                    var b = bucket[j];
                    if (!CanCompare(features[a], features[b])) continue;
                    var illustration = features[a].Signals.Kind == AlbumEvidenceCodes.IllustrationVariant ||
                                       features[b].Signals.Kind == AlbumEvidenceCodes.IllustrationVariant;
                    var distance = illustration ? 0 : VisualDistance(features[a], features[b]);
                    if (distance > 0.36)
                    {
                        continue;
                    }

                    if (!visualCandidates.TryGetValue(a, out var listA))
                    {
                        listA = new List<(Guid, double)>();
                        visualCandidates[a] = listA;
                    }

                    listA.Add((b, distance));
                }
            }
        }

        foreach (var bucket in colorBuckets.Values)
        {
            ScanBucket(bucket, hashBucket: false);
        }

        foreach (var bucket in hashBuckets.Values)
        {
            ScanBucket(bucket, hashBucket: true);
        }

        foreach (var (id, candidates) in visualCandidates)
        {
            var best = candidates
                .GroupBy(c => c.Other)
                .Select(g => (Other: g.Key, Distance: g.Min(x => x.Distance)))
                .OrderBy(x => x.Distance)
                .ThenBy(x => x.Other)
                .Take(Math.Min(6, Math.Max(2, budget.MaxNeighborsPerImage)))
                .ToList();
            foreach (var (other, distance) in best)
            {
                AddLink(id, other, "visual", 0.9 * (1.0 - distance / 0.36));
            }
        }

        return links;
    }

    private static double VisualDistance(LocalFeature a, LocalFeature b)
    {
        if (a.GridColors.Length != 48 || b.GridColors.Length != 48)
        {
            return 1d;
        }

        double sum = 0;
        for (var i = 0; i < 48; i++)
        {
            sum += Math.Abs(a.GridColors[i] - b.GridColors[i]);
        }

        var colorDistance = sum / (48 * 255.0);
        var hashDistance = BitOperations.PopCount(a.DHash ^ b.DHash) / 64.0;
        return 0.65 * colorDistance + 0.35 * hashDistance;
    }

    internal static List<PlannedPage> PlanPages(
        IReadOnlyList<ImageRecord> records,
        Dictionary<Guid, LocalFeature> features,
        IReadOnlyList<Guid> readableIds,
        Dictionary<Guid, Dictionary<Guid, NeighborLink>> links,
        AlbumDiscoveryBudget budget,
        CancellationToken cancellationToken)
    {
        var recordsById = records.ToDictionary(r => r.ImageId);
        var ordered = readableIds.ToList();
        ordered.Sort((a, b) =>
        {
            var cmp = NaturalStringComparer.Instance.Compare(recordsById[a].FileName, recordsById[b].FileName);
            if (cmp != 0) return cmp;
            cmp = string.Compare(recordsById[a].FilePath, recordsById[b].FilePath, StringComparison.OrdinalIgnoreCase);
            return cmp != 0 ? cmp : a.CompareTo(b);
        });

        // For small selections compare even unrelated filenames, but never bypass
        // the content and composition gates just because everything fits on a sheet.
        if (ordered.Count <= AlbumDiscoveryBudget.MaxImagesPerPage)
        {
            var eligible = ordered.Where(id => ordered.Any(other => id != other &&
                CanCompare(features[id], features[other]))).ToList();
            return eligible.Count >= 2 ? [new PlannedPage(eligible)] : [];
        }

        // Cover new images first. Expand through the strongest neighbours on the current
        // sheet and keep up to two prior references for explicit cross-page verification.
        var pages = new List<PlannedPage>();
        var covered = new HashSet<Guid>();
        foreach (var anchor in ordered)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (pages.Count >= budget.MaxGroupPages) break;
            if (covered.Contains(anchor) || !links.TryGetValue(anchor, out var adjacent)) continue;

            var members = new List<Guid> { anchor };
            members.AddRange(adjacent.Where(p => covered.Contains(p.Key))
                .OrderByDescending(p => p.Value.Score).ThenBy(p => p.Key).Take(2).Select(p => p.Key));
            var frontier = new Dictionary<Guid, double>();
            for (var index = 0; members.Count < AlbumDiscoveryBudget.MaxImagesPerPage;)
            {
                while (index < members.Count)
                {
                    foreach (var (id, link) in links[members[index++]].OrderByDescending(p => p.Value.Score)
                                 .ThenBy(p => p.Key).Take(budget.MaxNeighborsPerImage))
                    {
                        if (covered.Contains(id) || members.Contains(id)) continue;
                        frontier[id] = frontier.GetValueOrDefault(id) + link.Score;
                    }
                }

                if (frontier.Count == 0) break;
                var next = frontier.MaxBy(p => p.Value).Key;
                members.Add(next);
                frontier.Remove(next);
            }

            if (members.Count < 2) continue;
            covered.UnionWith(members);
            pages.Add(new PlannedPage(members));
        }

        return pages;
    }

    private static List<string> BuildRelativeCues(
        IReadOnlyList<Guid> imageIds, AlbumDiscoveryPreparation preparation)
    {
        var links = preparation.Links;
        var cues = new List<(double Score, string Cue)>();
        // Only relative membership is sent. Never send the underlying title or URL.
        var releases = imageIds.SelectMany((id, index) => preparation.Features[id].Signals.Releases
            .Select(url => (url, slot: index + 1))).GroupBy(item => item.url, StringComparer.Ordinal);
        foreach (var release in releases.Where(group => group.Count() > 1))
            cues.Add((100, "slots " + string.Join(", ", release.Select(item => item.slot)) +
                " share one verified official CG set release"));

        for (var i = 0; i < imageIds.Count; i++)
        {
            for (var j = i + 1; j < imageIds.Count; j++)
            {
                if (!links.TryGetValue(imageIds[i], out var map) ||
                    !map.TryGetValue(imageIds[j], out var link))
                {
                    continue;
                }

                var slots = $"slots {i + 1} and {j + 1}";
                if (link.Channels.Contains("work"))
                    cues.Add((link.Score, slots + " have a matching work title clue"));

                if (link.Channels.Contains("capture"))
                {
                    cues.Add((link.Score, slots + " have nearby capture times"));
                }

                if (link.Channels.Contains("sequence"))
                {
                    cues.Add((link.Score, slots + " look like consecutive saves in the local sequence"));
                }

                if (link.Channels.Contains("tags"))
                {
                    cues.Add((link.Score, slots + " share an existing label category or verified post link"));
                }

                if (link.Channels.Contains("visual"))
                {
                    cues.Add((link.Score, slots + " share similar overall visual composition"));
                }
            }
        }

        return cues
            .OrderByDescending(c => c.Score)
            .ThenBy(c => c.Cue, StringComparer.Ordinal)
            .Select(c => c.Cue)
            .Distinct(StringComparer.Ordinal)
            .Take(8)
            .ToList();
    }
}
