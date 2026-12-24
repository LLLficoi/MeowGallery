using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PicViewer.Core.Imaging;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed record SourcePost(string Platform, string Id, string Author = "", int? Page = null)
{
    public string Url => Platform switch
    {
        "X" => $"https://x.com/{Author}/status/{Id}",
        "Pixiv" => $"https://www.pixiv.net/artworks/{Id}",
        "微博" => Author.Length > 0 ? $"https://weibo.com/{Author}/{Id}" : $"https://m.weibo.cn/detail/{Id}",
        "小红书" => $"https://www.xiaohongshu.com/explore/{Id}",
        "Bilibili" => $"https://www.bilibili.com/opus/{Id}",
        _ => ""
    };

    public static string? CleanUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048 || !SourceAttribution.IsPostLink(url)) return null;
        var value = FromUrl(url)?.Url ?? new Uri(url).GetLeftPart(UriPartial.Path);
        return value.Length <= OpenTagRules.MaxValueLength ? value : null;
    }

    public static SourcePost? FromFileName(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        var x = Regex.Match(stem, @"^([A-Za-z0-9_]{1,15})-([1-9][0-9]{14,19})-0?([1-4])(?: ?\([0-9]+\))?$");
        if (x.Success) return new("X", x.Groups[2].Value, x.Groups[1].Value, int.Parse(x.Groups[3].Value) - 1);
        // Downloaders may append "-Title (copy number)". Only the ID and page are lookup hints.
        var p = Regex.Match(stem, @"^([1-9][0-9]{4,9})_p([0-9]{1,4})(?:_master1200)?(?:- *\S.*| ?\([0-9]+\))?$");
        return p.Success ? new("Pixiv", p.Groups[1].Value, Page: int.Parse(p.Groups[2].Value)) : null;
    }

    public static SourcePost? FromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http") ||
            !uri.IsDefaultPort || uri.UserInfo.Length > 0) return null;
        if (uri.Host is "x.com" or "www.x.com" or "twitter.com" or "www.twitter.com" or "mobile.twitter.com")
        {
            var x = Regex.Match(uri.AbsolutePath, @"^/([A-Za-z0-9_]{1,15})/status/([1-9][0-9]{0,19})(?:/photo/([1-4]))?/?$");
            if (x.Success) return new("X", x.Groups[2].Value, x.Groups[1].Value,
                x.Groups[3].Success ? int.Parse(x.Groups[3].Value) - 1 : null);
        }
        if (uri.Host is "www.pixiv.net" or "pixiv.net")
        {
            if (uri.AbsolutePath == "/member_illust.php")
            {
                var legacy = Regex.Match(uri.Query, @"[?&]illust_id=([1-9][0-9]{0,9})(?:&|$)");
                if (legacy.Success) return new("Pixiv", legacy.Groups[1].Value);
            }
            var p = Regex.Match(uri.AbsolutePath, @"^/(?:[a-z]{2}/)?artworks/([1-9][0-9]{0,9})/?$");
            if (p.Success) return new("Pixiv", p.Groups[1].Value);
        }
        var path = uri.AbsolutePath;
        if (uri.Host is "weibo.com" or "www.weibo.com")
        {
            var w = Regex.Match(path, @"^/([1-9][0-9]{3,19})/([a-zA-Z0-9]{5,20})/?$");
            if (w.Success) return new("微博", w.Groups[2].Value, w.Groups[1].Value);
        }
        if (uri.Host is "m.weibo.cn" or "weibo.cn")
        {
            var w = Regex.Match(path, @"^/(?:detail|status)/([1-9][0-9]{4,19})/?$");
            if (w.Success) return new("微博", w.Groups[1].Value);
        }
        if (uri.Host is "www.bilibili.com" or "t.bilibili.com" or "bilibili.com")
        {
            var b = Regex.Match(path, uri.Host == "t.bilibili.com" ? @"^/([1-9][0-9]{4,19})/?$" :
                @"^/opus/([1-9][0-9]{4,19})/?$");
            if (b.Success) return new("Bilibili", b.Groups[1].Value);
        }
        if (uri.Host is "www.xiaohongshu.com" or "xiaohongshu.com")
        {
            var n = Regex.Match(path, @"^/(?:explore|discovery/item)/([a-fA-F0-9]{16,32})/?$");
            if (n.Success) return new("小红书", n.Groups[1].Value.ToLowerInvariant());
        }
        return null;
    }
}

public sealed record SourceCheck(string Url, string Status, string? Origin = null)
{
    public bool Matched => Status is "sha256" or "visual";
    public int? Attachment { get; init; }
    public string? Publisher { get; init; }
    public string? Role { get; init; }
    public string? Attribution { get; init; }
    public bool Verified => Matched && Attachment is > 0 && !string.IsNullOrWhiteSpace(Publisher) &&
        Role is "creator" or "photographer" or "coser" or "official" &&
        Attribution is "original-work" or "signed-credit";
    public double? ModelConfidence { get; init; }
    public string? FailureStage { get; init; }
    public long? ElapsedMs { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> RelatedPosts { get; init; } = [];
}

/// <summary>Dedicated anonymous client. Never follow arbitrary model URLs or reuse provider credentials.</summary>
public sealed partial class SourcePostVerifier
{
    private static readonly HttpClient Anonymous = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, MaxConnectionsPerServer = 4,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });
    public static SourcePostVerifier Shared { get; } = new();
    private static readonly SemaphoreSlim Slots = new(2);
    private readonly record struct MatchKey(Guid Image, string Version, SourcePost Post);
    private readonly Dictionary<MatchKey, (long Expires, SourceCheck Result)> _matches = new();
    private readonly HttpClient _client;
    public SourcePostVerifier(HttpClient? client = null) => _client = client ?? Anonymous;

    public async Task<SourceCheck> CheckAsync(ImageRecord record, SourcePost post, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (SourcePost.FromUrl(post.Url) is not { } parsed || parsed != (post with { Page = null }) || post.Page < 0)
            return new(post.Url, "unsupported");
        if (!AiImageVersion.MatchesDisk(record)) return new(post.Url, "unavailable");
        var key = new MatchKey(record.ImageId, AiImageVersion.FromRecord(record), post);
        await Slots.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (record.ImageId != Guid.Empty)
            {
                lock (_matches)
                    if (_matches.TryGetValue(key, out var cached) && cached.Expires > Environment.TickCount64)
                        return cached.Result;
            }
            var started = Environment.TickCount64;
            var result = await CompareAsync(record, post, token).ConfigureAwait(false);
            var check = result with { ElapsedMs = Environment.TickCount64 - started };
            if (check.Matched && record.ImageId != Guid.Empty && AiImageVersion.MatchesDisk(record))
            {
                lock (_matches)
                {
                    if (_matches.Count >= 256) _matches.Remove(_matches.MinBy(p => p.Value.Expires).Key);
                    _matches[key] = (Environment.TickCount64 + 600_000, check);
                }
            }
            return check;
        }
        finally { Slots.Release(); }
    }

    private async Task<SourceCheck> CompareAsync(ImageRecord record, SourcePost post, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        var ct = timeout.Token;
        var stage = "post";
        try
        {
            var publication = await GetMediaAsync(post, ct).ConfigureAwait(false);
            if (publication.Media.Count == 0)
                return new(post.Url, "unavailable") { FailureStage = stage };
            byte[]? hash = null;
            VisualSample? local = null;
            bool unread = publication.Incomplete;
            foreach (var attachment in publication.Media.OrderByDescending(a => a.Index == post.Page))
            {
                stage = "media";
                try
                {
                    var bytes = await ReadAsync(attachment.Url, 12 * 1024 * 1024, ct,
                        post.Platform == "Pixiv" ? post.Url : null).ConfigureAwait(false);
                    stage = "compare";
                    bool exact = false;
                    if (bytes.Length == record.FileSize)
                    {
                        if (hash is null)
                        {
                            await using var file = File.OpenRead(record.FilePath);
                            hash = await SHA256.HashDataAsync(file, ct).ConfigureAwait(false);
                        }
                        exact = SHA256.HashData(bytes).AsSpan().SequenceEqual(hash);
                    }
                    ct.ThrowIfCancellationRequested();
                    if (!exact)
                    {
                        local ??= VisualSample.Create(ImageDecodeHelper.DecodeOriented(record, 512, verifySignature: true));
                        if (!local.Matches(VisualSample.Decode(bytes))) continue;
                    }
                    var author = publication.Author;
                    if (post.Platform == "Pixiv")
                        author = await PixivAuthorAsync(post, ct).ConfigureAwait(false);
                    return new(post.Url, exact ? "sha256" : "visual")
                    {
                        Attachment = attachment.Index + 1, Publisher = author.Name, Role = author.Role,
                        Attribution = author.Evidence, RelatedPosts = author.Links ?? []
                    };
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    unread = true;
                }
            }
            return new(post.Url, unread ? "incomplete" : "mismatch") { FailureStage = unread ? "media" : "compare" };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            return new(post.Url, timeout.IsCancellationRequested ? "timeout" : "unavailable") { FailureStage = stage };
        }
    }

    private sealed record Publisher(string? Name = null, string? Role = null, string? Evidence = null,
        IReadOnlyList<string>? Links = null);
    private sealed record Publication(Publisher Author)
    {
        public List<(int Index, string Url)> Media { get; } = [];
        public bool Incomplete { get; set; }
    }

    private static string Field(JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var field) &&
        field.ValueKind is JsonValueKind.String or JsonValueKind.Number ? field.ToString() : "";

    // Keep only a normalized account and the type of evidence, never post text.
    private static Publisher Identify(string name, string text, bool original = false)
    {
        var links = Regex.Matches(text, @"https?://[a-zA-Z0-9._/-]{6,250}", RegexOptions.None,
                TimeSpan.FromMilliseconds(150))
            .Select(m => SourcePost.FromUrl(m.Value)?.Url).OfType<string>().Distinct().Take(6).ToArray();
        if (name.Length is 0 or > 80 || name.Any(char.IsControl)) return new();
        if (Regex.IsMatch(text, @"(?i)(?:^|\s)(?:RT @|repost(?:ed)?\b|credits? to\b|art by @)|(?:转发微博|图源[:：]|搬运自|转载自|転載元)"))
            return new(name, "repost", Links: links);
        if (original) return new(name, "creator", "original-work", links);
        // A self-credit still needs independent corroboration from this image's metadata or signature.
        var role = Regex.IsMatch(text, @"(?i)\b(?:photo(?:graphy)? by me|I shot this)\b|本人摄影|我拍的") ? "photographer" :
            Regex.IsMatch(text, @"(?i)\b(?:my cosplay|cosplay by me)\b|本人出镜|我的cos") ? "coser" :
            Regex.IsMatch(text, @"(?i)\b(?:my art(?:work)?|drawn by me|I drew this)\b|我的原创|我画的|描きました") ? "creator" : null;
        return new(name, role, role is null ? null : "self-credit", links);
    }

    private async Task<Publisher> PixivAuthorAsync(SourcePost post, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(await ReadAsync($"https://www.pixiv.net/ajax/illust/{post.Id}",
                1024 * 1024, ct).ConfigureAwait(false));
            var work = doc.RootElement.GetProperty("body");
            if (Field(work, "id") != post.Id || !Regex.IsMatch(Field(work, "userId"), "^[0-9]+$")) return new();
            var text = Field(work, "description");
            // Work ownership alone also covers uploads of someone else's work.
            if (Regex.IsMatch(text, @"(?i)转载|搬运|転載(?!禁止|不可)|repost(?:ed)? from|artist[:：]\s*@"))
                return new(Field(work, "userName"), "repost");
            var original = work.TryGetProperty("isOriginal", out var flag) && flag.ValueKind == JsonValueKind.True;
            return Identify(Field(work, "userName"), text, original);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return new(); }
    }

    private async Task<Publication> GetMediaAsync(SourcePost post, CancellationToken token)
    {
        if (post.Platform is not ("X" or "Pixiv")) return await ReadSocialAsync(post, token).ConfigureAwait(false);
        var x = post.Platform == "X";
        var endpoint = x ? $"https://api.fxtwitter.com/status/{post.Id}" :
            $"https://www.pixiv.net/ajax/illust/{post.Id}/pages";
        using var doc = JsonDocument.Parse(await ReadAsync(endpoint, 1024 * 1024, token).ConfigureAwait(false));
        var root = doc.RootElement;
        JsonElement pages;
        var author = new Publisher();
        if (x)
        {
            var tweet = root.GetProperty("tweet");
            var screenName = Field(tweet.GetProperty("author"), "screen_name");
            if (Field(tweet, "id") != post.Id || !string.Equals(screenName, post.Author,
                    StringComparison.OrdinalIgnoreCase)) return new(author);
            author = Identify(screenName, Field(tweet, "text"));
            pages = tweet.GetProperty("media").GetProperty("photos");
        }
        else pages = root.GetProperty("body");

        var publication = new Publication(author);
        foreach (int i in PageIndexes(pages, post, publication))
        {
            string? url = null;
            if (x)
            {
                var raw = Field(pages[i], "url");
                if (Uri.TryCreate(raw, UriKind.Absolute, out var uri) && uri.Host == "pbs.twimg.com" &&
                    uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo.Length == 0 &&
                    Regex.IsMatch(uri.AbsolutePath, @"^/media/[A-Za-z0-9_-]+\.(?:jpg|png|webp)$"))
                    url = "https://pbs.twimg.com" + uri.AbsolutePath + "?name=orig";
            }
            else if (pages[i].TryGetProperty("urls", out var urls))
            {
                foreach (var key in new[] { "regular", "small" })
                {
                    if (!Uri.TryCreate(Field(urls, key), UriKind.Absolute, out var uri) ||
                        uri.Host != "i.pximg.net" || uri.Scheme != "https" || !uri.IsDefaultPort ||
                        uri.UserInfo.Length != 0 || !Regex.IsMatch(uri.AbsolutePath,
                            $@"^/(?:c/540x540_70/)?img-master/img/[0-9/]+/{post.Id}_p{i}_master1200\.(jpg|png)$")) continue;
                    url = "https://i.pximg.net" + uri.AbsolutePath;
                    break;
                }
            }
            if (url != null) publication.Media.Add((i, url));
            else publication.Incomplete = true;
        }
        return publication;
    }

    private static IEnumerable<int> PageIndexes(JsonElement pages, SourcePost post, Publication publication)
    {
        int count = pages.GetArrayLength();
        publication.Incomplete = count > 20;
        if (post.Page is int preferred && preferred >= 0 && preferred < count) yield return preferred;
        for (var i = 0; i < Math.Min(count, 20); i++)
            if (i != post.Page) yield return i;
    }

    private async Task<byte[]> ReadAsync(string url, int limit, CancellationToken token, string? referer = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("MeowGallery/1.0");
        if (referer != null) request.Headers.Referrer = new Uri(referer);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var bytes = new MemoryStream();
        var buffer = new byte[32768];
        int n;
        while ((n = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
        {
            if (bytes.Length + n > limit) throw new InvalidDataException();
            bytes.Write(buffer, 0, n);
        }
        return bytes.ToArray();
    }

    // Compare a low-resolution colour grid and directional luminance differences. A similar
    // palette, a blank canvas or a shared aspect ratio is insufficient evidence.
    internal sealed record VisualSample(double Aspect, byte[] Pixels)
    {
        private const int Size = 128;
        public static VisualSample Decode(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.None);
            if (decoder is not (JpegBitmapDecoder or PngBitmapDecoder)) throw new InvalidDataException();
            var frame = decoder.Frames[0];
            if ((long)frame.PixelWidth * frame.PixelHeight > 48_000_000 ||
                Math.Min(frame.PixelWidth, frame.PixelHeight) < 96) throw new InvalidDataException();
            stream.Position = 0;
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.StreamSource = stream;
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            if (frame.PixelWidth > frame.PixelHeight) bitmap.DecodePixelWidth = Math.Min(frame.PixelWidth, 512);
            else bitmap.DecodePixelHeight = Math.Min(frame.PixelHeight, 512);
            bitmap.EndInit();
            return Create(bitmap);
        }

        public static VisualSample Create(BitmapSource source)
        {
            var scaled = new TransformedBitmap(source, new ScaleTransform(
                (double)Size / source.PixelWidth, (double)Size / source.PixelHeight));
            var rgb = new FormatConvertedBitmap(scaled, PixelFormats.Rgb24, null, 0);
            var pixels = new byte[Size * Size * 3];
            rgb.CopyPixels(pixels, Size * 3, 0);
            return new((double)source.PixelWidth / source.PixelHeight, pixels);
        }

        private int Light(int i) => (Pixels[i] + 2 * Pixels[i + 1] + Pixels[i + 2]) / 4;

        public bool Matches(VisualSample other) => Compare(other, false) || Compare(other, true);

        private bool Compare(VisualSample other, bool mirrored)
        {
            if (Math.Abs(Aspect / other.Aspect - 1) > 0.012) return false;
            int delta = 0, edges = 0, disagree = 0, large = 0;
            // Reject concentrated changes (eyes, mouth, hand) hidden by a similar background.
            Span<int> tiles = stackalloc int[16 * 16];
            tiles.Clear();
            for (var i = 0; i < Pixels.Length; i++)
            {
                int x = i / 3 % Size;
                int j = mirrored ? i + (Size - 1 - 2 * x) * 3 : i;
                var diff = Math.Abs(Pixels[i] - other.Pixels[j]);
                var tile = (i / (Size * 3) / 8) * 16 + x / 8;
                tiles[tile] += diff;
                if (tiles[tile] > 8 * 8 * 3 * 19) return false;
                delta += diff;
                if (diff > 40) large++;
                if (i % 3 != 0 || i % (Size * 3) == 0) continue;
                var a = Light(i) - Light(i - 3);
                var b = other.Light(j) - other.Light(mirrored ? j + 3 : j - 3);
                if (Math.Max(Math.Abs(a), Math.Abs(b)) < 12) continue;
                edges++;
                if (a * b <= 0) disagree++;
            }
            return edges >= 80 && disagree * 20 <= edges &&
                   delta <= Pixels.Length * 6 && large * 100 <= Pixels.Length;
        }
    }
}
