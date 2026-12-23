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
    public string Url => Platform == "X" ? $"https://x.com/{Author}/status/{Id}" :
        $"https://www.pixiv.net/artworks/{Id}";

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
        return null;
    }
}

public sealed record SourceCheck(string Url, string Status, string? Origin = null)
{
    public bool Matched => Status is "sha256" or "visual";
    public double? ModelConfidence { get; init; }
    public string? FailureStage { get; init; }
    public long? ElapsedMs { get; init; }
}

/// <summary>Dedicated anonymous client. Never follow arbitrary model URLs or reuse provider credentials.</summary>
public sealed class SourcePostVerifier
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
            var (media, incompatible) = await GetMediaAsync(record, post, ct).ConfigureAwait(false);
            if (media.Count == 0) return new(post.Url, incompatible ? "aspect" : "unavailable") { FailureStage = stage };
            byte[]? hash = null;
            VisualSample? local = null;
            foreach (var url in media)
            {
                stage = "media";
                var bytes = await ReadAsync(url, 12 * 1024 * 1024, ct, post.Platform == "Pixiv" ? post.Url : null)
                    .ConfigureAwait(false);
                stage = "compare";
                if (bytes.Length == record.FileSize)
                {
                    if (hash is null)
                    {
                        await using var file = File.OpenRead(record.FilePath);
                        hash = await SHA256.HashDataAsync(file, ct).ConfigureAwait(false);
                    }
                    if (SHA256.HashData(bytes).AsSpan().SequenceEqual(hash)) return new(post.Url, "sha256");
                }

                ct.ThrowIfCancellationRequested();
                local ??= VisualSample.Create(ImageDecodeHelper.DecodeOriented(record, 512, verifySignature: true));
                if (local.Matches(VisualSample.Decode(bytes))) return new(post.Url, "visual");
            }
            return new(post.Url, "mismatch") { FailureStage = stage };
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            token.ThrowIfCancellationRequested();
            // Lookup, unexpected metadata and WIC errors must not discard unrelated tags.
            return new(post.Url, timeout.IsCancellationRequested ? "timeout" : "unavailable") { FailureStage = stage };
        }
    }

    private async Task<(List<string> Urls, bool Incompatible)> GetMediaAsync(ImageRecord record, SourcePost post, CancellationToken token)
    {
        var x = post.Platform == "X";
        var endpoint = x ? $"https://api.fxtwitter.com/status/{post.Id}" :
            $"https://www.pixiv.net/ajax/illust/{post.Id}/pages";
        using var doc = JsonDocument.Parse(await ReadAsync(endpoint, 1024 * 1024, token).ConfigureAwait(false));
        var root = doc.RootElement;
        JsonElement pages;
        if (x)
        {
            var tweet = root.GetProperty("tweet");
            if (tweet.GetProperty("id").ToString() != post.Id ||
                !string.Equals(tweet.GetProperty("author").GetProperty("screen_name").GetString(),
                    post.Author, StringComparison.OrdinalIgnoreCase)) return ([], false);
            pages = tweet.GetProperty("media").GetProperty("photos");
        }
        else pages = root.GetProperty("body");

        var urls = new List<string>();
        int rejected = 0;
        var start = post.Page ?? 0;
        var end = Math.Min(pages.GetArrayLength(), start + (post.Page.HasValue ? 1 : 4));
        for (var i = start; i < end; i++)
        {
            // Exclude visibly incompatible aspect ratios before downloading any pixels.
            // Dimensions alone are never a positive match.
            if (record.Width > 0 && record.Height > 0 &&
                pages[i].TryGetProperty("width", out var w) && w.ValueKind == JsonValueKind.Number &&
                pages[i].TryGetProperty("height", out var h) && h.ValueKind == JsonValueKind.Number &&
                w.TryGetInt32(out var width) && h.TryGetInt32(out var height) && width > 0 && height > 0 &&
                Math.Abs((double)width * record.Height / ((double)height * record.Width) - 1) > 0.03)
            {
                rejected++;
                continue;
            }
            if (!x && pages[i].GetProperty("urls").TryGetProperty("small", out var small) &&
                small.ValueKind == JsonValueKind.String &&
                Uri.TryCreate(small.GetString(), UriKind.Absolute, out var preview) &&
                preview.Scheme == "https" && preview.Host == "i.pximg.net" && preview.IsDefaultPort &&
                preview.UserInfo.Length == 0 && Regex.IsMatch(preview.AbsolutePath,
                    $@"^/c/540x540_70/img-master/img/[0-9/]+/{post.Id}_p{i}_master1200\.(jpg|png)$"))
            {
                urls.Add("https://i.pximg.net" + preview.AbsolutePath);
                continue;
            }
            var raw = x ? pages[i].GetProperty("url").GetString() :
                pages[i].GetProperty("urls").GetProperty("regular").GetString();
            if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                !uri.IsDefaultPort || uri.UserInfo.Length != 0) continue;
            if (x && uri.Host == "pbs.twimg.com" &&
                Regex.IsMatch(uri.AbsolutePath, @"^/media/[A-Za-z0-9_-]+\.(?:jpg|png|webp)$"))
                urls.Add("https://pbs.twimg.com" + uri.AbsolutePath + "?name=orig");
            if (!x && uri.Host == "i.pximg.net" &&
                Regex.IsMatch(uri.AbsolutePath, $@"^/img-master/img/[0-9/]+/{post.Id}_p{i}_master1200\.(jpg|png)$"))
                urls.Add("https://i.pximg.net" + uri.AbsolutePath);
        }
        return (urls, rejected > 0 && rejected == end - start);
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
    private sealed record VisualSample(double Aspect, byte[] Pixels)
    {
        private const int Size = 64;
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

        public bool Matches(VisualSample other)
        {
            if (Math.Abs(Aspect / other.Aspect - 1) > 0.012) return false;
            int delta = 0, edges = 0, disagree = 0, large = 0;
            for (var i = 0; i < Pixels.Length; i++)
            {
                var diff = Math.Abs(Pixels[i] - other.Pixels[i]);
                delta += diff;
                if (diff > 40) large++;
                if (i % 3 != 0 || i % (Size * 3) == 0) continue;
                var a = Light(i) - Light(i - 3);
                var b = other.Light(i) - other.Light(i - 3);
                if (Math.Max(Math.Abs(a), Math.Abs(b)) < 12) continue;
                edges++;
                if (a * b <= 0) disagree++;
            }
            return edges >= 80 && disagree * 20 <= edges &&
                   delta <= Pixels.Length * 6 && large * 100 <= Pixels.Length;
        }
    }
}
