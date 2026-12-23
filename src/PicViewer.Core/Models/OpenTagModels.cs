using System.Text;

namespace PicViewer.Core.Models;

/// <summary>
/// A free-form value for an open-ended tag type. Positive values live in image_open_tags;
/// none is represented by one sentinel row with Value="" and IsNone=true.
/// </summary>
public sealed record ImageOpenTagAssignment(
    Guid ImageId,
    int TypeId,
    string Value,
    bool IsNone,
    string AssignedBy,
    long AssignedUtcTicks,
    double? Confidence,
    string DefinitionHash = "")
{
    public bool IsManual => string.Equals(AssignedBy, "manual", StringComparison.OrdinalIgnoreCase);
    public bool IsAi => string.Equals(AssignedBy, "ai", StringComparison.OrdinalIgnoreCase);
}

public static class OpenTagRules
{
    public const int MaxValuesPerTypePerImage = 16;
    public const int MaxValueLength = 1000;
    public const string NoneFilterKey = "\0none";

    /// <summary>
    /// Trim and collapse whitespace for display text. Returns false for empty, overly long or
    /// control-character-containing input. Case-insensitive duplicates are handled by callers.
    /// </summary>
    public static bool TryNormalizeValue(string? raw, out string value, out string error)
    {
        value = string.Empty;
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "开放式标签值不能为空。";
            return false;
        }

        var builder = new StringBuilder(raw.Length);
        var pendingSpace = false;
        foreach (var ch in raw.Trim())
        {
            if (char.IsControl(ch))
            {
                error = "开放式标签值不能包含控制字符。";
                return false;
            }

            if (char.IsWhiteSpace(ch))
            {
                pendingSpace = builder.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                builder.Append(' ');
                pendingSpace = false;
            }

            builder.Append(ch);
        }

        value = builder.ToString().Trim();
        if (value.Length == 0)
        {
            error = "开放式标签值不能为空。";
            return false;
        }

        if (value.Length > MaxValueLength)
        {
            error = $"开放式标签值不能超过 {MaxValueLength} 个字符。";
            return false;
        }

        return true;
    }

    public static string NormalizeKey(string? value)
        => string.IsNullOrWhiteSpace(value) ? string.Empty : value.Trim();

    public static bool IsValidSource(string key, string value)
        => key.ToLowerInvariant() switch
        {
            "source_url" => IsHttpUrl(value),
            "official_cg_url" => IsHttpUrl(value) && Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
                                 uri.UserInfo.Length == 0 && uri.AbsolutePath.Trim('/').Length > 0,
            _ => true
        };

    public static bool IsHttpUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsWhiteSpace))
        {
            return false;
        }

        return Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
               !string.IsNullOrWhiteSpace(uri.Host);
    }

    public static bool IsNoneKey(TagTypeDefinition type, string? value)
        => type.IsOpen && string.Equals(value?.Trim(), type.NoneValue.Key, StringComparison.OrdinalIgnoreCase);

    public static string ComputeOpenTypeHash(TagTypeDefinition type)
        => TagLibraryRules.ComputeDefinitionHash(type, type.NoneValue);
}
