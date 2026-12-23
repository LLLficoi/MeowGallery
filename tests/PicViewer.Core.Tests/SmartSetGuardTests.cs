using System.Net;
using System.Net.Http;
using System.Text.Json;
using PicViewer.Core;
using PicViewer.Core.Models;

namespace PicViewer.Core.Tests;

internal static partial class Program
{
    private static async Task TestSmartSetGuards()
    {
        foreach (var scenario in new[] { "endpoint", "model", "deep", "superseded", "retry-superseded",
                     "none", "conflict", "coser", "weak", "429", "restart", "cover", "reverse", "no-research", "existing", "baseline", "six", "malformed" })
        {
            using var temp = new TempDirectory("smart-guard-" + scenario);
            var count = scenario is "baseline" or "six" ? 6 : 2;
            using var f = await CreateAcceleratedFixtureAsync(temp.Path, scenario, scenario == "existing" ? 3 : count,
                AiTaggingStrategies.Smart, true, true, concurrency: scenario is "restart" or "reverse" or "no-research" ? 2 : 1);
            var ids = f.Images.Select(i => i.ImageId).ToArray();
            var portrait = scenario == "coser";
            f.Settings.AiSmartRecheckCoser = portrait;
            f.Settings.AiSmartRecheckSourcePlatform = portrait;
            f.Settings.AiSmartSetAcceleration = scenario != "baseline";
            Task<AiTagScopedEnqueueResult> Enqueue(params Guid[] targets) =>
                f.Queue.EnqueueScopedAsync(f.Settings,
                    new AiTagOperationRequest(targets, AiTagRunReasons.BatchUpdate, AiTagOperations.Update));

            if (scenario == "existing")
                await f.Library.CreateAlbumAsync("原有相册", new[] { ids[0], ids[2] });
            var batch = await Enqueue(ids.Take(count).ToArray());
            Assert(batch.Success, scenario + " 入队");
            switch (scenario)
            {
                case "endpoint":
                    f.Visual.BaseUrl = "https://changed.test/v1";
                    Assert(AiCredentialService.TrySave(f.Credentials, f.Visual, "sk-test-only", out _), "测试凭据");
                    break;
                case "model":
                    f.Visual.Model = "changed-model";
                    break;
                case "deep":
                    f.Settings.AiTaggingStrategy = AiTaggingStrategies.Deep;
                    f.Settings.AiVisualProfileId = null;
                    f.Settings.ActiveAiProfileId = f.Research.Id;
                    Assert((await Enqueue(ids[0])).Success, "提交独立深度任务");
                    break;
                case "superseded":
                    Assert((await Enqueue(ids[0])).Success, "取代旧批次中的一张图片");
                    break;
            }

            int screens = 0, comparisons = 0, visuals = 0, research = 0;
            var kind = portrait ? "portrait" : "game_screenshot";
            using var http = new HttpClient(new StubHttpMessageHandler(async (_, body, _) =>
            {
                var prompt = ExtractPromptText(body);
                if (prompt.Contains("task=smart-set-screen"))
                {
                    screens++;
                    if (scenario == "retry-superseded" && screens == 1)
                    {
                        await Enqueue(ids[0]);
                        return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    }
                    if (scenario == "429") return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    if (scenario == "malformed") return ChatResponse("{}");
                    return ChatResponse(ScreeningPageJson(ExtractRequestId(body),
                        Enumerable.Repeat((kind, (string?)"G"), count).ToArray()));
                }
                if (prompt.Contains("task=album-"))
                {
                    comparisons++;
                    if (scenario == "existing")
                        Assert(prompt.Contains("existing album references"), "先匹配已有集且不上传范围外的参考图");
                    var evidence = portrait ? new[] { "portrait_shoot", "matching_backdrop" } :
                        new[] { "same_game_screenshots" };
                    return ChatResponse(JsonSerializer.Serialize(new
                    {
                        schemaVersion = 1, requestId = ExtractRequestId(body),
                        groups = new[] { new { members = Enumerable.Range(1, count).ToArray(), cover = 2,
                            confidence = scenario == "weak" ? 0.01 : 0.95, evidence } }
                    }));
                }
                var visual = ExtractModel(body) == "vision-model";
                if (visual) visuals++;
                else research++;
                return ChatResponse(BuildPromptResult(body, f.Library, (_, key) =>
                {
                    var type = f.Library.TagLibrary.FindType(key)!;
                    return key switch
                    {
                        "content" => (portrait ? "photo" : kind, 0.96),
                        "ip" when visual => (scenario == "conflict" && visuals == 2 ? "Other" : "G",
                            portrait || (scenario == "no-research" && visuals == 2) ? 0.95 : 0.74),
                        "ip" when scenario == "none" && research == 1 => (type.NoneValue.Key, 0.99),
                        "ip" => ("G", 0.95),
                        "character" => ("Hero", 0.95),
                        "coser" => (research == 1 ? "Alice" : "Bob", 0.99),
                        _ => (type.NoneValue.Key, 0.95)
                    };
                }));
            }));
            using var worker = CreateAcceleratedWorker(f, http);
            if (scenario is "reverse" or "no-research")
            {
                var preferred = await worker.FindNextQueuedRunAsync();
                var other = await worker.FindNextQueuedRunAsync();
                await worker.ProcessRunAsync(other!);
                await f.Queue.PollAndApplyAsync();
                Assert(f.Queue.GetAiSetPending().Single().Held, "先完成的成员等待推荐代表图");
                await worker.ProcessRunAsync(preferred!);
                await f.Queue.PollAndApplyAsync();
                await ProcessAllAcceleratedRunsAsync(f, worker);
                Assert(research == 1 && f.Queue.GetOperations(batch.BatchId).All(o =>
                    o.Status == AiTagOperationStatuses.Applied), "推荐代表图无须补查时释放其他成员");
                if (scenario == "reverse")
                    Assert(f.Queue.GetAiSetGroups(batch.BatchId).Single().RepresentativeImageId == ids[1] &&
                           f.Queue.GetAiSetReuseCount(batch.BatchId) == 1, "乱序完成仍采用推荐代表图");
                continue;
            }
            if (scenario == "restart")
            {
                // Finish both visual stages, then stop between the representative commit and fan-out.
                var both = new[] { await worker.FindNextQueuedRunAsync(), await worker.FindNextQueuedRunAsync() };
                foreach (var run in both)
                {
                    Assert(run != null, "可并发领取逐图画面任务");
                    await worker.ProcessRunAsync(run!);
                    await f.Queue.PollAndApplyAsync();
                }
                var rep = f.Queue.GetAiSetGroups(batch.BatchId).Single();
                var stage = f.Queue.GetStageRecords(batchId: batch.BatchId).Single(s => s.RunId == rep.RepresentativeRunId);
                Assert(f.Queue.GetAiSetPending().Count(p => p.Held) == 1, "代表图未完成时成员等待");
                await f.Library.ApplyAiTagStageResultAsync(stage, new[] { new TagSuggestion(stage.ImageId, "ip", "G", 0.95) });
                using var queue = new AiTagQueueService(f.Paths, f.Library);
                await queue.InitializeAsync();
                using var restarted = new BuiltinApiTagWorker(queue, f.Library, f.Settings, http, f.Credentials, f.LocalState);
                var next = await restarted.FindNextQueuedRunAsync();
                Assert(next != null && !queue.GetAiSetPending().Any(p => p.Held), "重启恢复等待成员");
                await restarted.ProcessRunAsync(next!);
                await queue.PollAndApplyAsync();
                Assert(visuals == 2 && research == 1 &&
                       queue.GetOperations(batch.BatchId).All(o => o.Status == AiTagOperationStatuses.Applied),
                    "仅重跑尚未完成的研究");
                continue;
            }

            await ProcessAllAcceleratedRunsAsync(f, worker);
            var summary = f.Queue.GetBatchSummary(batch.BatchId);
            switch (scenario)
            {
                case "endpoint":
                case "model":
                    Assert(screens + comparisons + visuals + research == 0, "禁止向变更的地址或模型发送旧批次");
                    break;
                case "deep":
                    Assert(screens == 0 && research == 1, "旧智能批次不应阻塞深度任务");
                    break;
                case "superseded":
                    Assert(screens + comparisons == 0 && visuals == 2, "已取代图片不得参与预判");
                    break;
                case "retry-superseded":
                    Assert(screens == 1 && comparisons == 0 && visuals == 2, "重试前重新验证提交范围");
                    break;
                case "429":
                    Assert(screens == 3 && summary.SetScreeningRequestCount == 3 && summary.RetryCount == 2 &&
                        summary.SetFallbackCount == 1, "限流按实际尝试计数，耗尽后不重新准备整批");
                    break;
                case "existing":
                    Assert(comparisons == 1 && research == 1 && f.Library.Albums.Single().ImageIds.SequenceEqual(
                        new[] { ids[0], ids[2] }) && !ActiveOpenTags(f.Library, ids[2], "ip").Any(),
                        "已有相册匹配不改成员且不对范围外图片写标签");
                    break;
                case "baseline":
                case "six":
                    var enabled = scenario == "six";
                    Assert(visuals == 6 && research == (enabled ? 1 : 6) && screens == (enabled ? 1 : 0) &&
                        comparisons == (enabled ? 1 : 0) && summary.SetReusedFieldCount == (enabled ? 5 : 0),
                        "六张同作品对照批次实际研究与准备请求数");
                    Assert(ids.All(id => ActiveOpenTags(f.Library, id, "ip").Single().Confidence == 0.95),
                        "加速开关两组逐图结果一致");
                    break;
                case "cover":
                    var group = f.Queue.GetAiSetGroups(batch.BatchId).Single();
                    Assert(group.RepresentativeImageId == ids[1] && research == 1, "优先领取模型推荐的清晰代表图");
                    break;
                default:
                    Assert(research == 2 && summary.SetReusedFieldCount == 0,
                        $"{scenario} 证据不足时逐图研究，实际研究 {research}，复用 {summary.SetReusedFieldCount}");
                    if (portrait)
                        Assert(ids.SelectMany(id => ActiveOpenTags(f.Library, id, "coser"))
                            .Select(a => a.Value).Distinct().Count() == 2, "两个单人镜头不能证明同一个人");
                    break;
            }
        }
    }
}
