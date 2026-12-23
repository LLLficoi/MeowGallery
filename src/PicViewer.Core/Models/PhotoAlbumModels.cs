using System.IO;

namespace PicViewer.Core.Models;

/// <summary>How the current cover of an album was chosen.</summary>
public enum CoverSource
{
    Fallback,
    AI,
    Manual
}

/// <summary>
/// A durable photo set. It owns only an ordered list of stable ImageIds and its own attributes;
/// it never owns image records, paths, pixels or copies of tag data.
/// </summary>
public sealed record PhotoAlbum(
    Guid AlbumId,
    string Name,
    Guid[] ImageIds,
    Guid CoverImageId,
    CoverSource CoverSource,
    long Revision)
{
    public long CreatedUtcTicks { get; init; }
    public long UpdatedUtcTicks { get; init; }

    public Guid[] SnapshotImageIds() => (Guid[])ImageIds.Clone();
}

/// <summary>Stable snapshot identity of one image file used to validate pending suggestions.</summary>
public sealed record AlbumCandidateMember(Guid ImageId, int Position, string FileSignature);

/// <summary>
/// A proposed set waiting for review. Pending candidates are stored separately from albums and
/// never modify gallery membership or existing albums.
/// </summary>
public sealed record AlbumCandidate(
    Guid CandidateId,
    string ScanBatchId,
    Guid[] ImageIds,
    Guid SuggestedCoverImageId,
    double Confidence,
    string[] Evidence,
    IReadOnlyList<AlbumCandidateMember> Members,
    long CreatedUtcTicks)
{
    public bool HasAiCover { get; init; }
    public Guid? TargetAlbumId { get; init; }
    public long? TargetRevision { get; init; }
    public bool IsAddition => TargetAlbumId.HasValue;
    public int MinimumMembers => IsAddition ? 1 : AlbumRules.MinimumMembers;

    // A review can span several persisted model responses. Keep their identities so
    // confirmation and dismissal can consume all of them in the same transaction.
    internal Guid[] SourceIds { get; init; } = [CandidateId];
    public string[] SnapshotEvidence() => (string[])Evidence.Clone();
}

public static class AlbumRules
{
    public const int MinimumMembers = 2;
    public const int MaxNameLength = 120;

    public static string NormalizeName(string? raw)
    {
        var name = string.IsNullOrWhiteSpace(raw) ? string.Empty : raw.Trim();
        if (name.Length == 0)
        {
            throw new ArgumentException("相册集名称不能为空。", nameof(raw));
        }

        if (name.Length > MaxNameLength)
        {
            throw new ArgumentException($"相册集名称不能超过 {MaxNameLength} 个字符。", nameof(raw));
        }

        return name;
    }

    public static void Validate(PhotoAlbum album, IReadOnlyDictionary<Guid, ImageRecord> images)
    {
        ArgumentNullException.ThrowIfNull(album);
        if (album.AlbumId == Guid.Empty)
        {
            throw new InvalidDataException("相册集缺少有效的 AlbumId。");
        }

        NormalizeName(album.Name);
        if (album.ImageIds is null || album.ImageIds.Length < MinimumMembers)
        {
            throw new InvalidDataException("相册集至少需要两张不同的图片。");
        }

        if (album.ImageIds.Distinct().Count() != album.ImageIds.Length)
        {
            throw new InvalidDataException("相册集包含重复的图片引用。");
        }

        foreach (var id in album.ImageIds)
        {
            if (id == Guid.Empty || !images.ContainsKey(id))
            {
                throw new InvalidDataException("相册集引用了不存在或不在当前图库中的图片。");
            }
        }

        if (!album.ImageIds.Contains(album.CoverImageId))
        {
            throw new InvalidDataException("相册集封面必须属于当前成员。");
        }

        if (!Enum.IsDefined(album.CoverSource))
        {
            throw new InvalidDataException("相册集封面来源无效。");
        }

        if (album.Revision <= 0)
        {
            throw new InvalidDataException("相册集修订号无效。");
        }
    }

    public static string BuildDefaultName(DateTimeOffset now)
        => "相册集 " + now.ToLocalTime().ToString("yyyy-MM-dd HH:mm");

    public static string SignatureOf(ImageRecord record)
        => $"{record.FileSize}:{record.ModifiedUtcTicks}";

    // An unavailable drive blocks discovery but does not prove a suggestion is obsolete.
    internal static bool FileMatches(ImageRecord record, out bool unavailable)
    {
        unavailable = true;
        try
        {
            var file = new FileInfo(record.FilePath);
            if (!file.Exists)
            {
                return false;
            }

            var matches = file.Length == record.FileSize && file.LastWriteTimeUtc.Ticks == record.ModifiedUtcTicks;
            unavailable = false;
            return matches;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool SameIdSet(IReadOnlyCollection<Guid> left, IReadOnlyCollection<Guid> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        var set = left as ISet<Guid> ?? left.ToHashSet();
        return right.All(set.Contains);
    }

    public static string[] NormalizeEvidence(IEnumerable<string>? evidence)
    {
        if (evidence is null)
        {
            return Array.Empty<string>();
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var raw in evidence)
        {
            var code = AlbumEvidenceCodes.Normalize((raw ?? string.Empty).Trim().ToLowerInvariant());
            if (code.Length == 0)
            {
                continue;
            }

            if (!AlbumEvidenceCodes.IsKnown(code))
            {
                throw new InvalidDataException($"未知的套图判断依据：{raw}");
            }

            if (seen.Add(code))
            {
                result.Add(code);
            }
        }

        return result.ToArray();
    }

    public static Guid[] SortCandidateMembers(IReadOnlyList<ImageRecord> records)
    {
        if (records.Count == 0)
        {
            return Array.Empty<Guid>();
        }

        IEnumerable<ImageRecord> ordered;
        if (records.All(r => r.CapturedAt.HasValue))
        {
            ordered = records
                .OrderBy(r => r.CapturedAt!.Value.UtcTicks)
                .ThenBy(r => r.FileName, NaturalStringComparer.Instance)
                .ThenBy(r => r.ImageId);
        }
        else
        {
            ordered = records
                .OrderBy(r => r.FileName, NaturalStringComparer.Instance)
                .ThenBy(r => r.ImageId);
        }

        return ordered.Select(r => r.ImageId).ToArray();
    }
}

public static class AlbumEvidenceCodes
{
    public const string PortraitShoot = "portrait_shoot";
    public const string IllustrationVariant = "illustration_variant";
    public const string SameGame = "same_game";
    public const string SameComic = "same_comic_work";

    internal static string Normalize(string code)
        => code is "same_game_screenshots" or "official_cg_set" ? SameGame : code;

    internal static bool IsGroupKind(string code) => code is PortraitShoot or IllustrationVariant
        or SameGame or SameComic;

    public const string SameSetDesign = "same_set_design";
    public const string MatchingProps = "matching_props";
    public const string SaveSequence = "save_sequence";
    public const string CaptureTimeProximity = "capture_time_proximity";
    public const string MatchingLighting = "matching_lighting";
    public const string MatchingBackdrop = "matching_backdrop";
    public const string MatchingCostume = "matching_costume";
    public const string ShotContinuity = "shot_continuity";
    public const string ColorContinuity = "color_continuity";
    public const string SharedSource = "shared_source";

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        PortraitShoot, IllustrationVariant, SameGame, SameComic,
        SameSetDesign,
        MatchingProps,
        SaveSequence,
        CaptureTimeProximity,
        MatchingLighting,
        MatchingBackdrop,
        MatchingCostume,
        ShotContinuity,
        ColorContinuity,
        SharedSource
    };

    public static bool IsKnown(string? code) => code is not null && Known.Contains(code);

    public static IReadOnlyList<string> All { get; } = Known.OrderBy(x => x, StringComparer.Ordinal).ToArray();
}

public enum AlbumMutationStatus
{
    Success,
    Duplicate,
    NotFound,
    StaleRevision,
    Invalid
}

public sealed record AlbumCreateResult(
    AlbumMutationStatus Status,
    PhotoAlbum? Album,
    PhotoAlbum? DuplicateAlbum,
    string? Error = null)
{
    public bool Succeeded => Status == AlbumMutationStatus.Success && Album is not null;
}

public sealed record AlbumCandidateConfirmResult(
    AlbumMutationStatus Status,
    PhotoAlbum? Album,
    PhotoAlbum? DuplicateAlbum,
    AlbumCandidate? Candidate,
    string? Error = null)
{
    public bool Succeeded => Status == AlbumMutationStatus.Success && Album is not null;
}

public sealed record AlbumCandidateReview(
    Guid CandidateId,
    string ScanBatchId,
    Guid[] ImageIds,
    Guid SuggestedCoverImageId,
    bool HasAiCover,
    double Confidence,
    string[] Evidence,
    long CreatedUtcTicks,
    IReadOnlyList<Guid> OverlappingAlbumIds);

public sealed class AlbumRevisionConflictException : InvalidOperationException
{
    public AlbumRevisionConflictException(string message) : base(message)
    {
    }
}
