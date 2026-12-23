using System.IO;
using System.Net.Http;
using System.Text.Json;
using PicViewer.Core;
using PicViewer.Core.Metadata;
using PicViewer.Core.Models;
using PicViewer.Core.Sqlite;
using PicViewer.Core.Storage;

namespace PicViewer.Core.Tests;

internal static partial class Program
{
    private static async Task TestIncrementalAlbums()
    {
        using var temp = new TempDirectory("incremental-albums");
        var gallery = Directory.CreateDirectory(Path.Combine(temp.Path, "gallery")).FullName;
        for (var i = 0; i < 10; i++) WriteLayout(Path.Combine(gallery, $"photo-{i}.png"), 0);
        var paths = new AppPaths(Path.Combine(temp.Path, "data"));
        var library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        await library.AddSourcesAndScanAsync([gallery]);
        var images = library.Images.OrderBy(i => i.FileName).ToArray();
        var ids = images.Select(i => i.ImageId).ToArray();
        AlbumCandidate Pair(int a, int b) => new(Guid.NewGuid(), Guid.NewGuid().ToString("N"),
            [ids[a], ids[b]], ids[a], 0.93, [AlbumEvidenceCodes.ShotContinuity],
            new[] { a, b }.Select((i, p) => new AlbumCandidateMember(ids[i], p, AlbumRules.SignatureOf(images[i]))).ToArray(),
            DateTimeOffset.UtcNow.UtcTicks);
        async Task Restart()
        {
            library.Shutdown();
            library = new LibraryService(paths, new WindowsPropertyMetadataReader());
            await library.InitializeAsync();
        }

        await library.SaveAlbumCandidatesAsync([Pair(0, 1), Pair(2, 3)]);
        Equal(2, library.AlbumCandidates.Count, "独立建议");
        await library.SaveAlbumCandidatesAsync([Pair(1, 2)]);
        Assert(library.AlbumCandidates.Single().ImageIds.ToHashSet().SetEquals(ids.Take(4)), "桥接两个候选合为一套");
        library.Shutdown();
        using (var db = SqliteConnection.Open(paths.CatalogPath))
        {
            // Recreate the v12 candidate table without relying on DROP COLUMN support.
            db.Execute("""
                PRAGMA foreign_keys = OFF;
                CREATE TABLE old_candidates AS SELECT candidate_id, scan_batch, suggested_cover_image_id,
                    has_ai_cover, confidence, evidence, created_utc_ticks FROM album_candidates;
                DROP TABLE album_candidates;
                ALTER TABLE old_candidates RENAME TO album_candidates;
                CREATE UNIQUE INDEX old_candidate_id ON album_candidates(candidate_id);
                PRAGMA user_version = 12;
                UPDATE meta SET value = '12' WHERE key = 'schema_version';
                """);
        }
        library = new LibraryService(paths, new WindowsPropertyMetadataReader());
        await library.InitializeAsync();
        var combined = library.AlbumCandidates.Single();
        Equal(4, combined.ImageIds.Length, "升级后历史候选按连通关系审阅");
        Assert(await library.DismissAlbumCandidateAsync(combined.CandidateId), "一并忽略");
        await Restart();
        Equal(0, library.AlbumCandidates.Count, "重启后组成建议不再出现");

        await library.SaveAlbumCandidatesAsync([Pair(0, 1), Pair(1, 2), Pair(2, 3)]);
        var created = await library.ConfirmAlbumCandidateAsync(library.AlbumCandidates.Single().CandidateId,
            [ids[2], ids[0], ids[1], ids[3]], ids[0], CoverSource.Manual, "ExistingPrivateName");
        Assert(created.Succeeded, "合并后只创建一个相册集");
        var album = created.Album!;
        await Restart();
        Equal(0, library.AlbumCandidates.Count, "一次确认消费所有组成建议");
        var profile = new AiConnectionProfile
        {
            Id = Guid.NewGuid().ToString("D"), Name = "模拟", Adapter = AiAdapters.ChatVision,
            BaseUrl = "https://vision.test/v1", Model = "test-model", Mode = AiTagModes.Visual, TimeoutSeconds = 30
        };
        var match = true;
        var comparisonCount = 0;
        var regularCount = 0;
        var newCount = 1;
        var handler = new StubHttpMessageHandler((_, body, _) =>
        {
            var prompt = ExtractPromptText(body);
            Assert(!prompt.Contains(album.Name), "相册集名称不得上传");
            var comparison = prompt.Contains("reference members of an existing set");
            if (comparison) comparisonCount++;
            else regularCount++;
            var members = Enumerable.Range(1, newCount + (comparison ? 2 : 0)).ToArray();
            object[] groups = comparison && !match ? [] :
                [new { members, cover = 1, confidence = 0.96, evidence = new[] { "portrait_shoot", "matching_props" } }];
            return Task.FromResult(ChatResponse(JsonSerializer.Serialize(new
                { schemaVersion = 1, requestId = ExtractRequestId(body), groups })));
        });
        async Task<AlbumCandidate> Scan(params int[] indices)
        {
            newCount = indices.Length;
            var selected = indices.Select(i => ids[i]).ToArray();
            using var http = new HttpClient(handler, disposeHandler: false);
            using var service = new AlbumDiscoveryService(library, http);
            var plan = await service.PrepareAsync(new AlbumDiscoveryRequest { SelectedImageIds = selected });
            Assert(plan.ScopeImageIds.ToHashSet().SetEquals(selected) && plan.ReferenceImageCount == 2,
                "选中范围与两张既有参考图分别统计");
            var result = await service.ExecuteAsync(plan, profile, "sk-test");
            Assert(result.Error == null && result.CreatedCandidates == 1, "只生成一个待审阅建议");
            return library.FindReviewCandidate(result.CandidateIds.Single())!;
        }

        var single = await Scan(4);
        Assert(single.TargetAlbumId == album.AlbumId && single.ImageIds.SequenceEqual([ids[4]]), "单张只审阅增量");
        await Restart();
        var persisted = library.FindReviewCandidate(single.CandidateId)!;
        Equal(album.Revision, persisted.TargetRevision!.Value, "追加建议保存目标版本");
        await library.DismissAlbumCandidateAsync(single.CandidateId);
        Equal(album.Revision, library.FindAlbum(album.AlbumId)!.Revision, "忽略不改变原相册版本");
        AssertSequence(library.FindAlbum(album.AlbumId)!.ImageIds, album.ImageIds, "忽略不改顺序");
        var first = await Scan(4, 5);
        Equal(0, regularCount, "已匹配图片不再生成新相册请求");
        var additions = await Scan(6);
        Assert(additions.ImageIds.ToHashSet().SetEquals(ids.Skip(4).Take(3)), "同一目标跨批次只审阅一次");
        Assert(!(await library.ConfirmAlbumCandidateAsync(first.CandidateId)).Succeeded, "旧审阅不能误消费新建议");
        await Restart();
        using (var db = SqliteConnection.Open(paths.CatalogPath))
        {
            db.Execute("""
                CREATE TRIGGER fail_add BEFORE INSERT ON photo_album_members
                BEGIN SELECT RAISE(ABORT, 'rollback addition'); END;
                """);
            await ExpectThrowsAnyAsync<StoreCorruptedException>(() =>
                library.ConfirmAlbumCandidateAsync(additions.CandidateId), "模拟追加失败");
            db.Execute("DROP TRIGGER fail_add");
        }
        await Restart();
        Equal(3, library.AlbumCandidates.Single().ImageIds.Length, "回滚保留待追加项");
        Equal(album.Revision, library.FindAlbum(album.AlbumId)!.Revision, "回滚原版本");
        var appended = await library.ConfirmAlbumCandidateAsync(additions.CandidateId, [ids[6], ids[4]],
            ids[6], CoverSource.AI, "ignored");
        Assert(appended.Succeeded, "剔除部分后追加");
        await Restart();
        var kept = library.Albums.Single();
        AssertSequence(kept.ImageIds, album.ImageIds.Concat([ids[6], ids[4]]), "只追加通过项，原顺序和新顺序保留");
        Assert(kept.AlbumId == album.AlbumId && kept.Name == album.Name && kept.CoverImageId == album.CoverImageId &&
               kept.CoverSource == CoverSource.Manual && kept.Revision == album.Revision + 1 &&
               kept.CreatedUtcTicks == album.CreatedUtcTicks, "原相册 ID、名称、手动封面及创建时间保留");
        Equal(0, library.AlbumCandidates.Count, "追加和消费同一事务");
        var stale = await Scan(7);
        await library.RenameAlbumAsync(kept.AlbumId, "Renamed", kept.Revision);
        var rejected = await library.ConfirmAlbumCandidateAsync(stale.CandidateId);
        Equal(AlbumMutationStatus.StaleRevision, rejected.Status, "变更后的目标拒绝旧建议");
        AssertSequence(library.Albums.Single().ImageIds, kept.ImageIds, "拒绝不改变已有成员");
        match = false;
        var fresh = await Scan(8, 9);
        Assert(!fresh.IsAddition && comparisonCount == 5 && regularCount == 1, "优先匹配失败后才能创建新套图");
        await library.DismissAlbumCandidateAsync(fresh.CandidateId);
        using var lateHttp = new HttpClient(new StubHttpMessageHandler(async (_, body, _) =>
        {
            var existing = library.Albums.Single();
            await library.DissolveAlbumAsync(existing.AlbumId, existing.Revision);
            return ChatResponse(JsonSerializer.Serialize(new
            {
                schemaVersion = 1, requestId = ExtractRequestId(body), groups = new[] {
                    new { members = new[] { 1, 2, 3 }, cover = 1, confidence = 0.94,
                        evidence = new[] { "portrait_shoot", "matching_props" } }
                }
            }));
        }));
        using var late = new AlbumDiscoveryService(library, lateHttp);
        var latePlan = await late.PrepareAsync(new AlbumDiscoveryRequest { SelectedImageIds = [ids[7]] });
        var dropped = await late.ExecuteAsync(latePlan, profile, "sk-test");
        Assert(dropped.Error != null && dropped.RequestsSent == 1 && library.AlbumCandidates.Count == 0 &&
               library.Albums.Count == 0, "相册解散后迟到的响应不得创建追加建议或重建相册");

        var existingPair = (await library.CreateAlbumAsync("已有", [ids[1], ids[2]])).Album!;
        await library.SaveAlbumCandidatesAsync([Pair(0, 1)]);
        var oldReview = library.GetAlbumCandidateReviews().Single();
        AssertSequence(oldReview.ImageIds, [ids[0]], "旧候选也只显示新成员");
        var upgraded = await library.ConfirmAlbumCandidateAsync(oldReview.CandidateId);
        Assert(upgraded.Succeeded && upgraded.Album!.AlbumId == existingPair.AlbumId, "旧候选追加到原相册");
        AssertSequence(library.Albums.Single().ImageIds, [ids[1], ids[2], ids[0]], "仅追加并保留原成员顺序");
        library.Shutdown();
    }
}
