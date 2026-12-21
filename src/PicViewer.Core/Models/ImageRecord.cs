using System.IO;

namespace PicViewer.Core.Models;

/// <summary>
/// A read-only catalog record for one source image. The source file itself is never modified.
/// </summary>
public sealed record ImageRecord
{
    /// <summary>Stable application identity, preserved when the source root or cache directory moves.</summary>
    public Guid ImageId { get; init; }
    /// <summary>Owning source folder identity.</summary>
    public Guid SourceId { get; init; }
    /// <summary>Path relative to the owning source root; persisted instead of the full path.</summary>
    public string RelativePath { get; init; } = string.Empty;

    /// <summary>Resolved absolute path for runtime display/COM reads; rebuilt from source root + RelativePath.</summary>
    public string FilePath { get; init; } = string.Empty;
    public long FileSize { get; init; }
    public long ModifiedUtcTicks { get; init; }
    public long CreatedUtcTicks { get; init; }

    /// <summary>
    /// Display dimensions in pixels, after EXIF orientation. Windows' System.Image.HorizontalSize
    /// and VerticalSize (and the WIC fallback below) are normalized to this same convention.
    /// </summary>
    public int Width { get; init; }
    public int Height { get; init; }
    public int Orientation { get; init; } = 1;

    public DateTimeOffset? CapturedAt { get; init; }
    public double? Latitude { get; init; }
    public double? Longitude { get; init; }
    public double? AltitudeMeters { get; init; }

    public string? CameraMaker { get; init; }
    public string? CameraModel { get; init; }
    public string? LensModel { get; init; }
    public string? Album { get; init; }
    public string? Keywords { get; init; }
    public string? Title { get; init; }
    public string? Copyright { get; init; }

    public uint? IsoSpeed { get; init; }
    public double? ExposureTimeSeconds { get; init; }
    public double? FNumber { get; init; }
    public double? FocalLengthMm { get; init; }

    public bool MetadataRead { get; init; }
    public int MetadataVersion { get; init; } = 1;
    /// <summary>Reserved optional tier-2 physical identity (volume serial + file index).</summary>
    public string? FileKey { get; init; }

    public string FileName => Path.GetFileName(FilePath);
    public string FormatName => Path.GetExtension(FilePath).TrimStart('.').ToUpperInvariant();
    public bool IsQuarterTurn => Orientation is 5 or 6 or 7 or 8;
    public int RawWidth => IsQuarterTurn ? Height : Width;
    public int RawHeight => IsQuarterTurn ? Width : Height;
    public int DisplayWidth => Width;
    public int DisplayHeight => Height;
    public bool HasLocation => Latitude is not null && Longitude is not null;
    public bool HasKeywords => !string.IsNullOrWhiteSpace(Keywords);

    public string SourceAlbum
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Album))
            {
                return Album.Trim();
            }

            var parent = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(FilePath) ?? string.Empty));
            return string.IsNullOrWhiteSpace(parent) ? "未分类" : parent;
        }
    }
}

public enum PhotoSortField
{
    Name,
    ModifiedDate
}

public enum GalleryViewMode
{
    Grid,
    List
}
