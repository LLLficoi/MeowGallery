using PicViewer.Core.Models;

namespace PicViewer.Core;

/// <summary>Records worker decisions separately from any evidence supplied by a model.</summary>
internal sealed class SourceAttribution(ImageRecord record, IReadOnlyList<TaggingJobType> scope,
    SourcePostVerifier verifier, LibraryService library, TaggingJobDocument job,
    Func<CancellationToken, Task>? beforeSend = null)
{
    private readonly SourceToolOptions _options = library.SourceTools.ForJob(job.GeneratedAt);
    private readonly List<SourceCheck> _checks = [];
    private readonly HashSet<string> _credits = new(StringComparer.OrdinalIgnoreCase);
    private readonly TaggingJobType? _url = Find(scope, "source_url");
    private readonly TaggingJobType? _platform = Find(scope, "source_platform");
    private bool _readMetadata;
    private int _attempts;

    private static TaggingJobType? Find(IReadOnlyList<TaggingJobType> types, string key)
        => types.FirstOrDefault(t => t.OpenEnded && t.Key.Equals(key, StringComparison.OrdinalIgnoreCase));

    internal async Task CheckMetadataAsync(CancellationToken token)
    {
        if (_readMetadata || (_url is null && _platform is null)) return;
        var clues = await Task.Run(() => LocalSourceDiscovery.ReadMetadata(record), token).ConfigureAwait(false);
        await CheckCluesAsync(clues, token).ConfigureAwait(false);
        _readMetadata = true;
    }

    private async Task CheckCluesAsync(IEnumerable<LocalSourceClue> clues, CancellationToken token)
    {
        foreach (var clue in clues)
        {
            if (clue.Post is { } post) await CheckAsync(post.Url, clue.Origin, null, token, post).ConfigureAwait(false);
            else if (clue.Origin is "水印 OCR" or "版权" or "作者")
                _credits.Add(clue.Text.Split('：', ':').Last().Trim().TrimStart('@', '＠', '©', ' '));
        }
    }

    private async Task CheckAsync(string url, string origin, double? confidence, CancellationToken token,
        SourcePost? hint = null)
    {
        token.ThrowIfCancellationRequested();
        if (_checks.Count >= 80 || SourcePost.CleanUrl(url) is not { } clean ||
            _checks.Any(c => c.Url == clean)) return;
        var post = hint ?? SourcePost.FromUrl(url);
        SourceCheck result;
        if (post is null) result = new(clean, "unsupported");
        else if (!_options.CanRead(post.Platform) || !ReferenceEquals(_options, library.SourceTools.Current))
            result = new(clean, "not-configured");
        else if (_attempts >= _options.PostLimit) result = new(clean, "limit");
        else
        {
            if (beforeSend != null) await beforeSend(token).ConfigureAwait(false);
            if (!ReferenceEquals(_options, library.SourceTools.Current)) return;
            _attempts++;
            using var active = CancellationTokenSource.CreateLinkedTokenSource(token, library.SourceTools.Revocation(_options));
            try { result = await verifier.CheckAsync(record, post, active.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { return; }
        }
        _checks.Add(result with { Origin = origin, ModelConfidence = confidence });
    }

    public string CheckSummary => _checks.Count == 0 ? "" : " · 原帖 " +
        string.Join(", ", _checks.Take(3).Select(c => c.FailureStage is null
            ? c.Status : $"{c.FailureStage}/{c.Status}"));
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
        IEnumerable<string>? searchHits = null)
    {
        item.SourceChecks = null;
        item.ModelSourceUrlCount = null;
        if (_url is null && _platform is null) return;
        token.ThrowIfCancellationRequested();
        var candidates = item.Tags.Where(t => _url != null &&
                t.Type.Equals(_url.Key, StringComparison.OrdinalIgnoreCase) && OpenTagRules.IsHttpUrl(t.Value))
            .OrderByDescending(t => t.Confidence).DistinctBy(t => t.Value).ToList();
        item.ModelSourceUrlCount = candidates.Count;
        await CheckMetadataAsync(token).ConfigureAwait(false);
        if (!_checks.Any(c => c.Verified))
            await CheckCluesAsync(await LocalSourceDiscovery.ReadWatermarksAsync(record, token)
                .ConfigureAwait(false), token).ConfigureAwait(false);

        item.SourceSearches ??= [];
        var hits = await library.SourceTools.SearchAsync(_options,
            () => AiImageEncoder.EncodeJpegForRecord(record, 1024), item.SourceSearches, token,
            beforeSend: beforeSend).ConfigureAwait(false);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(_options.Depth switch { 0 => 20, 2 => 120, _ => 50 }));
        try
        {
            foreach (var hit in hits)
                await CheckAsync(hit, "反向搜图", null, budget.Token).ConfigureAwait(false);
            foreach (var candidate in candidates)
                await CheckAsync(candidate.Value, "模型候选", candidate.Confidence, budget.Token).ConfigureAwait(false);
            foreach (var url in searchHits ?? [])
                await CheckAsync(url, "逐站搜索", null, budget.Token).ConfigureAwait(false);
            // Public cross-links are leads only. Resolve each target through its own enabled adapter.
            int frontier = 0;
            for (int round = 0; round < (_options.Depth == 2 ? 4 : _options.Depth); round++)
            {
                var links = _checks.Skip(frontier).SelectMany(c => c.RelatedPosts).Distinct().ToList();
                frontier = _checks.Count;
                if (links.Count == 0) break;
                foreach (var link in links)
                    await CheckAsync(link, "发布正文关联", null, budget.Token).ConfigureAwait(false);
            }
            foreach (var previous in library.GetSourceHistory(record).Checks.Where(c => !c.Verified))
                await CheckAsync(previous.Url, "历史候选", null, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
        {
            item.SourceSearches.Add(new("原帖核验", "timeout"));
        }
        token.ThrowIfCancellationRequested();
        for (int i = 0; i < _checks.Count; i++)
            if (_checks[i] is { Attribution: "self-credit", Publisher: { } name } check &&
                name.Length >= 3 && _credits.Contains(name))
                _checks[i] = check with { Attribution = "signed-credit" };

        if (!AiImageVersion.MatchesDisk(record)) throw new System.IO.InvalidDataException("原图已变化，请重新研究。");
        if (_options.EnabledAt > 0 && !ReferenceEquals(_options, library.SourceTools.Current))
            _checks.Clear();
        item.SourceChecks = _checks;
        if (Guid.TryParse(job.RunId, out var run))
            library.Store.StageChecks(run, record.ImageId, AiImageVersion.FromRecord(record), _options.EnabledAt, _checks);

        var verified = _options.AutoApply ? SelectVerified(_checks) : [];
        Replace(_url, verified.Select(c => c.Url));
        Replace(_platform, verified.Select(c => PlatformFor(c.Url)!).Distinct());

        void Replace(TaggingJobType? type, IEnumerable<string> values)
        {
            if (type is null) return;
            item.Tags.RemoveAll(t => type.Key.Equals(t.Type, StringComparison.OrdinalIgnoreCase));
            foreach (var value in values.Take(type.MultiSelect ? OpenTagRules.MaxValuesPerTypePerImage : 1)
                .DefaultIfEmpty(type.Values.First(v => v.IsNone).Key))
                item.Tags.Add(new TaggingResultEntry { Type = type.Key, Value = value,
                    Confidence = verified.Count == 0 ? 0 : 0.97 });
        }
    }

    internal static List<SourceCheck> SelectVerified(IEnumerable<SourceCheck> checks) =>
        checks.Where(c => c.Verified && SourcePost.FromUrl(c.Url) != null)
            .DistinctBy(c => (SourcePost.FromUrl(c.Url)!.Platform, SourcePost.FromUrl(c.Url)!.Id))
            .GroupBy(c => PlatformFor(c.Url)).SelectMany(g => g.Select((c, rank) => (c, rank)))
            .OrderBy(t => t.rank).Take(OpenTagRules.MaxValuesPerTypePerImage).Select(t => t.c).ToList();
}
