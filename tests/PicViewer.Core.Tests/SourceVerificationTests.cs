using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PicViewer.Core;
using PicViewer.Core.Metadata;
using PicViewer.Core.Models;

namespace PicViewer.Core.Tests;

internal static partial class Program
{
    private static async Task TestSourceVerification()
    {
        const string id = "1234567890123456789";
        const string name = "sample_art-" + id + "-02(1).jpg";
        const string xUrl = "https://x.com/sample_art/status/" + id;
        const string pixiv = "https://www.pixiv.net/artworks/12345678";
        var hint = SourcePost.FromFileName(name)!;
        Assert(hint.Url == xUrl && hint.Page == 1, "X 帖子及从 1 开始的图片序号");
        Assert(SourcePost.FromFileName("12345678_p12_master1200 (2).jpg") is { Page: 12, Url: pixiv },
            "Pixiv 多页下载命名");
        Assert(SourcePost.FromFileName("IMG_12345678.jpg") is null &&
               SourcePost.FromFileName("12345678.jpg") is null &&
               SourcePost.FromUrl("https://x.com.evil.test/user/status/123") is null &&
               SourcePost.FromUrl("https://x.com@localhost/user/status/123") is null &&
               SourcePost.FromUrl("https://www.pixiv.net:8080/artworks/123") is null,
            "不能猜普通文件或跟随任意 URL");

        static byte[] Art(int size, bool reverse = false)
        {
            var pixels = new byte[size * size * 3];
            for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var color = (x * 16 / size + y * 8 / size) % 2 == 0 ^ reverse;
                var offset = (y * size + x) * 3;
                pixels[offset] = (byte)(color ? 200 : 35);
                pixels[offset + 1] = (byte)(color ? 155 : 64);
                pixels[offset + 2] = (byte)(y * 128 / size);
            }
            return AiImageEncoder.EncodeBitmap(BitmapSource.Create(size, size, 96, 96, PixelFormats.Rgb24,
                null, pixels, size * 3));
        }

        using var temp = new TempDirectory("post-matching");
        var gallery = Directory.CreateDirectory(Path.Combine(temp.Path, "art")).FullName;
        var original = Art(512);
        var scaled = Art(256);
        var other = Art(256, true);
        File.WriteAllBytes(Path.Combine(gallery, name), original);
        File.WriteAllBytes(Path.Combine(gallery, "ordinary.jpg"), other);
        var paths = new AppPaths(Path.Combine(temp.Path, "data"));
        var library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync([gallery]);
        var image = library.Images.Single(i => i.FileName == name);
        var second = library.Images.Single(i => i.FileName != name);
        // A renamed download can keep an embedded author, XMP source, Internet shortcut
        // and the NTFS download record at the same time.
        var renamed = Path.Combine(temp.Path, "renamed.jpg");
        var embedded = new BitmapMetadata("jpg")
        {
            Author = new System.Collections.ObjectModel.ReadOnlyCollection<string>(new[] { "ExampleArtist" }),
            Copyright = "Copyright Example"
        };
        embedded.SetQuery("/xmp/dc:source", pixiv + "?token=private");
        using (var source = new MemoryStream(original))
        using (var output = File.Create(renamed))
        {
            var frame = BitmapFrame.Create(source, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            var encoder = new JpegBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(frame, null, embedded, null));
            encoder.Save(output);
        }
        var renamedRecord = new ImageRecord { ImageId = Guid.NewGuid(), FilePath = renamed,
            FileSize = new FileInfo(renamed).Length, ModifiedUtcTicks = File.GetLastWriteTimeUtc(renamed).Ticks };
        File.WriteAllText(renamed + ".url", "[InternetShortcut]\nURL=" + xUrl + "/photo/2?s=private");
        var ntfs = new DriveInfo(Path.GetPathRoot(renamed)!).DriveFormat == "NTFS";
        if (ntfs)
            File.WriteAllText(renamed + ":Zone.Identifier",
                "[ZoneTransfer]\nReferrerUrl=" + xUrl + "?s=private\nHostUrl=https://i.pximg.net/img-original/img/2026/01/02/12345678_p1.jpg");
        var localClues = LocalSourceDiscovery.ReadMetadata(renamedRecord);
        Assert(localClues.Any(c => c.Text == "ExampleArtist") && localClues.Any(c => c.Text == "Copyright Example") &&
            localClues.Any(c => c.Origin == "内嵌来源" && c.Post?.Url == pixiv), "读取 EXIF 作者、版权与 XMP 来源");
        Assert(localClues.Any(c => c.Origin.StartsWith("下载链接") && c.Post?.Page == 1) &&
            !localClues.Any(c => c.Text.Contains("private")), "快捷方式只提取规范原帖链接");
        Assert(!ntfs || (localClues.Any(c => c.Origin.Contains("ReferrerUrl") && c.Post?.Url == xUrl) &&
            localClues.Any(c => c.Origin.Contains("HostUrl") && c.Post is { Platform: "Pixiv", Page: 1 })),
            "读取 Zone.Identifier 镜像地址与原帖");
        var marks = LocalSourceDiscovery.ParseWatermarks(["@ sample_art", "微博：画师示例", "pixiv.net / artworks / 12345678"]);
        Assert(marks.Any(c => c.Text == "@sample_art") && marks.Any(c => c.Text == "微博：画师示例") &&
            marks.Any(c => c.Post?.Url == pixiv), "水印账号、微博名与完整地址分开提取");
        Assert(SourcePost.FromUrl("https://www.pixiv.net/member_illust.php?illust_id=12345678")?.Url == pixiv,
            "旧版 Pixiv 原帖规范化");
        var badHost = false;
        var transport = new StubHttpMessageHandler((req, _, _) =>
        {
            const string preview = "https://i.pximg.net/img-master/img/2026/01/02/03/04/05/12345678_p0_master1200.jpg";
            var media = badHost ? "https://localhost/unsafe.jpg" : preview;
            HttpContent content = req.RequestUri!.Host switch
            {
                "api.fxtwitter.com" => new StringContent(JsonSerializer.Serialize(new
                {
                    tweet = new { id, author = new { screen_name = "sample_art" },
                        media = new { photos = new[] { new { url = "https://pbs.twimg.com/media/other.jpg" },
                            new { url = "https://pbs.twimg.com/media/right.jpg?name=orig" } } } }
                })),
                "www.pixiv.net" => new StringContent(JsonSerializer.Serialize(new
                    { body = new[] { new { urls = new { regular = media } } } })),
                "pbs.twimg.com" when req.RequestUri.AbsolutePath == "/media/right.jpg" => new ByteArrayContent(original),
                "i.pximg.net" => new ByteArrayContent(scaled),
                _ => throw new Exception("Unexpected lookup")
            };
            return Task.FromResult(new HttpResponseMessage { Content = content });
        });
        using var lookup = new HttpClient(transport);
        var verifier = new SourcePostVerifier(lookup);
        Assert((await verifier.CheckAsync(image, hint, default)).Status == "sha256", "X 指定图片精确匹配");
        var p = SourcePost.FromUrl(pixiv)!;
        Assert((await verifier.CheckAsync(image, p, default)).Status == "visual", "缩放与重新编码保持同图");
        Assert((await verifier.CheckAsync(second, p, default)).Status == "mismatch", "同色不同构图拒绝");
        badHost = true;
        var count = transport.Requests.Count;
        Assert((await verifier.CheckAsync(image, p, default)).Matched && transport.Requests.Count == count,
            "短期重复核验同一图片和同一原帖时复用通过结果");
        Assert(!(await verifier.CheckAsync(image with { ImageId = Guid.NewGuid() }, p, default)).Matched &&
            transport.Requests.Count == count + 1, "不请求恶意 CDN URL");
        badHost = false;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await ExpectThrowsAnyAsync<OperationCanceledException>(async () =>
            await verifier.CheckAsync(image, p, cancelled.Token), "尊重取消");

        var job = TaggingJobCodec.CreateJob(library, DateTimeOffset.Now, runId: Guid.NewGuid().ToString("N"));
        var firstInput = job.Images.Single(i => i.FileName == name);
        var secondInput = job.Images.Single(i => i.FileName != name);
        var model = new StubHttpMessageHandler((_, body, _) =>
        {
            var fallback = body.Contains("source_url", StringComparison.Ordinal);
            var result = new TaggingResultDocument
            {
                RunId = job.RunId, LibraryVersion = job.LibraryVersion,
                Items = [new TaggingResultItem
                {
                    ImageId = fallback ? secondInput.ImageId : firstInput.ImageId,
                    Tags = fallback
                        ? [new() { Type = "source_url", Value = pixiv, Confidence = 1 },
                           new() { Type = "source_platform", Value = "Pixiv", Confidence = 1 }]
                        : [new() { Type = "character", Value = "Test", Confidence = 0.9 }],
                    SourceChecks = [new(pixiv, "sha256")]
                }]
            };
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[] { new { finish_reason = "stop", message = new
                    { content = JsonSerializer.Serialize(result, TaggingJobCodec.JsonOptions) } } }
            })) });
        });
        using var http = new HttpClient(model);
        using var harness = new TaggingHarness(library, http, verifier: verifier);
        var profile = AiConnectionProfile.CreateDeepSeekResearchPreset();
        var local = await harness.TagImageAsync(profile, "mock", job, firstInput, ["source_url"]);
        Assert(model.Requests.Count == 0 && local.Items.Single().Tags.Single().Value == xUrl,
            "仅请求原帖且已命中，不发送模型请求或越界补平台");
        var mixed = await harness.TagImageAsync(profile, "mock", job, firstInput,
            ["source_url", "source_platform", "character"]);
        Assert(mixed.Items.Single().Tags.Select(t => t.Value).ToHashSet().SetEquals([xUrl, "X", "Test"]) &&
            !model.Requests.Single().Body.Contains(id) && !model.Requests.Single().Body.Contains("source_url") &&
            !model.Requests.Single().Body.Contains("source_platform"), "部分命中只请求其余类型，恢复完整范围");
        File.WriteAllText(second.FilePath + ".url", "[InternetShortcut]\nURL=" + pixiv + "?s=private");
        var mismatch = await harness.TagImageAsync(profile, "mock", job, secondInput, ["source_url", "source_platform"]);
        Assert(mismatch.Items.Single().Tags.All(t => t.Value == "none") &&
               mismatch.Items.Single().SourceChecks!.Single() is { Status: "mismatch", Origin: "下载链接 · URL" } &&
               !model.Requests.Last().Body.Contains("private") && !model.Requests.Last().Body.Contains(pixiv),
            "模型置信度 1 和伪造的证据均不能覆盖实际图片冲突");
        Assert(transport.Requests.All(r => string.IsNullOrEmpty(r.Authorization) && r.Body.Length == 0),
            "核验不发送凭证或本机数据");

        var type = library.TagLibrary.FindType("source_url")!;
        await library.ApplyAiTagSuggestionsAsync([new(image.ImageId, "source_url", pixiv, 0.99),
            new(second.ImageId, "source_url", pixiv, 0.99)]);
        Assert(SourceReview.FindSuspects(library, type).SetEquals([image.ImageId, second.ImageId]),
            "历史重复原帖纳入复核");
        await library.SetImageOpenTagsAsync(second.ImageId, type.TypeId, [pixiv]);
        Assert(SourceReview.FindSuspects(library, type).SetEquals([image.ImageId]),
            "排除手动链接，仍保留文件名冲突");
        using var queue = new AiTagQueueService(paths, library);
        await queue.InitializeAsync();
        async Task DeliverAsync(TaggingResultDocument result)
        {
            var run = (await queue.EnqueueAsync([image.ImageId], AiTagRunReasons.SingleUpdate,
                AiExecutionBinding.ForDsh(new AppSettings()))).Run!;
            result.RunId = run.RunId.ToString("N");
            Assert(await queue.WriteInboxResultAsync(run.RunId,
                JsonSerializer.Serialize(result, TaggingJobCodec.JsonOptions)), "模拟 DSH 交付");
            Equal(1, (await queue.PollAndApplyAsync()).AppliedThisPoll, "离线应用核验结果");
        }

        mismatch.Items[0].ImageId = firstInput.ImageId;
        await DeliverAsync(mismatch);
        Assert(queue.GetUnverifiedTags(image.ImageId).Any(t => t.ValueKey == pixiv) &&
            SourceReview.FindSuspects(library, type).Contains(image.ImageId), "待确认候选持久化且可以筛选");
        await DeliverAsync(mixed);
        Assert(queue.GetUnverifiedTags(image.ImageId).Count == 0 &&
            library.OpenTagAssignments.Single(t => t.ImageId == image.ImageId && t.TypeId == type.TypeId).Value == xUrl &&
            !SourceReview.FindSuspects(library, type).Contains(image.ImageId), "匹配结果离线回写并移除旧候选");
        library.Shutdown();
    }
}
