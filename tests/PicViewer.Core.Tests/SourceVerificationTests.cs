using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PicViewer.Core;
using PicViewer.Core.Metadata;
using PicViewer.Core.Models;
using PicViewer.Core.Sqlite;

namespace PicViewer.Core.Tests;

internal static partial class Program
{
    private static async Task TestSourceVerification()
    {
        const string id = "1234567890123456789";
        const string name = "sample_art-" + id + "-02(1).jpg";
        const string xUrl = "https://x.com/sample_art/status/" + id;
        const string pixiv = "https://www.pixiv.net/artworks/12345678";
        const string titledName = "12345678_p0-Title(1).jpg";
        var hint = SourcePost.FromFileName(name)!;
        Assert(hint.Url == xUrl && hint.Page == 1, "X 帖子及从 1 开始的图片序号");
        Assert(SourcePost.FromFileName("12345678_p12_master1200 (2).jpg") is { Page: 12, Url: pixiv },
            "Pixiv 多页下载命名");
        Assert(SourcePost.FromFileName(titledName) is { Page: 0, Url: pixiv } &&
               SourcePost.FromFileName("12345678_p12-作品 名称-春.png") is { Page: 12, Url: pixiv },
            "Pixiv 标题和副本编号不改变作品号与页码");
        Assert(SourcePost.FromFileName("IMG_12345678.jpg") is null &&
               SourcePost.FromFileName("12345678.jpg") is null &&
               SourcePost.FromFileName("12345678_p0-.jpg") is null &&
               SourcePost.FromFileName("12345678_p12345-Title.jpg") is null &&
               SourcePost.FromFileName("12345678_p0Title.jpg") is null &&
               SourcePost.FromUrl("https://x.com.evil.test/user/status/123") is null &&
               SourcePost.FromUrl("https://x.com@localhost/user/status/123") is null &&
               SourcePost.FromUrl("https://www.pixiv.net:8080/artworks/123") is null,
            "不能猜普通文件或跟随任意 URL");

        static byte[] Art(int size, bool reverse = false, bool variant = false)
        {
            var pixels = new byte[size * size * 3];
            for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var color = (x * 16 / size + y * 8 / size) % 2 == 0 ^ reverse;
                if (variant && x * 16 / size == 7 && y * 16 / size == 8) color = !color;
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
        var other = Art(256, true, variant: true);
        var reference = SourcePostVerifier.VisualSample.Decode(original);
        Assert(reference.Matches(SourcePostVerifier.VisualSample.Decode(Art(256, true))), "水平镜像仍可核验");
        Assert(!reference.Matches(SourcePostVerifier.VisualSample.Decode(Art(256, variant: true))),
            "局部改变的差分图不能凭全图相似度自动收录");
        File.WriteAllBytes(Path.Combine(gallery, name), original);
        File.WriteAllBytes(Path.Combine(gallery, "ordinary.jpg"), other);
        File.WriteAllBytes(Path.Combine(gallery, titledName), original);
        var paths = new AppPaths(Path.Combine(temp.Path, "data"));
        var library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync([gallery]);
        var image = library.Images.Single(i => i.FileName == name);
        var second = library.Images.Single(i => i.FileName == "ordinary.jpg");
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
                "www.pixiv.net" when req.RequestUri.AbsolutePath == "/ajax/illust/12345678" =>
                    new StringContent(JsonSerializer.Serialize(new { body = new { id = "12345678", userId = "34567",
                        userName = "ExampleArtist", isOriginal = true } })),
                "www.pixiv.net" => new StringContent(JsonSerializer.Serialize(new
                    { body = new[] { new { urls = new { regular = media } } } })),
                "pbs.twimg.com" when req.RequestUri.AbsolutePath == "/media/other.jpg" => new ByteArrayContent(other),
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
        Assert((await verifier.CheckAsync(image with { ImageId = Guid.NewGuid() }, p, default))
            is { Matched: false, FailureStage: "post", ElapsedMs: >= 0 } &&
            transport.Requests.Count == count + 1, "不请求恶意 CDN URL");
        badHost = false;
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await ExpectThrowsAnyAsync<OperationCanceledException>(async () =>
            await verifier.CheckAsync(image, p, cancelled.Token), "尊重取消");

        library.SourceTools.Save(new(Pixiv: true, FxTwitter: true), "", "");
        await TestSocialMedia(image, original, other);
        var job = TaggingJobCodec.CreateJob(library, DateTimeOffset.Now, runId: Guid.NewGuid().ToString("N"));
        var firstInput = job.Images.Single(i => i.FileName == name);
        var secondInput = job.Images.Single(i => i.FileName == second.FileName);
        var titledInput = job.Images.Single(i => i.FileName == titledName);
        const string bili = "https://www.bilibili.com/opus/1234567890123456789";
        var aiScore = 0.90;
        var aiLink = bili;
        var invalidReply = false;
        var urlOnly = true;
        var model = new StubHttpMessageHandler((_, body, _) =>
        {
            var input = job.Images.Single(i => body.Contains(i.ImageId, StringComparison.Ordinal));
            var result = new TaggingResultDocument
            {
                RunId = job.RunId, LibraryVersion = job.LibraryVersion,
                Items = [new TaggingResultItem
                {
                    ImageId = input.ImageId,
                    Tags = input == secondInput
                        ? [new() { Type = "source_url", Value = pixiv, Confidence = 0.89 },
                           new() { Type = "source_platform", Value = "Pixiv", Confidence = 0.80 }]
                        : [new() { Type = "character", Value = "Test", Confidence = 0.9 },
                           new() { Type = "source_url", Value = aiLink, Confidence = aiScore },
                           new() { Type = "source_platform", Value = "none", Confidence = 0.5 }],
                    SourceChecks = [new(pixiv, "sha256")], ModelSourceUrlCount = 99
                }]
            };
            if (urlOnly) result.Items[0].Tags.RemoveAll(t => t.Type != "source_url");
            if (invalidReply)
            {
                result.Items[0].Tags = [new() { Type = "source_url", Value = "private-value", Confidence = 1 },
                    new() { Type = "private-type", Value = "private-value", Confidence = 1 }];
            }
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
        Assert(model.Requests.Count == 1 && local.Items.Single().Tags.All(t => t.Type == "source_url") &&
            local.Items.Single().Tags.Single().Value == "none" &&
            local.Items.Single().SourceChecks!.Any(c => c.Url == xUrl && c.Matched && !c.Verified && c.Attachment == 2),
            "仅请求原帖时本地命中仍搜索其他平台，不越界补平台");
        urlOnly = false;
        count = transport.Requests.Count;
        var mixed = await harness.TagImageAsync(profile, "mock", job, firstInput,
            ["source_url", "source_platform", "character"]);
        Assert(mixed.Items.Single().Tags.Select(t => t.Value).ToHashSet().SetEquals(["none", "Test"]) &&
            mixed.Items.Single().SourceChecks!.Single(c => c.Url == bili) is { Status: "not-configured", ModelConfidence: 0.9, Matched: false } &&
            mixed.Items.Single().ModelSourceUrlCount == 1 && transport.Requests.Count == count &&
            !model.Requests.Last().Body.Contains(id) && model.Requests.Last().Body.Contains("source_url") &&
            model.Requests.Last().Body.Contains("source_platform") && model.Requests.Last().Body.Contains("indexed preview"),
            "缺少发布者证据的同图和仅有模型高分的原帖都不自动收录");
        aiScore = 0.899;
        var fallbackResult = await harness.TagImageAsync(profile, "mock", job, firstInput,
            ["source_url", "source_platform", "character"]);
        Assert(fallbackResult.Items.Single().Tags.Select(t => t.Value).ToHashSet().SetEquals(["none", "Test"]),
            "低分也不放宽发布者要求");
        aiLink = "none";
        var titledResult = await harness.TagImageAsync(profile, "mock", job, titledInput,
            ["source_url", "source_platform", "character"]);
        var titled = titledResult.Items.Single();
        Assert(titled.ModelSourceUrlCount == 0 &&
               titled.SourceChecks!.Single() is { Origin: "下载文件名", Status: "visual", Url: pixiv } &&
               titled.Tags.Single(t => t.Type == "source_url").Value == pixiv &&
               titled.Tags.Single(t => t.Type == "source_platform").Value == "Pixiv",
            "模型没有候选时通过带标题文件名核验同图并回填 Pixiv 和原帖");
        aiLink = "https://www.bilibili.com@localhost/opus/123";
        aiScore = 1;
        var unsafeResult = await harness.TagImageAsync(profile, "mock", job, firstInput,
            ["source_url", "source_platform", "character"]);
        Assert(unsafeResult.Items.Single().Tags.All(t => t.Value != aiLink), "高置信度不能放行带用户信息的本地链接");
        File.WriteAllText(second.FilePath + ".url", "[InternetShortcut]\nURL=" + pixiv + "?s=private");
        var mismatch = await harness.TagImageAsync(profile, "mock", job, secondInput, ["source_url", "source_platform"]);
        Assert(mismatch.Items.Single().Tags.All(t => t.Value == "none") &&
               mismatch.Items.Single().SourceChecks!.Single() is
                   { Status: "mismatch", Origin: "下载链接 · URL", FailureStage: "compare" } &&
               mismatch.Items.Single().ModelSourceUrlCount == 1 &&
               !model.Requests.Last().Body.Contains("private") && !model.Requests.Last().Body.Contains(pixiv),
            "低置信度和模型伪造的证据不能覆盖图片冲突");
        Assert(transport.Requests.All(r => string.IsNullOrEmpty(r.Authorization) && r.Body.Length == 0),
            "核验不发送凭证或本机数据");

        await TestPlatformSearchAsync(library, verifier, job, titledInput);

        invalidReply = true;
        try
        {
            await harness.TagImageAsync(profile, "mock", job, secondInput, ["source_url", "source_platform"]);
            throw new Exception("不能接受越界模型结果");
        }
        catch (AiRequestException ex) when (ex.Category == AiErrorCategory.InvalidResult)
        {
            var diagnostic = ex.ToDiagnostic();
            Assert(diagnostic.Contains("模型结果") && diagnostic.Contains("mismatch") &&
                diagnostic.Contains("source_platform") &&
                !diagnostic.Contains("private") && !diagnostic.Contains(id) && !diagnostic.Contains(name),
                "保留原帖核验与模型越界、缺项诊断，不输出原始响应、地址或路径");
        }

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

        // A forged check in an inbox cannot replace a real, run-bound worker receipt.
        mixed.Items[0].SourceChecks = [new(bili, "sha256") { Publisher = "fake", Role = "creator",
            Attachment = 1, Attribution = "original-work" }];
        await DeliverAsync(mixed);
        Assert(queue.GetUnverifiedTags(image.ImageId).Any(t => t.ValueKey == bili) &&
            ActiveOpenTags(library, image.ImageId, "source_url").Single().Value == pixiv &&
            !library.GetSourceHistory(image).Checks.Any(c => c.Verified), "伪造核验结果仅待确认且不清除旧链接");

        aiLink = pixiv;
        invalidReply = false;
        var real = (await queue.EnqueueAsync([image.ImageId], AiTagRunReasons.SingleUpdate,
            AiExecutionBinding.ForDsh(new AppSettings()))).Run!;
        job.RunId = real.RunId.ToString("N");
        var verified = await harness.TagImageAsync(profile, "mock", job, firstInput,
            ["source_url", "source_platform", "character"]);
        Assert(await queue.WriteInboxResultAsync(real.RunId,
            JsonSerializer.Serialize(verified, TaggingJobCodec.JsonOptions)), "提交已核验记录");
        Equal(1, (await queue.PollAndApplyAsync()).AppliedThisPoll, "离线写入核验结果");
        Assert(library.GetSourceHistory(image).Checks.Any(c => c.Url == pixiv && c.Verified && c.Attachment == 1) &&
            ActiveOpenTags(library, image.ImageId, "source_platform").Single().Value == "Pixiv" &&
            ActiveOpenTags(library, image.ImageId, "source_url").Single().Value == pixiv &&
            queue.GetUnverifiedTags(image.ImageId).Any(t => t.ValueKey == bili),
            "同图与发布者证据落库，已确认和未核实候选可以并存");
        await library.ReviewSourceAsync(image, bili, SourceDecision.Exclude);
        await DeliverAsync(mixed);
        Assert(!queue.GetUnverifiedTags(image.ImageId).Any(t => t.ValueKey == bili) &&
            ActiveOpenTags(library, image.ImageId, "source_url").Single().Value == pixiv,
            "重查不会恢复已排除候选或丢失验证结果");
        await library.ReviewSourceAsync(image, bili, SourceDecision.UndoExclusion);
        Assert(!library.GetSourceHistory(image).Excluded.Contains(bili), "可撤回排除");

        library.SourceTools.Save(new(Pixiv: true, AutoApply: false), "", "");
        await DeliverAsync(mixed);
        Assert(ActiveOpenTags(library, image.ImageId, "source_url").Single().Value == pixiv,
            "只审阅不改已有原帖");
        Assert(library.GetSourceHistory(image with { ModifiedUtcTicks = image.ModifiedUtcTicks + 1 }).Checks.Count == 0,
            "文件版本改变时不能沿用旧的证据");

        var many = Enumerable.Range(1, 17).Select(n => new SourceCheck($"https://x.com/test/status/{n}", "sha256")
        {
            Attachment = 1, Publisher = "test", Role = "creator", Attribution = "signed-credit"
        }).Append(library.GetSourceHistory(image).Checks.Single(c => c.Verified));
        var limited = SourceAttribution.SelectVerified(many);
        Assert(limited.Count == 16 && limited.Any(c => c.Url == pixiv), "超过 16 个帖子优先覆盖不同平台");

        await library.ReviewSourceAsync(second, bili, SourceDecision.Confirm);
        Assert(ActiveOpenTags(library, second.ImageId, "source_url").Select(a => a.Value).ToHashSet()
            .SetEquals([pixiv, bili]), "人工确认保留其它原帖");
        await library.ReviewSourceAsync(second, bili, SourceDecision.Exclude);
        Assert(ActiveOpenTags(library, second.ImageId, "source_url").Single().Value == pixiv &&
            library.GetSourceHistory(second).Excluded.Contains(bili), "排除仅影响所选链接");
        library.Shutdown();
        using (var reopened = new LibraryService(paths, new WindowsPropertyMetadataReader()))
        {
            await reopened.InitializeAsync();
            Assert(reopened.GetSourceHistory(image).Checks.Any(c => c.Verified && c.Url == pixiv),
                "重启后保留已验证原帖");
            reopened.Shutdown();
        }
        using (var v15 = SqliteConnection.Open(paths.CatalogPath))
        {
            v15.Execute("DROP TABLE source_worker_checks; DROP TABLE image_source_records; PRAGMA user_version=15;");
            v15.ExecuteNonQuery("UPDATE meta SET value = '15' WHERE key = 'schema_version'");
        }
        using var migrated = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await migrated.InitializeAsync();
        Assert(migrated.GetSourceHistory(image).Checks.Count == 0 &&
            ActiveOpenTags(migrated, image.ImageId, "source_url").Single().Value == pixiv &&
            ActiveOpenTags(migrated, second.ImageId, "source_url").Single().IsManual,
            "v15 迁移保留旧模型值和手工链接，不伪造验证证据");
        migrated.Shutdown();
    }

    private static async Task TestPlatformSearchAsync(LibraryService library, SourcePostVerifier verifier,
        TaggingJobDocument job, TaggingJobImage input)
    {
        const string pixiv = "https://www.pixiv.net/artworks/12345678";
        const string bili = "https://www.bilibili.com/opus/1234567890123456789";
        const string weibo = "https://weibo.com/12345678/AbCdef";
        const string note = "https://www.xiaohongshu.com/explore/1234567890123456789";
        const string x = "https://x.com/sample_art/status/1234567890123456789";
        string[] domains = ["weibo.com", "x.com", "pixiv.net", "bilibili.com", "xiaohongshu.com"];
        var observed = 0;
        var chats = 0;
        var partialFailure = false;
        var queries = new List<string>();
        var handler = new StubHttpMessageHandler((req, body, _) =>
        {
            using var doc = JsonDocument.Parse(body);
            if (req.RequestUri!.AbsolutePath == "/v1/tools/search")
            {
                var query = doc.RootElement.GetProperty("query").GetString()!;
                queries.Add(query);
                if (partialFailure && query.EndsWith("site:weibo.com"))
                    return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
                Assert(req.RequestUri.Host == "api.deepseek.com" && !body.Contains("base64") &&
                    !body.Contains(input.FileName) && !body.Contains(input.ImageId), "补查只发送公开关键词");
                var url = query.Split("site:").Last() switch
                {
                    "weibo.com" => weibo, "x.com" => x, "pixiv.net" => pixiv,
                    "bilibili.com" => bili, "xiaohongshu.com" => note, _ => throw new Exception(query)
                };
                return Task.FromResult(new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(
                    new { results = new[] { new { url = url + "?token=discard" }, new { url = "https://localhost/evil" } } })) });
            }

            var prompt = doc.RootElement.GetProperty("messages")[0].GetProperty("content")[0].GetProperty("text").GetString()!;
            var first = ++chats == 1;
            if (!first && queries.Count > 0)
                Assert(prompt.Contains(note) && !prompt.Contains("discard") && !prompt.Contains("localhost"),
                    "合并复核仅发送过滤后的候选");
            var tags = new List<TaggingResultEntry> { new() { Type = "source_platform", Value = "none", Confidence = 0 } };
            foreach (var url in first ? new[] { bili } : new[] { bili, weibo, note, x })
            {
                if (partialFailure && url != bili) continue;
                tags.Add(new() { Type = "source_url", Value = url, Confidence = 0.95 });
            }
            var content = JsonSerializer.Serialize(new
            {
                schemaVersion = 1, job.RunId, job.LibraryVersion, sourceQuery = "Artist Title",
                items = new[] { new { input.ImageId, tags, sourceSearches = new[] { new SourceSearch("伪造", "ok") } } }
            }, TaggingJobCodec.JsonOptions);
            var calls = new[] { new { type = "deepseek_web_search", status = "completed",
                action = new { type = "search", queries = domains.Take(observed).Select(d => "Artist site:" + d)
                    .Append("Artwork site:pixiv.net.evil.test").ToArray() } } };
            return Task.FromResult(new HttpResponseMessage { Content = new StringContent(JsonSerializer.Serialize(new
            {
                choices = new[] { new { finish_reason = "stop", message = new { content, server_tool_calls = new[] { new { calls } } } } }
            })) });
        });
        using var http = new HttpClient(handler);
        using var harness = new TaggingHarness(library, http, verifier: verifier);
        var profile = AiConnectionProfile.CreateDeepSeekResearchPreset();
        async Task<TaggingResultItem> RunAsync(int covered)
        {
            observed = covered;
            queries.Clear();
            chats = 0;
            int sends = 0;
            var doc = await harness.TagImageAsync(profile, "mock", job, input, ["source_url", "source_platform"],
                explicitSourceResearch: true, onTiming: t => sends = t.HttpAttempts);
            Equal(queries.Count + chats, sends, "搜索与复核均计入请求次数");
            return doc.Items.Single();
        }
        var all = await RunAsync(0);
        Assert(queries.SequenceEqual(domains.Select(d => "Artist Title site:" + d)) && chats == 2 &&
            all.SourceSearches is { Count: 5 } && all.SourceSearches.All(s => s.Status == "search-api") &&
            !JsonSerializer.Serialize(all).Contains("Artist Title"), "逐站补查，忽略伪造记录且不保存关键词");
        Assert(all.Tags.Count == 2 && all.Tags.Select(t => t.Value).ToHashSet().SetEquals([pixiv, "Pixiv"]) &&
            all.SourceChecks!.Select(c => c.Url).ToHashSet().SetEquals([x, weibo, note, bili, pixiv]),
            "五站候选保留，只有同图和发布者都经过核验的 Pixiv 自动收录");
        var partial = await RunAsync(2);
        Assert(queries.Count == 3 && partial.SourceSearches!.Count(s => s.Status == "server-tool") == 2,
            "仅补查缺少服务端搜索记录的站点");
        await RunAsync(5);
        Assert(queries.Count == 0 && chats == 1, "五站已有搜索记录时不再额外请求");
        partialFailure = true;
        var recovered = await RunAsync(0);
        Assert(queries.Count == 5 && recovered.SourceSearches!.Single(s => s.Platform == "微博").Status == "failed" &&
            recovered.SourceChecks!.Any(c => c.Url == x && c.Origin == "逐站搜索" && c.Matched) &&
            recovered.Tags.All(t => t.Value != note) && recovered.Tags.Any(t => t.Value == pixiv),
            "单站失败后继续，模型漏报的 X 候选须经本机同图比对，未核验的小红书链接不写入");
        partialFailure = false;
        profile.BaseUrl = "https://custom.example/v1";
        var custom = await RunAsync(0);
        Assert(queries.Count == 0 && chats == 2 && custom.SourceSearches!.All(s => s.Status == "unconfirmed") &&
            handler.Requests.TakeLast(2).All(r => r.Uri.StartsWith(profile.BaseUrl)), "自定义连接不跨站发送密钥或误报搜索完成");
    }
}
