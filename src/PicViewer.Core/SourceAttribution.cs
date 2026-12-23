using PicViewer.Core.Models;

namespace PicViewer.Core;

/// <summary>Records worker decisions separately from any evidence supplied by a model.</summary>
internal sealed class SourceAttribution(ImageRecord record, IReadOnlyList<TaggingJobType> scope,
    SourcePostVerifier verifier)
{
    internal const double MinimumConfidence = 0.90;
    private int _localAttempts;
    private readonly List<SourceCheck> _checks = [];
    private readonly TaggingJobType? _url = Find(scope, "source_url");
    private readonly TaggingJobType? _platform = Find(scope, "source_platform");

    private static TaggingJobType? Find(IReadOnlyList<TaggingJobType> types, string key)
        => types.FirstOrDefault(t => t.OpenEnded && t.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    private readonly HashSet<string> _credits = new(StringComparer.OrdinalIgnoreCase);
    private bool _readMetadata;

    internal async Task CheckMetadataAsync(CancellationToken token)
    {
        if (_readMetadata || _url is null) return;
        var metadata = await Task.Run(() => LocalSourceDiscovery.ReadMetadata(record), token).ConfigureAwait(false);
        await CheckCluesAsync(metadata, token).ConfigureAwait(false);
        _readMetadata = true;
    }

    private async Task CheckCluesAsync(IReadOnlyList<LocalSourceClue> clues, CancellationToken token)
    {
        foreach (var clue in clues)
        {
            if (clue.Post is { } post)
            {
                if (_localAttempts >= 3 || AlreadyChecked(post.Url)) continue;
                _localAttempts++;
                var check = await verifier.CheckAsync(record, post, token).ConfigureAwait(false);
                _checks.Add(check with { Origin = clue.Origin });
            }
            else if (clue.Origin is "水印 OCR" or "版权" or "作者" or "内嵌来源")
                _credits.Add(clue.Text.TrimStart('@', '＠', '©', ' '));
        }
    }

    private bool AlreadyChecked(string url) =>
        _checks.Any(c => c.Url.Equals(url, StringComparison.OrdinalIgnoreCase));

    // Only fixed local status codes, never candidate URLs or metadata.
    public string CheckSummary => _checks.Count == 0 ? "" : " · 原帖 " +
        string.Join(", ", _checks.Take(3).Select(c => c.FailureStage is null
            ? c.Status : $"{c.FailureStage}/{c.Status}"));

    private static bool High(double? confidence) => confidence is >= MinimumConfidence and <= 1;

    // A positive AI decision never authorizes a local network fetch. Only SourcePostVerifier
    // can make requests, and only to its fixed X/Pixiv endpoints.
    internal static bool IsPostLink(string url)
    {
        if (!OpenTagRules.IsHttpUrl(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            uri.UserInfo.Length != 0 || !uri.IsDefaultPort || uri.IsLoopback ||
            uri.HostNameType != UriHostNameType.Dns || !uri.Host.Contains('.') ||
            uri.AbsolutePath.Trim('/').Length == 0) return false;
        var host = uri.IdnHost;
        if (host is "x.com" or "www.x.com" or "twitter.com" or "www.twitter.com" or "mobile.twitter.com"
            or "pixiv.net" or "www.pixiv.net") return SourcePost.FromUrl(url) != null;
        return host is not ("space.bilibili.com" or "search.bilibili.com" or "pbs.twimg.com" or "i.pximg.net")
            && !uri.AbsolutePath.StartsWith("/search", StringComparison.OrdinalIgnoreCase)
            && !uri.AbsolutePath.StartsWith("/user/profile/", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? PlatformFor(string url)
    {
        if (SourcePost.FromUrl(url) is { } post) return post.Platform;
        var host = new Uri(url).IdnHost;
        bool On(string domain) => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
        if (On("bilibili.com") || On("b23.tv")) return "Bilibili";
        if (On("weibo.com") || On("weibo.cn")) return "微博";
        if (On("xiaohongshu.com") || On("xhslink.com")) return "小红书";
        return null;
    }

    public async Task CompleteAsync(TaggingResultItem item, CancellationToken token,
        IEnumerable<SourcePost>? searchHits = null)
    {
        item.SourceChecks = null;
        item.ModelSourceUrlCount = null;
        if (_url is null && _platform is null) return;
        token.ThrowIfCancellationRequested();

        var accepted = new List<(string Url, double Confidence)>();
        if (_url is not null)
        {
            var candidates = item.Tags.Where(t => _url.Key.Equals(t.Type, StringComparison.OrdinalIgnoreCase))
                .Select(t => (Url: t.Value.Trim(), t.Confidence)).Where(t => OpenTagRules.IsHttpUrl(t.Url))
                .Select(t =>
                {
                    var post = SourcePost.FromUrl(t.Url);
                    return (Url: post?.Url ?? t.Url, Post: post, t.Confidence);
                })
                .OrderByDescending(t => t.Confidence).DistinctBy(t => t.Url, StringComparer.OrdinalIgnoreCase)
                .Take(OpenTagRules.MaxValuesPerTypePerImage).ToList();
            item.ModelSourceUrlCount = candidates.Count;
            foreach (var candidate in candidates)
            {
                if (!High(candidate.Confidence) || !IsPostLink(candidate.Url)) continue;
                accepted.Add((candidate.Url, candidate.Confidence!.Value));
                _checks.Add(new(candidate.Url, "ai", "AI 同图比对") { ModelConfidence = candidate.Confidence });
            }

            // A hit on one site must not hide a different download or embedded post.
            await CheckMetadataAsync(token).ConfigureAwait(false);
            if (_localAttempts < 3 && accepted.Count == 0 && !_checks.Any(c => c.Matched))
                await CheckCluesAsync(await LocalSourceDiscovery.ReadWatermarksAsync(record, token)
                    .ConfigureAwait(false), token).ConfigureAwait(false);

            foreach (var candidate in candidates.OrderByDescending(t => t.Post is
                         { Platform: "X" } post && _credits.Contains(post.Author)))
            {
                token.ThrowIfCancellationRequested();
                if (AlreadyChecked(candidate.Url)) continue;
                var post = candidate.Post;
                var check = post is null ? new SourceCheck(candidate.Url, "unsupported")
                    : _localAttempts >= 3 ? new SourceCheck(post.Url, "limit")
                    : await verifier.CheckAsync(record, post, token).ConfigureAwait(false);
                if (post != null && _localAttempts < 3) _localAttempts++;
                _checks.Add(check with { Origin = "模型候选", ModelConfidence = candidate.Confidence });
            }

            if (searchHits != null && _localAttempts < 3)
            {
                var clues = searchHits.Where(p => !_checks.Any(c => (c.Status == "ai" || c.Matched)
                        && PlatformFor(c.Url) == p.Platform))
                    .Select(p => new LocalSourceClue("逐站搜索", p.Url, p)).ToList();
                await CheckCluesAsync(clues, token).ConfigureAwait(false);
            }

            if (_checks.Count > 0) item.SourceChecks = _checks;
            accepted.AddRange(_checks.Where(c => c.Matched).Select(c => (c.Url, c.Status == "sha256" ? 1d : 0.97)));
            accepted = accepted.OrderByDescending(t => t.Confidence)
                .Take(_url.MultiSelect ? OpenTagRules.MaxValuesPerTypePerImage : 1).ToList();
            Replace(_url, accepted);
        }

        if (_platform is null) return;
        var platforms = accepted.Select(t => (Value: PlatformFor(t.Url), t.Confidence)).ToList();
        var values = platforms.Where(t => t.Value != null).Select(t => (t.Value!, t.Confidence)).ToList();
        if (platforms.Count == 0 || platforms.Any(t => t.Value is null))
        {
            var none = _platform.Values.First(v => v.IsNone).Key;
            values.AddRange(item.Tags.Where(t => _platform.Key.Equals(t.Type, StringComparison.OrdinalIgnoreCase) &&
                    High(t.Confidence) && !none.Equals(t.Value.Trim(), StringComparison.OrdinalIgnoreCase))
                .Select(t => (t.Value.Trim(), t.Confidence!.Value)));
        }
        Replace(_platform, values);

        void Replace(TaggingJobType type, IEnumerable<(string Value, double Confidence)> entries)
        {
            item.Tags.RemoveAll(t => type.Key.Equals(t.Type, StringComparison.OrdinalIgnoreCase));
            var positives = entries.GroupBy(t => t.Value, StringComparer.OrdinalIgnoreCase)
                .Select(g => (Value: g.Key, Confidence: g.Max(t => t.Confidence)))
                .Take(type.MultiSelect ? OpenTagRules.MaxValuesPerTypePerImage : 1);
            foreach (var (value, confidence) in positives.DefaultIfEmpty((type.Values.First(v => v.IsNone).Key, 0d)))
                item.Tags.Add(new TaggingResultEntry { Type = type.Key, Value = value, Confidence = confidence });
        }
    }

    private static bool HasEvidence(SourceCheck check, TagSuggestion tag) =>
        check.Url == tag.ValueKey && (check.Matched && SourcePost.FromUrl(tag.ValueKey) != null ||
            check.Status == "ai" && High(tag.Confidence) && check.ModelConfidence == tag.Confidence &&
            IsPostLink(tag.ValueKey));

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
            var verified = positives.Where(t => checks.Any(c => HasEvidence(c, t))).ToList();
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
