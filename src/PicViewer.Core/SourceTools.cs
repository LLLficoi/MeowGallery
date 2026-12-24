using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed record SourceToolOptions(
    bool SauceNao = false, bool GoogleVision = false, bool Pixiv = false, bool FxTwitter = false,
    bool Weibo = false, bool Bilibili = false, bool Xiaohongshu = false,
    int Depth = 1, long EnabledAt = 0, bool AutoApply = true)
{
    public bool CanRead(string platform) => platform switch
    {
        "Pixiv" => Pixiv, "X" => FxTwitter, "微博" => Weibo,
        "Bilibili" => Bilibili, "小红书" => Xiaohongshu, _ => false
    };

    public int PostLimit => Depth switch { 0 => 10, 2 => 80, _ => 30 };
}

// Each catalog grants access separately. Secrets never travel with the portable library.
public sealed class SourceTools
{
    private readonly string _file;
    private readonly string _prefix;
    private readonly IAiCredentialStore _credentials;
    private readonly object _gate = new();
    private volatile SourceToolOptions _current;
    private CancellationTokenSource _valid = new();

    internal CancellationToken Revocation(SourceToolOptions options)
    {
        lock (_gate) return ReferenceEquals(options, Current) ? _valid.Token : new CancellationToken(true);
    }
    public SourceToolOptions Current => _current;
    public const string Sauce = "SauceNAO";
    public const string Google = "Google Vision";

    public SourceTools(string root, Guid storeId, IAiCredentialStore credentials)
    {
        _credentials = credentials;
        _prefix = $"MeowGallery/Source/{storeId:N}/";
        _file = Path.Combine(root, $"source-tools-{storeId:N}.json");
        _current = new();
        try
        {
            if (File.Exists(_file))
                _current = JsonSerializer.Deserialize<SourceToolOptions>(File.ReadAllText(_file)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    public bool HasKey(string service) => !string.IsNullOrWhiteSpace(Key(service));
    private string? Key(string service) =>
        _credentials.TryRead(_prefix + service, out var key, out _) ? key : null;

    public void Save(SourceToolOptions options, string sauceKey, string googleKey,
        bool clearSauce = false, bool clearGoogle = false)
    {
        lock (_gate)
        {
            void Update(string name, string value, bool clear)
            {
                if (clear ? !_credentials.TryDelete(_prefix + name, out _) :
                    !string.IsNullOrWhiteSpace(value) && !_credentials.TryWrite(_prefix + name, value.Trim(), out _))
                    throw new IOException("无法更新本机凭据，请检查 Windows 凭据管理器。");
            }

            Update(Sauce, sauceKey, clearSauce);
            Update(Google, googleKey, clearGoogle);
            options = options with { EnabledAt = DateTimeOffset.UtcNow.UtcTicks, Depth = Math.Clamp(options.Depth, 0, 2) };
            File.WriteAllText(_file + ".tmp", JsonSerializer.Serialize(options));
            File.Move(_file + ".tmp", _file, overwrite: true);
            var previous = _valid;
            _valid = new();
            _current = options;
            previous.Cancel();
            previous.Dispose();
        }
    }

    internal SourceToolOptions ForJob(DateTimeOffset created)
    {
        var current = Current;
        return current.EnabledAt > 0 && created.UtcTicks >= current.EnabledAt ? current : new();
    }

    private static readonly HttpClient SearchClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, MaxConnectionsPerServer = 2,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });

    public async Task<(IReadOnlyList<string> Links, IReadOnlyList<SourceSearch> Results)> FindCandidatesAsync(
        ImageRecord image, CancellationToken token)
    {
        var options = Current;
        var results = new List<SourceSearch>();
        if (!AiImageVersion.MatchesDisk(image)) throw new InvalidOperationException("图片已变化或不可用。");
        var urls = await Task.Run(() => SearchAsync(options, () => AiImageEncoder.EncodeJpegForRecord(image, 1024),
            results, token, beforeSend: ct =>
            {
                ct.ThrowIfCancellationRequested();
                if (!AiImageVersion.MatchesDisk(image)) throw new IOException("图片已变化。");
                return Task.CompletedTask;
            }), token).ConfigureAwait(false);
        return (urls, results);
    }

    internal async Task<List<string>> SearchAsync(SourceToolOptions options, Func<byte[]> jpeg,
        List<SourceSearch> results, CancellationToken token, HttpClient? client = null,
        Func<CancellationToken, Task>? beforeSend = null)
    {
        var urls = new List<string>();
        byte[]? bytes = null;
        foreach (var provider in new[] { Sauce, Google })
        {
            token.ThrowIfCancellationRequested();
            if (!ReferenceEquals(options, Current)) break;
            if (!(provider == Sauce ? options.SauceNao : options.GoogleVision)) continue;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token, Revocation(options));
            timeout.CancelAfter(TimeSpan.FromSeconds(12));
            try
            {
                var key = Key(provider);
                if (string.IsNullOrWhiteSpace(key))
                {
                    results.Add(new(provider, "not-configured"));
                    continue;
                }
                bytes ??= jpeg();
                if (bytes.Length > 4 * 1024 * 1024) throw new InvalidDataException();
                using var request = Request(provider, key, bytes);
                if (beforeSend != null) await beforeSend(token).ConfigureAwait(false);
                if (!ReferenceEquals(options, Current)) break;
                using var response = await (client ?? SearchClient).SendAsync(request,
                    HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await response.Content.LoadIntoBufferAsync(2 * 1024 * 1024, timeout.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(timeout.Token)
                    .ConfigureAwait(false));
                var found = Parse(provider, doc.RootElement).Select(SourcePost.CleanUrl).OfType<string>()
                    .Distinct().Take(20).ToList();
                results.Add(new(provider, "searched", found.Count));
                urls.AddRange(found);
                if (options.Depth == 0) break;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or OperationCanceledException
                or JsonException or InvalidOperationException or FormatException or KeyNotFoundException or ArgumentException)
            {
                token.ThrowIfCancellationRequested();
                results.Add(new(provider, ex is OperationCanceledException ? "timeout" : "failed"));
            }
        }
        return ReferenceEquals(options, Current) ? urls.Distinct().ToList() : [];
    }

    private static HttpRequestMessage Request(string provider, string key, byte[] bytes)
    {
        if (provider == Sauce)
        {
            var image = new ByteArrayContent(bytes);
            image.Headers.ContentType = new("image/jpeg");
            return new(HttpMethod.Post, "https://saucenao.com/search.php")
            {
                Content = new MultipartFormDataContent
                {
                    { new StringContent(key), "api_key" }, { new StringContent("2"), "output_type" },
                    { new StringContent("12"), "numres" }, { image, "file", "image.jpg" }
                }
            };
        }
        var request = new HttpRequestMessage(HttpMethod.Post, "https://vision.googleapis.com/v1/images:annotate")
        {
            Content = JsonContent.Create(new { requests = new[] { new {
                image = new { content = bytes }, features = new[] { new { type = "WEB_DETECTION", maxResults = 20 } }
            } } })
        };
        request.Headers.Add("X-Goog-Api-Key", key);
        return request;
    }

    private static IEnumerable<string> Parse(string provider, JsonElement root)
    {
        if (provider == Sauce)
        {
            if (root.TryGetProperty("header", out var header) && header.TryGetProperty("status", out var status)
                && status.GetInt32() < 0) throw new InvalidDataException();
            foreach (var item in root.GetProperty("results").EnumerateArray())
                if (item.GetProperty("data").TryGetProperty("ext_urls", out var links) &&
                    links.ValueKind == JsonValueKind.Array)
                    foreach (var link in links.EnumerateArray())
                        if (link.GetString() is { } url) yield return url;
        }
        else
        {
            var response = root.GetProperty("responses").EnumerateArray().First();
            if (response.TryGetProperty("error", out _)) throw new InvalidDataException();
            if (response.TryGetProperty("webDetection", out var detection) &&
                detection.TryGetProperty("pagesWithMatchingImages", out var pages))
                foreach (var page in pages.EnumerateArray())
                    if (page.GetProperty("url").GetString() is { } url) yield return url;
        }
    }
}

public sealed partial class LibraryService
{
    private SourceTools? _sourceTools;
    public SourceTools SourceTools => LazyInitializer.EnsureInitialized(ref _sourceTools,
        () => new SourceTools(_paths.ConfigRoot, _store.StoreId, new WindowsCredentialStore()));
}
