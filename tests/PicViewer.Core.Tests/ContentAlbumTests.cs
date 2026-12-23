using System.Diagnostics;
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
    private static async Task BenchmarkResearchAsync()
    {
        using var temp = new TempDirectory("research-timing");
        foreach (var slots in new[] { 2, 4 })
        {
            using var f = await CreateAcceleratedFixtureAsync(temp.Path, $"R{slots}", 16,
                AiTaggingStrategies.Deep, bindVisual: false, bindResearch: true, concurrency: slots);
            var handler = new StubHttpMessageHandler(async (_, body, token) =>
            {
                await Task.Delay(500, token);
                return ChatResponse(BuildPromptResult(body, f.Library));
            });
            using var http = new HttpClient(handler);
            await using var host = new AiWorkerHost();
            var sw = Stopwatch.StartNew();
            var batch = await f.Queue.EnqueueScopedAsync(f.Settings, new AiTagOperationRequest(
                f.Images.Select(i => i.ImageId).ToList(), AiTagRunReasons.BatchUpdate, AiTagOperations.Update));
            Assert(batch.Success, "模拟研究入队");
            await host.StartAsync(f.Queue, _ => CreateAcceleratedWorker(f, http), CancellationToken.None);
            await WaitUntilAsync(() => f.Queue.GetOperations(batch.BatchId)
                .All(o => o.Status == AiTagOperationStatuses.Applied), "模拟研究完成", 30000);
            sw.Stop();
            Equal(16, handler.Requests.Count, "每图一个模拟研究请求");
            Console.WriteLine($"Research mock 500 ms, {slots} slots, 16 images, {sw.ElapsedMilliseconds} ms");
        }
    }

    private static void WriteLayout(string file, int variant)
    {
        var pixels = new byte[96 * 96 * 3];
        for (var y = 0; y < 96; y++)
        for (var x = 0; x < 96; x++)
        {
            var u = variant == 3 ? x - 30 : x;
            var figure = (u is >= 18 and < 42 && y is >= 12 and < 36) ||
                         (u is >= 12 and < 48 && y is >= 36 and < 84);
            if (variant == 1 && u is >= 24 and < 36 && y is >= 18 and < 24) figure = false;
            var value = (byte)(figure ? 200 : 30);
            var offset = (y * 96 + x) * 3;
            pixels[offset] = variant == 2 ? (byte)255 : value;
            pixels[offset + 1] = variant == 2 ? (byte)(255 - value) : value;
            pixels[offset + 2] = variant == 2 ? (byte)40 : value;
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(96, 96, 96, 96,
            PixelFormats.Bgr24, null, pixels, 96 * 3)));
        using var stream = File.Create(file);
        encoder.Save(stream);
    }

    private static async Task TestContentAlbums()
    {
        using var temp = new TempDirectory("content-albums");
        var gallery = Directory.CreateDirectory(Path.Combine(temp.Path, "gallery")).FullName;
        for (var i = 0; i < 14; i++) WriteLayout(Path.Combine(gallery, $"image-{i:D2}.png"), i % 4);
        var paths = new AppPaths(Path.Combine(temp.Path, "data"));
        var v5 = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await v5.InitializeAsync();
        await v5.AddSourcesAndScanAsync([gallery]);
        await v5.ApplyTagLibraryAsync(BuiltInTagLibrary.CreateLegacyV5Library(), BuiltInTagLibrary.LegacyV5Version);
        var ids = v5.Images.OrderBy(i => i.FileName).Select(i => i.ImageId).ToArray();
        var content = v5.TagLibrary.FindType("content")!;
        await v5.SetImageTagAsync(ids[0], content.TypeId, content.FindValue("illustration")!.ValueId);
        await v5.SetImageOpenTagsAsync(ids[0], v5.TagLibrary.FindType("ip")!.TypeId, ["PrivateTitle"]);
        v5.Shutdown();

        var library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        Equal("builtin-v9", library.TagLibrary.Version, "原版 v5 自动升级");
        Assert(!TagLibraryRules.IsAssignmentExpired(library.TagLibrary, library.TagAssignments.Single()) &&
               !TagLibraryRules.IsOpenAssignmentExpired(library.TagLibrary, library.OpenTagAssignments.Single()),
            "升级保留旧内容与作品标签");
        var json = File.ReadAllText(Path.Combine(FixtureRoot(), "..", "..", "tag-library", "builtin-v9.json"));
        Assert(TagLibraryCodec.TryDeserialize(json, out var exported, out _) &&
               TagLibraryRules.DefinitionsEqual(library.TagLibrary, exported!.Types), "发布的标签库与内置定义一致");
        content = library.TagLibrary.FindType("content")!;
        async Task Tag(int index, string key) =>
            await library.SetImageTagAsync(ids[index], content.TypeId, content.FindValue(key)!.ValueId);
        async Task Label(int index, string key, params string[] values) =>
            await library.SetImageOpenTagsAsync(ids[index], library.TagLibrary.FindType(key)!.TypeId, values);
        for (var i = 1; i < 4; i++) await Tag(i, "illustration");
        for (var i = 4; i < 6; i++) await Tag(i, "game");
        for (var i = 6; i < 8; i++) await Tag(i, "comic");
        for (var i = 8; i < 10; i++) await Tag(i, "game");
        for (var i = 10; i < 14; i++) await Tag(i, "meme");
        for (var i = 1; i < 10; i++) await Label(i, "ip", "PrivateTitle");

        var profile = new AiConnectionProfile
        {
            Id = Guid.NewGuid().ToString("D"), Name = "模拟", Adapter = AiAdapters.ChatVision,
            BaseUrl = "https://vision.test/v1", Model = "test-model", Mode = AiTagModes.Visual, TimeoutSeconds = 30
        };
        var evidence = AlbumEvidenceCodes.IllustrationVariant;
        var count = 2;
        var lastPrompt = "";
        var handler = new StubHttpMessageHandler((_, body, _) =>
        {
            lastPrompt = ExtractPromptText(body);
            Assert(!lastPrompt.Contains("PrivateTitle") && !lastPrompt.Contains("game.test"), "不上传标题和来源");
            return Task.FromResult(ChatResponse(JsonSerializer.Serialize(new
            {
                schemaVersion = 1, requestId = ExtractRequestId(body),
                groups = new[] { new { members = Enumerable.Range(1, count), cover = 1, confidence = 0.94,
                    evidence = new[] { evidence } } }
            })));
        });
        using var http = new HttpClient(handler);
        using var service = new AlbumDiscoveryService(library, http);
        Task<AlbumDiscoveryPreparation> Plan(params int[] selected) => service.PrepareAsync(
            new AlbumDiscoveryRequest { SelectedImageIds = selected.Select(i => ids[i]).ToArray() });
        async Task<int> Discover(AlbumDiscoveryPreparation plan)
        {
            var result = await service.ExecuteAsync(plan, profile, "sk-test");
            Assert(result.Error == null && result.FailedPages == 0, "模拟请求应有效");
            return result.CreatedCandidates;
        }

        Equal(0, (await Plan(0, 3)).PlannedGroupPages, "同 IP 同色但主体位置不同，初筛不上传");
        Equal(0, (await Plan(10, 11)).PlannedGroupPages, "其他类型不比较");
        Equal(3, (await Plan(0, 1, 8, 9, 10, 11, 12)).SkippedCount, "游戏无需来源，仅跳过其他类型");
        var untagged = new LibraryService(new AppPaths(Path.Combine(temp.Path, "unlabelled")), new WindowsPropertyMetadataReader());
        await untagged.InitializeAsync();
        await untagged.AddSourcesAndScanAsync([gallery]);
        using (var fallback = new AlbumDiscoveryService(untagged, http))
        {
            var pair = untagged.Images.OrderBy(i => i.FileName).Where((_, i) => i is 0 or 3).Select(i => i.ImageId).ToArray();
            var untaggedPlan = await fallback.PrepareAsync(new AlbumDiscoveryRequest { SelectedImageIds = pair });
            var rejected = await fallback.ExecuteAsync(untaggedPlan, profile, "sk-test");
            Assert(rejected.RequestsSent == 1 && rejected.CreatedCandidates == 0 && rejected.Error == null,
                "未打标签时也在模型返回后拦截不同构图");
        }
        untagged.Shutdown();
        Equal(0, (await Plan(4, 6)).PlannedGroupPages, "同 IP 不跨游戏与漫画");
        count = 3;
        Equal(1, await Discover(await Plan(0, 1, 2)), "局部替换与整体换色仍能组成候选");
        count = 2;
        var game = await Plan(4, 5);
        Equal(0, await Discover(game), "模型类型与本地内容不符时拒绝");
        evidence = AlbumEvidenceCodes.SameGame;
        Equal(1, await Discover(game), "同游戏跨场景");
        await Label(5, "ip", "DifferentTitle");
        Equal(0, (await Plan(4, 5)).PlannedGroupPages, "不同游戏拒绝");
        evidence = AlbumEvidenceCodes.SameComic;
        Equal(1, await Discover(await Plan(6, 7)), "同作品漫画跨场景");
        await Label(7, "ip", "DifferentTitle");
        Equal(0, (await Plan(6, 7)).PlannedGroupPages, "不同漫画拒绝");

        evidence = AlbumEvidenceCodes.SameGame;
        var mixed = await Plan(8, 9);
        Equal(1, mixed.PlannedGroupPages, "无官方链接也比较游戏图片");
        await Label(8, "official_cg_url", "https://game.test/releases/A");
        await Label(9, "official_cg_url", "https://game.test/releases/B");
        Equal(1, await Discover(mixed), "不同官方发布页不阻止同一游戏归组");
        Assert(lastPrompt.Contains("same_game:") && lastPrompt.Contains("share a game title clue") &&
               !lastPrompt.Contains("official_cg_set"),
            "比较页只要求同一游戏");
        Equal(4, library.AlbumCandidates.Count, "独立候选分别保存");
        library.Shutdown();

        var migration = new AppPaths(Path.Combine(temp.Path, "v8"));
        using (var old = new LibraryService(migration, new WindowsPropertyMetadataReader()))
        {
            await old.InitializeAsync();
            await old.AddSourcesAndScanAsync([gallery]);
            await old.ApplyTagLibraryAsync(BuiltInTagLibrary.CreateLegacyV8Library(), BuiltInTagLibrary.LegacyV8Version);
            var oldContent = old.TagLibrary.FindType("content")!;
            var images = old.Images.Take(3).ToArray();
            await old.ApplyAiTagSuggestionsAsync([
                new(images[0].ImageId, "content", "game_cg", 0.91),
                new(images[1].ImageId, "content", "game_screenshot", 0.87),
                new(images[2].ImageId, "content", "photo", 0.95)]);
            await old.SetImageTagAsync(images[0].ImageId, oldContent.TypeId, oldContent.FindValue("game_screenshot")!.ValueId);
        }
        using (var upgraded = new LibraryService(migration, new WindowsPropertyMetadataReader()))
        {
            await upgraded.InitializeAsync();
            var type = upgraded.TagLibrary.FindType("content")!;
            Assert(type.FindValue("game_cg") == null && type.FindValue("game_screenshot") == null &&
                   type.FindValue("game")?.Name == "游戏", "旧游戏分类彻底合并");
            var gameId = type.FindValue("game")!.ValueId;
            Assert(upgraded.TagAssignments.Count == 3 && upgraded.TagAiSources.Count == 3 &&
                   upgraded.TagAssignments.Concat(upgraded.TagAiSources).All(a =>
                       !TagLibraryRules.IsAssignmentExpired(upgraded.TagLibrary, a)), "升级保留所有有效内容与 AI 源");
            Assert(upgraded.TagAssignments.Single(a => a.IsManual).ValueId == gameId &&
                   upgraded.TagAssignments.Any(a => a.ValueId == gameId && a.Confidence == 0.87) &&
                   upgraded.TagAiSources.Any(a => a.ValueId == gameId && a.Confidence == 0.91),
                "原版 v8 游戏截图、CG 和人工覆盖背后的 AI 源迁移到游戏");
            using var migratedService = new AlbumDiscoveryService(upgraded, http);
            var plan = await migratedService.PrepareAsync(new AlbumDiscoveryRequest {
                SelectedImageIds = upgraded.TagAssignments.Where(a => a.ValueId == gameId).Select(a => a.ImageId).ToList()
            });
            Equal(1, (await migratedService.ExecuteAsync(plan, profile, "sk-test")).CreatedCandidates,
                "未提供来源的两种旧分类可组成同一候选");
        }

        using var f = await CreateAcceleratedFixtureAsync(temp.Path, "long", 16, AiTaggingStrategies.Quick, true, false);
        await f.Library.ApplyAiTagSuggestionsAsync(f.Images.SelectMany(i => new[]
        {
            new TagSuggestion(i.ImageId, "content", "game", 0.97),
            new TagSuggestion(i.ImageId, "ip", "PrivateTitle", 0.96)
        }).ToArray());
        var verify = false;
        using var longHttp = new HttpClient(new StubHttpMessageHandler((_, body, _) =>
        {
            var prompt = ExtractPromptText(body);
            var requestId = ExtractRequestId(body);
            if (prompt.Contains("album-cover"))
                return Task.FromResult(ChatResponse(JsonSerializer.Serialize(new
                    { schemaVersion = 1, requestId, cover = 1, confidence = 0.9 })));
            verify |= prompt.Contains("album-verify");
            return Task.FromResult(ChatResponse(JsonSerializer.Serialize(new
            {
                schemaVersion = 1, requestId, groups = new[] { new { members = Enumerable.Range(1, 9), cover = 1,
                    confidence = 0.95, evidence = new[] { AlbumEvidenceCodes.SameGame } } }
            })));
        }));
        using var longService = new AlbumDiscoveryService(f.Library, longHttp);
        var pages = await longService.PrepareAsync(new AlbumDiscoveryRequest());
        Equal(2, pages.PlannedGroupPages, "16 张只需两张九宫格，第二页复用两个参照");
        Equal(0, pages.UnmatchedCount, "同游戏全覆盖");
        var merged = await longService.ExecuteAsync(pages, profile, "sk-test");
        Assert(verify && merged.CreatedCandidates == 1 && f.Library.AlbumCandidates.Single().ImageIds.Length == 16,
            "经复核后跨页合为一套");
        Assert(merged.RequestsSent <= 4, "两页分组、一次复核，最多比较一次封面");
        var repeat = await longService.ExecuteAsync(pages, profile, "sk-test");
        Equal(0, repeat.CreatedCandidates, "重复扫描不生成长套图的页内子集");
    }
}
