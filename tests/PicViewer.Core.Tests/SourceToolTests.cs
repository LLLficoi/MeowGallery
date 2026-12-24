using System.IO;
using System.Net.Http;
using System.Text.Json;
using PicViewer.Core;

namespace PicViewer.Core.Tests;

internal static partial class Program
{
    private static async Task TestSocialMedia(PicViewer.Core.Models.ImageRecord record, byte[] original, byte[] other)
    {
        const string weibo = "https://weibo.com/12345678/AbCdef";
        const string bili = "https://t.bilibili.com/123456789";
        const string note = "https://www.xiaohongshu.com/explore/1234567890123456789";
        var handler = new StubHttpMessageHandler((req, _, _) =>
        {
            HttpContent content = req.RequestUri!.Host switch
            {
                "weibo.com" => new StringContent("""
                    {"mblogid":"AbCdef","user":{"idstr":"12345678","screen_name":"Photographer"},"text_raw":"Photo by me",
                     "pic_ids":["a","b","c","d"],"pic_infos":{
                      "a":{"large":{"url":"https://img.sinaimg.cn/first"}},
                      "b":{"large":{"url":"https://img.sinaimg.cn/broken"}},
                      "c":{"large":{"url":"https://img.sinaimg.cn.evil.test/evil"}},
                      "d":{"large":{"url":"https://img.sinaimg.cn/last"}}}}
                    """),
                "img.sinaimg.cn" when req.RequestUri.AbsolutePath == "/broken" => throw new HttpRequestException(),
                "img.sinaimg.cn" => new ByteArrayContent(req.RequestUri.AbsolutePath == "/last" ? original : other),
                "api.bilibili.com" => new StringContent("""
                    {"data":{"item":{"id_str":"123456789","modules":{"module_author":{"name":"FakeArtist"},
                    "module_dynamic":{"desc":{"text":"转载自 Artist"},"major":{"draw":{"items":[{"src":"https://i0.hdslb.com/draw"}]}}}}}}}
                    """),
                "i0.hdslb.com" => new ByteArrayContent(original),
                "www.xiaohongshu.com" => new StringContent("""
                    <script>window.__INITIAL_STATE__={"note":{"noteDetailMap":{"1234567890123456789":{"note":{"noteId":"1234567890123456789",
                    "user":{"nickname":"Example"},"desc":"test","imageList":[{"urlDefault":"https://img.xhscdn.com/1"}]}}}}}</script>
                    """),
                "img.xhscdn.com" => new ByteArrayContent(original),
                _ => throw new InvalidOperationException("unexpected endpoint")
            };
            return Task.FromResult(new HttpResponseMessage { Content = content });
        });
        using var http = new HttpClient(handler);
        var verifier = new SourcePostVerifier(http);
        var w = await verifier.CheckAsync(record, SourcePost.FromUrl(weibo)!, default);
        Assert(w is { Attachment: 4, Matched: true, Verified: false, Role: "photographer" } &&
            handler.Requests.All(r => !r.Uri.Contains("evil")), "多图中间损坏或包含非许可域仍比对第 4 张，署名待核实");
        Assert(await verifier.CheckAsync(record, SourcePost.FromUrl(bili)!, default)
            is { Role: "repost", Verified: false, Matched: true }, "转载同图不得自动收录");
        Assert(await verifier.CheckAsync(record, SourcePost.FromUrl(note)!, default)
            is { Publisher: "Example", Verified: false, Attachment: 1 }, "小红书只取对应笔记图片，保留未知身份");
    }

    private static async Task TestSourceTools()
    {
        using var temp = new TempDirectory("source-tools");
        var credentials = new FakeAiCredentialStore();
        var id = Guid.NewGuid();
        var tools = new SourceTools(temp.Path, id, credentials);
        int sends = 0, encodes = 0;
        string scenario = "ok";
        var handler = new StubHttpMessageHandler((request, body, _) =>
        {
            sends++;
            if (request.RequestUri!.Host == "saucenao.com")
            {
                Assert(body.Contains("sauce-secret") && !body.Contains("google-secret") &&
                    !request.RequestUri.Query.Contains("secret"), "密钥仅用于各自的服务");
                if (scenario == "failed") return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.TooManyRequests));
                if (scenario == "timeout") throw new TaskCanceledException();
                if (scenario == "invalid") return Task.FromResult(new HttpResponseMessage { Content = new StringContent("bad") });
                return Task.FromResult(new HttpResponseMessage
                {
                    Content = new StringContent("""{"results":[{"data":{"ext_urls":["https://www.pixiv.net/en/artworks/12345678?secret=discard","https://localhost/post"]}}]}""")
                });
            }
            Assert(request.RequestUri.Host == "vision.googleapis.com" &&
                request.Headers.GetValues("X-Goog-Api-Key").Single() == "google-secret" &&
                !body.Contains("sauce-secret") && body.Contains("WEB_DETECTION"), "Google 只使用自己的密钥");
            return Task.FromResult(new HttpResponseMessage
            {
                Content = new StringContent("""{"responses":[{"webDetection":{"pagesWithMatchingImages":[{"url":"https://twitter.com/test/status/1234?s=ignored"},{"url":"https://x.com/test/status/1234"}]}}]}""")
            });
        });
        using var http = new HttpClient(handler);
        var statuses = new List<SourceSearch>();
        async Task<List<string>> Run()
        {
            sends = encodes = 0;
            statuses.Clear();
            return await tools.SearchAsync(tools.Current, () => { encodes++; return [1, 2, 3]; }, statuses, default, http);
        }
        Assert((await Run()).Count == 0 && sends == 0 && encodes == 0, "默认无请求、无图片编码");
        var options = new SourceToolOptions(SauceNao: true, GoogleVision: true);
        tools.Save(options, "", "");
        Assert((await Run()).Count == 0 && sends == 0 && encodes == 0 &&
            statuses.All(s => s.Status == "not-configured"), "未填 Key 直接跳过");
        tools.Save(options, "", "google-secret");
        Assert((await Run()).SequenceEqual(["https://x.com/test/status/1234"]) && sends == 1,
            "首个工具没有密钥时尝试下一个");
        tools.Save(options, "sauce-secret", "");
        Assert((await Run()).SequenceEqual(["https://www.pixiv.net/artworks/12345678", "https://x.com/test/status/1234"]) &&
            sends == 2 && encodes == 1, "两种服务候选规范化，去重且仅编码一次");
        foreach (var mode in new[] { "failed", "timeout", "invalid" })
        {
            scenario = mode;
            Assert((await Run()).SequenceEqual(["https://x.com/test/status/1234"]) && sends == 2,
                $"工具 {mode} 时后续工具仍可使用");
        }
        Assert(!Directory.GetFiles(temp.Path).Any(f => File.ReadAllText(f).Contains("secret")) &&
            !JsonSerializer.Serialize(statuses).Contains("secret"), "密钥不写入配置或诊断");
        var old = tools.Current;
        var restored = new SourceTools(temp.Path, id, credentials);
        Assert(restored.Current == old && restored.HasKey(SourceTools.Sauce) &&
            !restored.ForJob(DateTimeOffset.UnixEpoch).SauceNao, "按图库恢复配置，旧任务不新增授权");
        tools.Save(new(), "", "", true, true);
        Assert((await tools.SearchAsync(old, () => throw new Exception(), [], default, http)).Count == 0 &&
            !tools.HasKey(SourceTools.Google), "撤回配置和清除本机密钥");
    }
}
