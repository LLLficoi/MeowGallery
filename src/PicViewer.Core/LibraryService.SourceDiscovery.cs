using PicViewer.Core.Models;

namespace PicViewer.Core;

public enum SourceDecision { Confirm, Exclude, UndoExclusion }

public sealed record SourceHistory(Guid ImageId, string Version)
{
    public int Policy { get; init; } = 1;
    public List<SourceCheck> Checks { get; init; } = [];
    public List<SourceSearch> Searches { get; init; } = [];
    public HashSet<string> Excluded { get; init; } = [];
    public long CheckedAt { get; set; }
}

public sealed partial class LibraryService
{
    public SourceHistory GetSourceHistory(ImageRecord record) =>
        _store.ReadHistory(record.ImageId, AiImageVersion.FromRecord(record));

    public async Task ReviewSourceAsync(ImageRecord record, string url, SourceDecision decision, CancellationToken token = default)
    {
        if (SourcePost.CleanUrl(url) is not { } clean) throw new ArgumentException("原帖链接无效。");
        await _scanGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!_recordsById.TryGetValue(record.ImageId, out var current) ||
                !AiImageVersion.Matches(current, AiImageVersion.FromRecord(record)))
                throw new InvalidOperationException("图片已变化，请重新打开。");
            var history = GetSourceHistory(record);
            if (decision == SourceDecision.Exclude) history.Excluded.Add(clean);
            else history.Excluded.Remove(clean);
            var type = _tagLibrary.FindType("source_url");
            if (type is not { IsOpen: true }) throw new InvalidOperationException("当前标签库缺少原帖类型。");
            var urls = _openTagAssignments.Where(a => a.ImageId == record.ImageId && a.TypeId == type.TypeId &&
                    !a.IsNone && !TagLibraryRules.IsOpenAssignmentExpired(_tagLibrary, a))
                .Select(a => a.Value).ToList();
            var remove = decision == SourceDecision.Exclude && urls.RemoveAll(v => SourcePost.CleanUrl(v) == clean) > 0;
            if (decision == SourceDecision.Confirm && !urls.Any(v => SourcePost.CleanUrl(v) == clean)) urls.Add(clean);
            if (remove || decision == SourceDecision.Confirm)
                await ReplaceOpenTypeSelectionCoreAsync(record.ImageId, type.TypeId, urls, "manual", token, history)
                    .ConfigureAwait(false);
            else
                await Task.Run(() => _store.SaveReview(history), token).ConfigureAwait(false);
        }
        finally { _scanGate.Release(); }
    }

    // Called under the library write gate. Only the local worker receipt, not the
    // model result or the JSON inbox, can add a verified association.
    private (IReadOnlyList<TagSuggestion> Tags, List<AiUnverifiedTag> Pending, List<SourceHistory> History)
        ReviewSources(Guid run, TaggingResultDocument document, IReadOnlyList<TagSuggestion> suggestions)
    {
        var tags = suggestions.ToList();
        var pending = new List<AiUnverifiedTag>();
        var histories = new List<SourceHistory>();
        var url = _tagLibrary.FindType("source_url");
        var platform = _tagLibrary.FindType("source_platform");
        foreach (var item in document.Items)
        {
            if (!Guid.TryParse(item.ImageId, out var id) || !_recordsById.TryGetValue(id, out var image)) continue;
            var scope = suggestions.Where(t => t.ImageId == id).Select(t => t.TypeKey).ToHashSet();
            bool wantUrl = url is { IsOpen: true } && scope.Contains(url.Key);
            bool wantPlatform = platform is { IsOpen: true } && scope.Contains(platform.Key);
            if (!wantUrl && !wantPlatform) continue;
            var history = GetSourceHistory(image);
            var fresh = _store.ReadChecks(run, id, history.Version, SourceTools.Current.EnabledAt);
            if (fresh.Count > 0 && !AiImageVersion.MatchesDisk(image))
                throw new InvalidOperationException("图片已修改，原帖证据已失效。");
            var seen = new HashSet<string>();
            foreach (var check in fresh)
            {
                seen.Add(check.Url);
                var previous = history.Checks.FirstOrDefault(c => c.Url == check.Url);
                if (previous?.Verified == true && !check.Verified && check.Role != "repost" &&
                    check.Status != "mismatch")
                {
                    history.Checks[history.Checks.IndexOf(previous)] = previous with { Origin = "历史已验证" };
                    continue;
                }
                history.Checks.RemoveAll(c => c.Url == check.Url);
                history.Checks.Add(check);
            }

            // Preserve leads from older inboxes, never their self-reported validation status.
            foreach (var link in item.Tags.Where(t => t.Type == "source_url").Select(t => t.Value)
                         .Concat((item.SourceChecks ?? []).OfType<SourceCheck>().Select(c => c.Url))
                         .Take(96).Select(SourcePost.CleanUrl).OfType<string>())
                if (!seen.Contains(link) && !history.Checks.Any(c => c.Url == link))
                    history.Checks.Add(new(link, "unverified", "待确认"));

            history.CheckedAt = DateTimeOffset.UtcNow.UtcTicks;
            history = history with
            {
                Checks = history.Checks.Where(c => c.Verified || history.Excluded.Contains(c.Url))
                    .Concat(history.Checks.Where(c => !c.Verified && !history.Excluded.Contains(c.Url)).TakeLast(100))
                    .ToList(),
                Searches = (item.SourceSearches ?? []).OfType<SourceSearch>().Where(s =>
                    s.Platform is "微博" or "Pixiv" or "X" or "小红书" or "Bilibili" or "原帖核验"
                        or SourceTools.Sauce or SourceTools.Google &&
                    s.Status is "not-configured" or "searched" or "failed" or "timeout" or "unconfirmed"
                        or "server-tool" or "invalid-response" or "search-api").Take(8).ToList()
            };
            histories.Add(history);
            var eligible = history.Checks.Where(c => !history.Excluded.Contains(c.Url)).ToList();
            if (!SourceTools.Current.AutoApply)
            {
                tags.RemoveAll(t => t.ImageId == id && t.TypeKey is "source_url" or "source_platform");
                continue;
            }
            var selected = SourceAttribution.SelectVerified(eligible);
            if (wantUrl)
            {
                Project(url!, selected.Select(c => c.Url));
                pending.AddRange(eligible.Where(c => !c.Verified && c.Role != "repost")
                    .Select(c => new AiUnverifiedTag(id, url!.TypeId, c.Url, false, null, history.CheckedAt)));
            }
            if (wantPlatform) Project(platform!, selected.Select(c => SourceAttribution.PlatformFor(c.Url)!).Distinct());

            void Project(TagTypeDefinition type, IEnumerable<string> values)
            {
                tags.RemoveAll(t => t.ImageId == id && t.TypeKey == type.Key);
                // Keep pre-upgrade values distinct from verified records until the user reviews them.
                var legacy = _openTagAiSourcesByImage.GetValueOrDefault(id, [])
                    .Where(a => a.TypeId == type.TypeId && !a.IsNone &&
                        !TagLibraryRules.IsOpenAssignmentExpired(_tagLibrary, a) &&
                        !history.Excluded.Contains(a.Value) &&
                        !history.Checks.Any(c => (c.Verified || c.Role == "repost" || c.Status == "mismatch") &&
                            (type.Key == "source_url" ? c.Url == a.Value : SourceAttribution.PlatformFor(c.Url) == a.Value)))
                    .Select(a => new TagSuggestion(id, type.Key, a.Value, a.Confidence));
                var projected = legacy.Concat(values.Select(v => new TagSuggestion(id, type.Key, v, 0.97)))
                    .DistinctBy(t => t.ValueKey, StringComparer.OrdinalIgnoreCase)
                    .Take(type.MultiSelect ? OpenTagRules.MaxValuesPerTypePerImage : 1);
                tags.AddRange(projected.DefaultIfEmpty(new(id, type.Key, type.NoneValue.Key, 0)));
            }
        }
        return (tags, pending, histories);
    }
}
