using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed record AiStageBindingSet(
    string Strategy,
    AiExecutionBinding? Visual,
    AiExecutionBinding? Research,
    string? VisualProfileId,
    string? ResearchProfileId);

public static class AiTaggingStrategyRules
{
    public const int DefaultMaxConcurrency = 8;
    public static void NormalizeSettings(AppSettings settings)
    {
        settings.AiProfiles ??= new List<AiConnectionProfile>();
        settings.AiMaxConcurrency = Math.Clamp(settings.AiMaxConcurrency <= 0 ? AiTaggingStrategyRules.DefaultMaxConcurrency : settings.AiMaxConcurrency, 1, 8);
        var explicitStrategy = AiTaggingStrategies.Normalize(settings.AiTaggingStrategy);
        if (explicitStrategy.Length == 0)
        {
            // Upgrade mapping only: an existing installation keeps the connection that was
            // active before strategies existed (research -> Deep, visual -> Quick). Explicit
            // strategies never silently pick, replace or reroute a profile binding.
            var strategy = settings.GetEffectiveTaggingStrategy();
            settings.AiTaggingStrategy = strategy;
            var active = settings.GetActiveAiProfile();
            if (strategy == AiTaggingStrategies.Quick && string.IsNullOrWhiteSpace(settings.AiVisualProfileId))
            {
                settings.AiVisualProfileId = IsVisual(active)
                    ? active!.Id
                    : settings.AiProfiles.FirstOrDefault(IsVisual)?.Id;
            }
            else if (strategy == AiTaggingStrategies.Deep && string.IsNullOrWhiteSpace(settings.AiResearchProfileId))
            {
                settings.AiResearchProfileId = IsResearch(active)
                    ? active!.Id
                    : settings.AiProfiles.FirstOrDefault(IsResearch)?.Id;
            }
        }
        else
        {
            settings.AiTaggingStrategy = explicitStrategy;
        }
    }

    public static string? ValidateSettings(AppSettings settings)
    {
        if (!string.Equals(settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var strategy = AiTaggingStrategies.Normalize(settings.AiTaggingStrategy);
        if (strategy.Length == 0)
        {
            return "请选择 AI 策略（快速 / 智能 / 深度）。";
        }

        if (settings.AiMaxConcurrency is < 1 or > 8)
        {
            return "内置 API 并发上限必须在 1 到 8 之间。";
        }

        if (strategy is AiTaggingStrategies.Quick or AiTaggingStrategies.Smart)
        {
            var visual = settings.FindAiProfile(settings.AiVisualProfileId);
            if (visual is null)
            {
                return "缺少画面识别连接：请在模型连接中为“画面识别”绑定一个有效的视觉连接。";
            }

            if (!IsVisual(visual))
            {
                return "画面识别连接必须使用 chat-vision 适配器（画面识别模式），不能使用联网研究连接。";
            }

            var errors = AiProfileRules.Validate(visual);
            if (errors.Count > 0)
            {
                return "画面识别连接配置无效：" + string.Join(" ", errors);
            }
        }

        if (strategy is AiTaggingStrategies.Deep or AiTaggingStrategies.Smart)
        {
            var research = settings.FindAiProfile(settings.AiResearchProfileId);
            if (research is null)
            {
                return "缺少联网研究连接：请在模型连接中为“联网研究”绑定一个有效的 DeepSeek 研究连接。";
            }

            if (!IsResearch(research))
            {
                return "联网研究连接必须使用 deepseek-research 适配器（联网研究模式），不能使用画面识别连接。";
            }

            var errors = AiProfileRules.Validate(research);
            if (errors.Count > 0)
            {
                return "联网研究连接配置无效：" + string.Join(" ", errors);
            }
        }

        return null;
    }

    public static bool IsVisual(AiConnectionProfile? profile)
        => profile is not null &&
           string.Equals(profile.Adapter, AiAdapters.ChatVision, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(profile.Mode, AiTagModes.Visual, StringComparison.OrdinalIgnoreCase);

    public static bool IsResearch(AiConnectionProfile? profile)
        => profile is not null &&
           string.Equals(profile.Adapter, AiAdapters.DeepSeekResearch, StringComparison.OrdinalIgnoreCase) &&
           string.Equals(profile.Mode, AiTagModes.Research, StringComparison.OrdinalIgnoreCase);

    public static AiStageBindingSet ResolveBindings(AppSettings settings)
    {
        var strategy = AiTaggingStrategies.Normalize(settings.AiTaggingStrategy);
        if (strategy.Length == 0 &&
            string.Equals(settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
        {
            strategy = settings.GetEffectiveTaggingStrategy();
        }

        var visualProfile = settings.GetVisualAiProfile();
        var researchProfile = settings.GetResearchAiProfile();
        var visual = IsVisual(visualProfile) ? AiExecutionBinding.ForProfile(visualProfile!) : null;
        var research = IsResearch(researchProfile) ? AiExecutionBinding.ForProfile(researchProfile!) : null;
        return new AiStageBindingSet(
            strategy,
            visual,
            research,
            visualProfile?.Id,
            researchProfile?.Id);
    }

    public static bool TryResolveBindings(AppSettings settings, out AiStageBindingSet bindings, out string? error)
    {
        bindings = ResolveBindings(settings);
        if (!string.Equals(settings.AiTaggingEngine, AiEngines.BuiltinApi, StringComparison.OrdinalIgnoreCase))
        {
            error = "当前不是内置 API 引擎。";
            return false;
        }

        error = ValidateSettings(settings);
        if (error is not null)
        {
            return false;
        }

        if (bindings.Strategy == AiTaggingStrategies.Quick && bindings.Visual is null)
        {
            error = "缺少画面识别连接。";
            return false;
        }

        if (bindings.Strategy == AiTaggingStrategies.Deep && bindings.Research is null)
        {
            error = "缺少联网研究连接。";
            return false;
        }

        if (bindings.Strategy == AiTaggingStrategies.Smart && (bindings.Visual is null || bindings.Research is null))
        {
            error = "智能策略需要同时绑定画面识别与联网研究连接。";
            return false;
        }

        return true;
    }

    public static AiExecutionBinding? ResolveBindingForStage(AppSettings settings, string stage, out string? error)
    {
        error = null;
        var bindings = ResolveBindings(settings);
        if (stage == AiTagStages.Visual)
        {
            if (!IsVisual(settings.GetVisualAiProfile()))
            {
                error = "缺少画面识别连接：请配置有效的 chat-vision 视觉连接，未发送任何请求。";
                return null;
            }

            return bindings.Visual;
        }

        if (stage == AiTagStages.Research)
        {
            if (!IsResearch(settings.GetResearchAiProfile()))
            {
                error = "缺少联网研究连接：请配置有效的 deepseek-research 研究连接，未发送任何请求。";
                return null;
            }

            return bindings.Research;
        }

        error = "未知的 AI 标签阶段：" + stage;
        return null;
    }

    public static string DestinationFingerprint(AiConnectionProfile profile)
    {
        var normalized = AiEndpoint.TryNormalizeBaseUrl(profile.BaseUrl, out var url, out _)
            ? url
            : (profile.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        var endpointHash = AiEndpoint.ComputeEndpointHash(profile.Adapter, normalized);
        return string.Join("|",
            profile.Id.Trim().ToLowerInvariant(),
            endpointHash,
            (profile.Adapter ?? string.Empty).Trim().ToLowerInvariant(),
            (profile.Model ?? string.Empty).Trim());
    }

    public static string BuildDisclosure(AppSettings settings, string? operationKind = null)
    {
        var strategy = AiTaggingStrategies.Normalize(settings.AiTaggingStrategy);
        if (strategy.Length == 0)
        {
            strategy = settings.GetEffectiveTaggingStrategy();
        }

        var visual = settings.GetVisualAiProfile();
        var research = settings.GetResearchAiProfile();
        var lines = new List<string> { "当前策略：" + AiTaggingStrategies.DisplayName(strategy) };
        if (operationKind == AiTagOperations.VisualRefresh)
        {
            strategy = AiTaggingStrategies.Quick;
        }
        else if (operationKind == AiTagOperations.ResearchSources)
        {
            if (strategy == AiTaggingStrategies.Quick)
            {
                return "快速策略不执行来源研究，请先切换到智能或深度策略。";
            }
            strategy = AiTaggingStrategies.Deep;
        }
        if (strategy is AiTaggingStrategies.Quick or AiTaggingStrategies.Smart)
        {
            if (visual is not null)
            {
                var target = Uri.TryCreate(visual.BaseUrl, UriKind.Absolute, out var vUri) ? vUri.Authority : visual.BaseUrl;
                lines.Add($"画面识别上传：{visual.Name} · 模型 {visual.Model} · 发送到 {target}（缩放 JPEG 最长边 1024 px）");
            }
            else
            {
                lines.Add("画面识别上传：未绑定有效视觉连接。");
            }
        }

        if (strategy is AiTaggingStrategies.Deep or AiTaggingStrategies.Smart)
        {
            if (research is not null)
            {
                var target = Uri.TryCreate(research.BaseUrl, UriKind.Absolute, out var rUri) ? rUri.Authority : research.BaseUrl;
                lines.Add($"联网研究上传：{research.Name} · 模型 {research.Model} · 发送到 {target}（缩放 JPEG 最长边 1600 px）");
                lines.Add("研究来源会逐站查找微博、X、Pixiv、Bilibili、小红书的原帖，保留多平台链接。补查可能增加最多 5 次文字搜索和 1 次图片上传，产生额外费用。");
            }
            else
            {
                lines.Add("联网研究上传：未绑定有效研究连接。");
            }
        }

        if (strategy == AiTaggingStrategies.Smart)
        {
            lines.Add("智能策略可能先上传一次画面识别，再对存疑或勾选的缺失来源字段二次上传联网研究，产生额外请求与计费。");
            var options = new List<string>();
            if (settings.AiSmartRecheckCoser) options.Add("Coser");
            if (settings.AiSmartRecheckSourcePlatform) options.Add("来源平台");
            if (settings.AiSmartRecheckSourceUrl) options.Add("原帖");
            lines.Add("来源补查：" + (options.Count == 0 ? "全部关闭" : string.Join("、", options)) + "。");
            if (settings.AiSmartSetAcceleration)
            {
                var visualTarget = visual is null
                    ? "未绑定视觉连接"
                    : $"{visual.Name} · {visual.Model}（{DestinationHost(visual)}）";
                var researchTarget = research is null
                    ? "未绑定研究连接"
                    : $"{research.Name} · {research.Model}（{DestinationHost(research)}）";
                lines.Add("智能批量套图研究复用（已启用，仅本机内置 API 的智能批量操作；快速、深度、DSH 与单阶段刷新不受影响）：");
                lines.Add($"- 画面预判/比较页与正式视觉上传：{visualTarget}，使用无元数据低分辨率编号缩略图联系表，最多 8 页预判、12 页比较，不发送本地标签或 URL。");
                lines.Add($"- 联网研究上传：{researchTarget}；优先检查已有相册集，每张新图最多检查 3 个已有集、每集最多 2 张参考图，仅授权范围内的图片可上传，默认不追加范围外参考图。");
                lines.Add("- 代表性研究结果须逐图复核后才复用；证据冲突、无效响应或代表图失败会回退单图智能流程，可能产生额外请求与计费。");
            }
        }

        lines.Add($"内置 API 并发上限：{Math.Clamp(settings.AiMaxConcurrency <= 0 ? AiTaggingStrategyRules.DefaultMaxConcurrency : settings.AiMaxConcurrency, 1, 8)}（画面任务待处理时研究最多并行 2 张，其余时间可用满并发）。");
        return string.Join("\n", lines);
    }

    private static string DestinationHost(AiConnectionProfile profile)
        => Uri.TryCreate(profile.BaseUrl, UriKind.Absolute, out var uri) ? uri.Authority : profile.BaseUrl;
}
