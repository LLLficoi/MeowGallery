using PicViewer.Core.Models;

namespace PicViewer.Core;

/// <summary>One scope and one original image per instance. Only local checks can supply evidence.</summary>
internal sealed class SourceAttribution(ImageRecord record, IReadOnlyList<TaggingJobType> scope,
    SourcePostVerifier verifier)
{
    private readonly List<SourceCheck> _checks = [];
    private readonly TaggingJobType? _url = Find(scope, "source_url");
    private readonly TaggingJobType? _platform = Find(scope, "source_platform");

    private static TaggingJobType? Find(IReadOnlyList<TaggingJobType> types, string key)
        => types.FirstOrDefault(t => t.OpenEnded && t.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    public async Task<IReadOnlyList<TaggingJobType>> PrepareAsync(CancellationToken token)
    {
        if (_url is null) return scope;
        if (SourcePost.FromFileName(record.FileName) is { } hint &&
            await TryLocalAsync(hint, "下载文件名", token).ConfigureAwait(false)) return Remaining();

        var metadata = await Task.Run(() => LocalSourceDiscovery.ReadMetadata(record), token).ConfigureAwait(false);
        if (await TryCluesAsync(metadata, token).ConfigureAwait(false)) return Remaining();
        if (_checks.Count < 3)
        {
            var ocr = await LocalSourceDiscovery.ReadWatermarksAsync(record, token).ConfigureAwait(false);
            if (await TryCluesAsync(ocr, token).ConfigureAwait(false)) return Remaining();
        }
        return scope;

        List<TaggingJobType> Remaining() => scope.Where(t => t != _url && t != _platform).ToList();
    }

    private readonly HashSet<string> _credits = new(StringComparer.OrdinalIgnoreCase);

    private async Task<bool> TryCluesAsync(IReadOnlyList<LocalSourceClue> clues, CancellationToken token)
    {
        foreach (var clue in clues)
        {
            if (clue.Post is { } post)
            {
                if (await TryLocalAsync(post, clue.Origin, token).ConfigureAwait(false)) return true;
            }
            else if (clue.Origin is "水印 OCR" or "版权" or "作者" or "内嵌来源")
            {
                _credits.Add(clue.Text.TrimStart('@', '＠', '©', ' '));
            }
        }
        return false;
    }

    private async Task<bool> TryLocalAsync(SourcePost post, string origin, CancellationToken token)
    {
        if (_checks.Count >= 3 || _checks.Any(c => c.Url.Equals(post.Url, StringComparison.OrdinalIgnoreCase)))
            return false;
        var check = await verifier.CheckAsync(record, post, token).ConfigureAwait(false);
        _checks.Add(check with { Origin = origin });
        return check.Matched;
    }

    public async Task CompleteAsync(TaggingResultItem item, CancellationToken token)
    {
        item.SourceChecks = null; // Discard evidence fields supplied by a model.
        if (_url is null) return;
        if (!_checks.Any(c => c.Matched))
        {
            var candidates = item.Tags.Where(t => _url.Key.Equals(t.Type, StringComparison.OrdinalIgnoreCase))
                .Select(t => t.Value.Trim()).Where(OpenTagRules.IsHttpUrl).Distinct().Take(16)
                .OrderByDescending(url => SourcePost.FromUrl(url) is { Platform: "X" } post &&
                    _credits.Contains(post.Author));
            foreach (var candidate in candidates)
            {
                token.ThrowIfCancellationRequested();
                var post = SourcePost.FromUrl(candidate);
                if (post is null)
                {
                    _checks.Add(new(candidate, "unsupported"));
                    continue;
                }
                if (_checks.Any(c => c.Url.Equals(post.Url, StringComparison.OrdinalIgnoreCase))) continue;
                if (_checks.Count(c => c.Status != "unsupported") >= 3)
                {
                    _checks.Add(new(post.Url, "limit"));
                    continue;
                }
                var check = await verifier.CheckAsync(record, post, token).ConfigureAwait(false);
                _checks.Add(check with { Origin = "模型候选" });
            }
        }

        if (_checks.Count == 0) return;
        item.SourceChecks = _checks;
        var matches = _checks.Where(c => c.Matched).ToArray();
        Replace(_url, matches.Select(c => c.Url));
        if (_platform != null)
            Replace(_platform, matches.Select(c => SourcePost.FromUrl(c.Url)!.Platform));

        void Replace(TaggingJobType type, IEnumerable<string> values)
        {
            item.Tags.RemoveAll(t => type.Key.Equals(t.Type, StringComparison.OrdinalIgnoreCase));
            var positives = values.Distinct(StringComparer.OrdinalIgnoreCase).Take(type.MultiSelect ? 16 : 1);
            foreach (var value in positives.DefaultIfEmpty(type.Values.First(v => v.IsNone).Key))
            {
                item.Tags.Add(new TaggingResultEntry
                {
                    Type = type.Key, Value = value, Confidence = matches.Length == 0 ? 0 :
                        matches.All(c => c.Status == "sha256") ? 1 : 0.97
                });
            }
        }
    }

    // Polling is offline, including after a restart. Old bound inboxes without a check
    // can still supply unrelated tags, but their links must not become active.
    public static (IReadOnlyList<TagSuggestion> Tags, List<AiUnverifiedTag> Pending) ReviewInbox(
        TaggingResultDocument document, TagLibrary library, IReadOnlyList<TagSuggestion> suggestions)
    {
        if (library.FindType("source_url") is not { IsOpen: true } type) return (suggestions, []);
        var reviewed = suggestions.ToList();
        var pending = new List<AiUnverifiedTag>();
        foreach (var item in document.Items)
        {
            if (!Guid.TryParse(item.ImageId, out var id)) continue;
            var urls = suggestions.Where(t => t.ImageId == id && t.TypeKey == type.Key).ToList();
            if (urls.Count == 0) continue;
            var checks = (item.SourceChecks ?? []).OfType<SourceCheck>().Take(19).ToList();
            var positives = urls.Where(t => !OpenTagRules.IsNoneKey(type, t.ValueKey)).ToList();
            var verified = positives.Where(t => SourcePost.FromUrl(t.ValueKey) != null &&
                checks.Any(c => c.Matched && c.Url == t.ValueKey)).ToList();
            if (verified.Count != positives.Count)
            {
                reviewed.RemoveAll(t => t.ImageId == id && t.TypeKey == type.Key);
                if (verified.Count > 0) reviewed.AddRange(verified);
                else
                {
                    reviewed.Add(new(id, type.Key, type.NoneValue.Key, 0));
                    if (library.FindType("source_platform") is { IsOpen: true } platform &&
                        reviewed.RemoveAll(t => t.ImageId == id && t.TypeKey == platform.Key) > 0)
                        reviewed.Add(new(id, platform.Key, platform.NoneValue.Key, 0));
                }
            }

            if (verified.Count > 0) continue;
            var candidates = positives.Select(t => t.ValueKey)
                .Concat(checks.Where(c => !c.Matched).Select(c => c.Url)).Distinct().Take(17);
            foreach (var candidate in candidates)
            {
                if (OpenTagRules.IsHttpUrl(candidate) && OpenTagRules.TryNormalizeValue(candidate, out var url, out _))
                    pending.Add(new(id, type.TypeId, url, false, null, DateTimeOffset.UtcNow.UtcTicks));
            }
        }
        return (reviewed, pending);
    }
}
