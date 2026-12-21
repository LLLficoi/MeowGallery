using System.IO;
using System.Text;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public sealed class CatalogData
{
    public List<string> Sources { get; set; } = new();
    public List<ImageRecord> Images { get; set; } = new();
}

/// <summary>
/// A compact versioned binary cache for the library index. It is derived data:
/// deleting it only causes metadata to be read again from the original files.
/// </summary>
public sealed class CatalogStore
{
    private static readonly byte[] Magic = "PVCT"u8.ToArray();
    private const int CurrentVersion = 1;
    private const int MaxSources = 100_000;
    private const int MaxImages = 20_000_000;
    private const int MaxStringBytes = 8 * 1024 * 1024;
    private readonly string _path;
    private readonly Encoding _utf8 = new UTF8Encoding(false, true);

    /// <summary>
    /// Legacy PVCT v1 file IO. New stores are SQLite; this type is retained only to import old
    /// catalog.bin files and to let tests construct a v1 fixture for migration coverage.
    /// </summary>
    public CatalogStore(string catalogFilePath)
    {
        _path = catalogFilePath;
    }

    public CatalogStore(AppPaths paths) : this(paths.LegacyCatalogPath)
    {
    }

    public CatalogData Load()
    {
        if (!File.Exists(_path))
        {
            return new CatalogData();
        }

        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read,
                64 * 1024, FileOptions.SequentialScan);
            using var reader = new BinaryReader(stream, _utf8, leaveOpen: false);

            var magic = reader.ReadBytes(Magic.Length);
            if (!magic.AsSpan().SequenceEqual(Magic))
            {
                throw new InvalidDataException("索引文件头不正确。");
            }

            var version = reader.ReadInt32();
            if (version != CurrentVersion)
            {
                throw new InvalidDataException($"不支持的索引版本：{version}。");
            }

            var sourceCount = reader.ReadInt32();
            if (sourceCount is < 0 or > MaxSources)
            {
                throw new InvalidDataException("索引中的来源文件夹数量无效。");
            }

            var sources = new List<string>(sourceCount);
            for (var i = 0; i < sourceCount; i++)
            {
                sources.Add(ReadNullableString(reader) ?? string.Empty);
            }

            var imageCount = reader.ReadInt32();
            if (imageCount is < 0 or > MaxImages)
            {
                throw new InvalidDataException("索引中的图片数量无效。");
            }

            var images = new List<ImageRecord>(imageCount);
            for (var i = 0; i < imageCount; i++)
            {
                images.Add(ReadRecord(reader));
            }

            return new CatalogData { Sources = sources, Images = images };
        }
        catch (Exception ex) when (ex is EndOfStreamException or DecoderFallbackException or ArgumentException or FormatException)
        {
            throw new InvalidDataException("索引文件已损坏，将从原图重新建立。", ex);
        }
    }

    public void Save(CatalogData data)
    {
        var directory = Path.GetDirectoryName(_path)!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, $"catalog.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                       64 * 1024, FileOptions.WriteThrough))
            using (var writer = new BinaryWriter(stream, _utf8, leaveOpen: false))
            {
                writer.Write(Magic);
                writer.Write(CurrentVersion);
                writer.Write(data.Sources.Count);
                foreach (var source in data.Sources)
                {
                    WriteString(writer, source);
                }

                writer.Write(data.Images.Count);
                foreach (var image in data.Images)
                {
                    WriteRecord(writer, image);
                }

                writer.Flush();
                stream.Flush(flushToDisk: true);
            }

            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
            catch (IOException)
            {
            }
        }
    }

    private static void WriteString(BinaryWriter writer, string? value)
    {
        writer.Write(value is not null);
        if (value is null)
        {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }

    private static string? ReadNullableString(BinaryReader reader)
    {
        if (!reader.ReadBoolean())
        {
            return null;
        }

        var length = reader.ReadInt32();
        if (length is < 0 or > MaxStringBytes)
        {
            throw new InvalidDataException("索引中的文本长度无效。");
        }

        var bytes = reader.ReadBytes(length);
        if (bytes.Length != length)
        {
            throw new EndOfStreamException();
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static string ReadString(BinaryReader reader)
    {
        return ReadNullableString(reader) ?? string.Empty;
    }

    private static void WriteRecord(BinaryWriter writer, ImageRecord record)
    {
        WriteString(writer, record.FilePath);
        writer.Write(record.FileSize);
        writer.Write(record.ModifiedUtcTicks);
        writer.Write(record.CreatedUtcTicks);
        writer.Write(record.Width);
        writer.Write(record.Height);
        writer.Write(record.Orientation);
        writer.Write(record.MetadataRead);

        writer.Write(record.CapturedAt.HasValue);
        if (record.CapturedAt is { } captured)
        {
            writer.Write(captured.Ticks);
            writer.Write((short)captured.Offset.TotalMinutes);
        }

        WriteNullableDouble(writer, record.Latitude);
        WriteNullableDouble(writer, record.Longitude);
        WriteNullableDouble(writer, record.AltitudeMeters);
        WriteString(writer, record.CameraMaker);
        WriteString(writer, record.CameraModel);
        WriteString(writer, record.LensModel);
        WriteString(writer, record.Album);
        WriteString(writer, record.Keywords);
        WriteString(writer, record.Title);
        WriteString(writer, record.Copyright);

        writer.Write(record.IsoSpeed.HasValue);
        if (record.IsoSpeed is { } iso)
        {
            writer.Write(iso);
        }

        WriteNullableDouble(writer, record.ExposureTimeSeconds);
        WriteNullableDouble(writer, record.FNumber);
        WriteNullableDouble(writer, record.FocalLengthMm);
    }

    private static ImageRecord ReadRecord(BinaryReader reader)
    {
        var path = ReadString(reader);
        var fileSize = reader.ReadInt64();
        var modified = reader.ReadInt64();
        var created = reader.ReadInt64();
        var width = reader.ReadInt32();
        var height = reader.ReadInt32();
        var orientation = reader.ReadInt32();
        var metadataRead = reader.ReadBoolean();

        DateTimeOffset? captured = null;
        if (reader.ReadBoolean())
        {
            var ticks = reader.ReadInt64();
            var offset = reader.ReadInt16();
            if (offset is < -14 * 60 or > 14 * 60)
            {
                throw new InvalidDataException("索引中的时区偏移无效。");
            }

            try
            {
                captured = new DateTimeOffset(ticks, TimeSpan.FromMinutes(offset));
            }
            catch (ArgumentOutOfRangeException ex)
            {
                throw new InvalidDataException("索引中的拍摄时间无效。", ex);
            }
        }

        var latitude = ReadNullableDouble(reader);
        var longitude = ReadNullableDouble(reader);
        var altitude = ReadNullableDouble(reader);
        var maker = ReadNullableString(reader);
        var model = ReadNullableString(reader);
        var lens = ReadNullableString(reader);
        var album = ReadNullableString(reader);
        var keywords = ReadNullableString(reader);
        var title = ReadNullableString(reader);
        var copyright = ReadNullableString(reader);
        uint? iso = reader.ReadBoolean() ? reader.ReadUInt32() : null;
        var exposure = ReadNullableDouble(reader);
        var fNumber = ReadNullableDouble(reader);
        var focalLength = ReadNullableDouble(reader);

        return new ImageRecord
        {
            FilePath = path,
            FileSize = fileSize,
            ModifiedUtcTicks = modified,
            CreatedUtcTicks = created,
            Width = width,
            Height = height,
            Orientation = orientation is >= 1 and <= 8 ? orientation : 1,
            MetadataRead = metadataRead,
            CapturedAt = captured,
            Latitude = latitude,
            Longitude = longitude,
            AltitudeMeters = altitude,
            CameraMaker = maker,
            CameraModel = model,
            LensModel = lens,
            Album = album,
            Keywords = keywords,
            Title = title,
            Copyright = copyright,
            IsoSpeed = iso,
            ExposureTimeSeconds = exposure,
            FNumber = fNumber,
            FocalLengthMm = focalLength
        };
    }

    private static void WriteNullableDouble(BinaryWriter writer, double? value)
    {
        writer.Write(value.HasValue);
        if (value is { } number)
        {
            writer.Write(number);
        }
    }

    private static double? ReadNullableDouble(BinaryReader reader)
    {
        return reader.ReadBoolean() ? reader.ReadDouble() : null;
    }
}
