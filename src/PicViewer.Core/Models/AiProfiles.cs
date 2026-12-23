using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace PicViewer.Core.Models;

public static class AiEngines
{
    public const string BuiltinApi = "builtin-api";
    public const string DshCli = "dsh-cli";
}

public static class AiAdapters
{
    public const string ChatVision = "chat-vision";
    public const string DeepSeekResearch = "deepseek-research";
}

public static class AiTagModes
{
    public const string Visual = "visual";
    public const string Research = "research";
}

/// <summary>
/// Non-secret connection profile stored with the portable configuration. API keys live only
/// in the current Windows user's credential manager, bound to profile id + adapter + endpoint.
/// </summary>
public sealed class AiConnectionProfile
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Adapter { get; set; } = AiAdapters.ChatVision;
    public string BaseUrl { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public string Mode { get; set; } = AiTagModes.Visual;
    public int TimeoutSeconds { get; set; } = 120;
    public string ReasoningEffort { get; set; } = string.Empty;

    public AiConnectionProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        Adapter = Adapter,
        BaseUrl = BaseUrl,
        Model = Model,
        Mode = Mode,
        TimeoutSeconds = TimeoutSeconds,
        ReasoningEffort = ReasoningEffort
    };

    public static AiConnectionProfile CreateDefault()
    {
        return new AiConnectionProfile
        {
            Id = Guid.NewGuid().ToString("D"),
            Name = "DeepSeek 联网研究",
            Adapter = AiAdapters.DeepSeekResearch,
            BaseUrl = AiEndpoint.OfficialDeepSeekBaseUrl,
            Model = "deepseek-flash",
            Mode = AiTagModes.Research,
            TimeoutSeconds = 600,
            ReasoningEffort = "high"
        };
    }

    public static AiConnectionProfile CreateDeepSeekResearchPreset()
    {
        return new AiConnectionProfile
        {
            Id = Guid.NewGuid().ToString("D"),
            Name = "DeepSeek 联网研究",
            Adapter = AiAdapters.DeepSeekResearch,
            BaseUrl = AiEndpoint.OfficialDeepSeekBaseUrl,
            Model = "deepseek-flash",
            Mode = AiTagModes.Research,
            TimeoutSeconds = 600,
            ReasoningEffort = "high"
        };
    }

    public static AiConnectionProfile CreateOpenCodePreset()
    {
        return new AiConnectionProfile
        {
            Id = Guid.NewGuid().ToString("D"),
            Name = "OpenCode 画面识别",
            Adapter = AiAdapters.ChatVision,
            BaseUrl = AiEndpoint.OpenCodeGoBaseUrl,
            Model = "deepseek-v4.1-flash",
            Mode = AiTagModes.Visual,
            TimeoutSeconds = 120,
            ReasoningEffort = string.Empty
        };
    }
}

public static class AiEndpoint
{
    public const string OfficialDeepSeekBaseUrl = "https://api.deepseek.com";
    public const string OpenCodeGoBaseUrl = "https://opencode.ai/inference/go/openai/v1";

    /// <summary>
    /// Validate and canonicalize an API root. Only HTTPS without user info, query or fragment
    /// is allowed. Only trailing path separators are removed; the path keeps its case.
    /// </summary>
    public static bool TryNormalizeBaseUrl(string? raw, out string normalized, out string error)
    {
        normalized = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "API 根地址不能为空。";
            return false;
        }

        var text = raw.Trim();
        if (text.Contains('?', StringComparison.Ordinal) || text.Contains('#', StringComparison.Ordinal))
        {
            error = "API 根地址不能包含查询参数或片段。";
            return false;
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri))
        {
            error = "API 根地址不是有效的绝对 URL。";
            return false;
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            error = "API 根地址必须使用 HTTPS。";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "API 根地址不能包含用户名或密码。";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Query))
        {
            error = "API 根地址不能包含查询参数。";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.Fragment))
        {
            error = "API 根地址不能包含片段。";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "API 根地址缺少主机名。";
            return false;
        }

        var host = uri.IdnHost.ToLowerInvariant();
        var port = uri.Port; // Effective port (default 443 for https).
        var authority = uri.IsDefaultPort ? host : $"{host}:{port}";
        var path = uri.AbsolutePath;
        if (path == "/")
        {
            path = string.Empty;
        }
        else
        {
            path = path.TrimEnd('/');
        }

        normalized = $"https://{authority}{path}";
        return true;
    }

    public static string ComputeEndpointHash(string adapter, string normalizedBaseUrl)
    {
        var effectiveRoot = normalizedBaseUrl;
        if (Uri.TryCreate(normalizedBaseUrl, UriKind.Absolute, out var uri))
        {
            var host = uri.IdnHost.ToLowerInvariant();
            effectiveRoot = $"https://{host}:{uri.Port}{uri.AbsolutePath.TrimEnd('/')}";
        }

        var key = (adapter ?? string.Empty).Trim().ToLowerInvariant() + "\n" + effectiveRoot;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string GetEndpointHash(AiConnectionProfile profile)
    {
        var adapter = profile.Adapter.Trim().ToLowerInvariant();
        if (!TryNormalizeBaseUrl(profile.BaseUrl, out var normalized, out _))
        {
            normalized = (profile.BaseUrl ?? string.Empty).Trim().TrimEnd('/');
        }

        return ComputeEndpointHash(adapter, normalized);
    }

    public static bool IsOfficialDeepSeek(AiConnectionProfile profile)
        => string.Equals(profile.Adapter, AiAdapters.DeepSeekResearch, StringComparison.OrdinalIgnoreCase) &&
           TryNormalizeBaseUrl(profile.BaseUrl, out var normalized, out _) &&
           string.Equals(normalized, OfficialDeepSeekBaseUrl, StringComparison.Ordinal);
}

public static class AiProfileRules
{
    public const string PromptVersion = "builtin-v4";

    public static IReadOnlyList<string> Validate(AiConnectionProfile? profile)
    {
        var errors = new List<string>();
        if (profile is null)
        {
            errors.Add("未选择 AI 模型连接。");
            return errors;
        }

        if (!Guid.TryParse(profile.Id, out _))
        {
            errors.Add("模型连接 ID 无效。");
        }

        if (string.IsNullOrWhiteSpace(profile.Name))
        {
            errors.Add("连接名称不能为空。");
        }

        var adapter = (profile.Adapter ?? string.Empty).Trim().ToLowerInvariant();
        if (adapter is not (AiAdapters.ChatVision or AiAdapters.DeepSeekResearch))
        {
            errors.Add("不支持的模型适配器：" + profile.Adapter);
        }

        if (!AiEndpoint.TryNormalizeBaseUrl(profile.BaseUrl, out _, out var urlError))
        {
            errors.Add(urlError);
        }

        if (string.IsNullOrWhiteSpace(profile.Model))
        {
            errors.Add("模型 ID 不能为空。");
        }

        var mode = (profile.Mode ?? string.Empty).Trim().ToLowerInvariant();
        if (adapter == AiAdapters.ChatVision)
        {
            if (mode != AiTagModes.Visual)
            {
                errors.Add("chat-vision 只支持画面识别模式，不能执行联网研究。");
            }
        }
        else if (adapter == AiAdapters.DeepSeekResearch)
        {
            if (mode != AiTagModes.Research)
            {
                errors.Add("deepseek-research 只支持联网研究模式，不能降级为画面识别。");
            }

            var effort = (profile.ReasoningEffort ?? string.Empty).Trim().ToLowerInvariant();
            if (effort.Length == 0)
            {
                effort = "high";
            }

            if (effort is not ("low" or "high" or "max"))
            {
                errors.Add("推理强度无效（仅支持 low / high / max）。");
            }
        }

        if (profile.TimeoutSeconds <= 0 || profile.TimeoutSeconds > 1800)
        {
            errors.Add("请求超时必须在 1..1800 秒之间。");
        }

        return errors;
    }

    public static void Normalize(AiConnectionProfile profile)
    {
        profile.Id = profile.Id.Trim();
        profile.Name = (profile.Name ?? string.Empty).Trim();
        profile.Adapter = (profile.Adapter ?? string.Empty).Trim().ToLowerInvariant();
        profile.Model = (profile.Model ?? string.Empty).Trim();
        profile.Mode = (profile.Mode ?? string.Empty).Trim().ToLowerInvariant();
        if (AiEndpoint.TryNormalizeBaseUrl(profile.BaseUrl, out var normalized, out _))
        {
            profile.BaseUrl = normalized;
        }
        else
        {
            profile.BaseUrl = (profile.BaseUrl ?? string.Empty).Trim();
        }

        if (profile.Adapter == AiAdapters.ChatVision)
        {
            profile.Mode = AiTagModes.Visual;
            profile.ReasoningEffort = string.Empty;
        }
        else if (profile.Adapter == AiAdapters.DeepSeekResearch)
        {
            profile.Mode = AiTagModes.Research;
            profile.ReasoningEffort = string.IsNullOrWhiteSpace(profile.ReasoningEffort)
                ? "high"
                : profile.ReasoningEffort.Trim().ToLowerInvariant();
        }

        if (profile.TimeoutSeconds <= 0)
        {
            profile.TimeoutSeconds = 120;
        }
    }

    public static string ModeDisplayName(string? mode)
        => string.Equals(mode, AiTagModes.Research, StringComparison.OrdinalIgnoreCase)
            ? "联网研究"
            : "画面识别";

    public static string AdapterDisplayName(string? adapter)
        => string.Equals(adapter, AiAdapters.DeepSeekResearch, StringComparison.OrdinalIgnoreCase)
            ? "DeepSeek 联网研究"
            : "兼容 Chat Completions 画面识别";

    public static string CapabilitySummary(AiConnectionProfile profile)
    {
        if (string.Equals(profile.Adapter, AiAdapters.DeepSeekResearch, StringComparison.OrdinalIgnoreCase))
        {
            return "联网研究：启用思考与供应商服务端 deepseek_web_search / deepseek_read_url 工具；" +
                   "上传缩放后的 JPEG 与全部适用类型定义，不发送本地路径、文件名或已有标签值。";
        }

        return "画面识别：单次非流式 Chat Completions 请求，仅上传缩放后的 JPEG、任务标识与所需类型定义；" +
               "不声明工具、思考或厂商专用字段，不进行联网检索。";
    }
}

internal static class AiIdHelper
{
    public static string DeterministicGuid(params string?[] parts)
    {
        var joined = string.Join("\n", parts.Select(p => p ?? string.Empty));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(joined));
        var bytes = new byte[16];
        Array.Copy(hash, bytes, 16);
        // RFC 4122 v5-like stable layout.
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes).ToString("D");
    }
}
