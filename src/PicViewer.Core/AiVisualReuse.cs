using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public static class AiVisualReuse
{
    public const int MaxPayloadEntries = 512;

    public static async Task<string> ComputeFileSha256Async(string path, CancellationToken cancellationToken = default)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ComputeKey(
        string fileSha256,
        AiExecutionBinding binding,
        string encoderVersion,
        string promptVersion,
        string libraryVersion,
        string definitionDigest,
        IEnumerable<string> targetScope)
    {
        var sortedScope = targetScope
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Select(k => k.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .OrderBy(k => k, StringComparer.Ordinal)
            .ToList();
        var canonical = string.Join("\n", new[]
        {
            "meow-visual-reuse-v1",
            fileSha256.Trim().ToLowerInvariant(),
            binding.Engine.Trim().ToLowerInvariant(),
            (binding.ProfileId ?? string.Empty).Trim().ToLowerInvariant(),
            binding.EndpointHash.Trim().ToLowerInvariant(),
            binding.Adapter.Trim().ToLowerInvariant(),
            binding.Model.Trim(),
            encoderVersion,
            promptVersion,
            libraryVersion,
            definitionDigest,
            string.Join(",", sortedScope)
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public static string SerializeSuggestions(IEnumerable<TagSuggestion> suggestions)
    {
        var entries = suggestions.Select(s => new CacheEntry(s.TypeKey, s.ValueKey, s.Confidence)).ToList();
        return JsonSerializer.Serialize(entries, TaggingJobCodec.JsonOptions);
    }

    public static bool TryDeserializeSuggestions(string? payload, out List<CacheEntry> entries)
    {
        entries = new List<CacheEntry>();
        if (string.IsNullOrWhiteSpace(payload))
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<List<CacheEntry>>(payload, TaggingJobCodec.JsonOptions);
            if (parsed is null || parsed.Count == 0 || parsed.Count > MaxPayloadEntries)
            {
                return false;
            }

            foreach (var entry in parsed)
            {
                if (entry is null || string.IsNullOrWhiteSpace(entry.TypeKey) ||
                    string.IsNullOrWhiteSpace(entry.ValueKey) ||
                    !entry.Confidence.HasValue || !double.IsFinite(entry.Confidence.Value) ||
                    entry.Confidence.Value < 0 || entry.Confidence.Value > 1)
                {
                    return false;
                }
            }

            entries = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public sealed class CacheEntry
    {
        public CacheEntry()
        {
        }

        public CacheEntry(string typeKey, string valueKey, double? confidence)
        {
            TypeKey = typeKey;
            ValueKey = valueKey;
            Confidence = confidence;
        }

        public string TypeKey { get; set; } = string.Empty;
        public string ValueKey { get; set; } = string.Empty;
        public double? Confidence { get; set; }
    }

    public static TaggingResultDocument? TryBuildCachedResult(
        AiVisualCacheRecord? record,
        Guid runId,
        string imageId,
        string libraryVersion,
        IReadOnlyList<string> requestedScope,
        TagLibrary library,
        out string? error)
    {
        error = null;
        if (record is null ||
            !AiVisualReuse.TryDeserializeSuggestions(record.PayloadJson, out var entries))
        {
            error = "缓存缺失或损坏。";
            return null;
        }

        var scopeSet = requestedScope.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (scopeSet.Count == 0 ||
            !scopeSet.SetEquals(record.TargetScope.Select(k => k.Trim()).Where(k => k.Length > 0)
                .ToHashSet(StringComparer.OrdinalIgnoreCase)))
        {
            error = "缓存目标范围不一致。";
            return null;
        }

        var tags = entries
            .Where(e => scopeSet.Contains(e.TypeKey))
            .Select(e => new TaggingResultEntry
            {
                Type = e.TypeKey,
                Value = e.ValueKey,
                Confidence = e.Confidence
            })
            .ToList();
        if (tags.Count == 0)
        {
            error = "缓存内容为空。";
            return null;
        }

        var document = new TaggingResultDocument
        {
            SchemaVersion = 1,
            RunId = runId.ToString("N"),
            LibraryVersion = libraryVersion,
            Items = new List<TaggingResultItem>
            {
                new() { ImageId = imageId, Tags = tags }
            }
        };
        var validation = AiResultValidator.ValidateStrict(
            document,
            library,
            runId.ToString("N"),
            libraryVersion,
            new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase)
            {
                [imageId] = requestedScope
            });
        if (validation.Errors.Count > 0)
        {
            error = "缓存内容未通过严格校验：" + validation.Errors[0];
            return null;
        }

        return document;
    }
}

public static class AiImageVersion
{
    public static string FromRecord(ImageRecord record)
        => $"{record.FileSize}:{record.ModifiedUtcTicks}";

    public static bool Matches(ImageRecord? record, string? version)
        => record is not null && !string.IsNullOrWhiteSpace(version) &&
           string.Equals(FromRecord(record), version, StringComparison.Ordinal);

    public static bool MatchesDisk(ImageRecord? record)
    {
        if (record is null)
        {
            return false;
        }

        try
        {
            var info = new FileInfo(record.FilePath);
            return info.Exists && info.Length == record.FileSize &&
                   info.LastWriteTimeUtc.Ticks == record.ModifiedUtcTicks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
                                      NotSupportedException)
        {
            return false;
        }
    }
}
