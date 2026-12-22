using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PicViewer.Core.Imaging;
using PicViewer.Core.Metadata;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public static class AiImageEncoder
{
    public const int MaxDimension = 1600;
    public const int VisualMaxDimension = 1024;
    public const int ResearchMaxDimension = 1600;
    public const int JpegQuality = 88;
    public const string VisualEncodingVersion = "jpeg-q88-max1024-v1";
    public const string ResearchEncodingVersion = "jpeg-q88-max1600-v1";

    public static int MaxDimensionForMode(string? mode)
        => string.Equals(mode, AiTagModes.Visual, StringComparison.OrdinalIgnoreCase)
            ? VisualMaxDimension
            : ResearchMaxDimension;

    public static string GetEncodingVersion(int maxDimension)
        => maxDimension <= VisualMaxDimension ? VisualEncodingVersion : ResearchEncodingVersion;

    /// <summary>
    /// Decode the original read-only, apply orientation correction, bound longest edge to 1600,
    /// and re-encode JPEG at quality 88 without carrying original metadata (EXIF/GPS).
    /// </summary>
    public static byte[] EncodeJpeg(string filePath, int maxDimension = MaxDimension)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
        {
            throw new InvalidDataException("无法解码图片以生成 AI 输入。");
        }

        var record = new ImageRecord
        {
            FilePath = filePath,
            FileSize = info.Length,
            ModifiedUtcTicks = info.LastWriteTimeUtc.Ticks,
            CreatedUtcTicks = info.CreationTimeUtc.Ticks,
            MetadataVersion = 1
        };
        try
        {
            record = new WindowsPropertyMetadataReader().Read(record);
        }
        catch (Exception)
        {
            // Fall through: EncodeJpegForRecord will still decode with WIC without downscale
            // sizing metadata. Below we verify the derived size after decoding.
        }

        var decoded = ImageDecodeHelper.DecodeOriented(record, maxDimension)
                      ?? throw new InvalidDataException("无法解码图片以生成 AI 输入。");
        if (record.Width <= 0 || record.Height <= 0)
        {
            decoded = BoundToMaxDimension(decoded, maxDimension);
        }

        return EncodeBitmap(decoded);
    }

    private static BitmapSource BoundToMaxDimension(BitmapSource source, int maxDimension)
    {
        var longest = Math.Max(source.PixelWidth, source.PixelHeight);
        if (longest <= maxDimension || maxDimension <= 0)
        {
            return source;
        }

        var scale = (double)maxDimension / longest;
        var transformed = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        transformed.Freeze();
        return transformed;
    }

    public static byte[] EncodeJpegForRecord(ImageRecord record, int maxDimension = MaxDimension)
    {
        var decoded = ImageDecodeHelper.DecodeOriented(record, maxDimension)
                      ?? throw new InvalidDataException("无法解码图片以生成 AI 输入。");
        if (maxDimension > 0 && Math.Max(decoded.PixelWidth, decoded.PixelHeight) > maxDimension)
        {
            decoded = BoundToMaxDimension(decoded, maxDimension);
        }

        return EncodeBitmap(decoded);
    }

    public static byte[] EncodeBitmap(BitmapSource bitmap)
    {
        // Wrap in a fresh frame with null metadata so original EXIF/GPS can never be copied.
        var clean = new FormatConvertedBitmap(bitmap, PixelFormats.Bgr24, null, 0);
        var frame = BitmapFrame.Create(clean, null, null, null);
        var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
        encoder.Frames.Add(frame);
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    public static string ToDataUrl(byte[] jpegBytes)
        => "data:image/jpeg;base64," + Convert.ToBase64String(jpegBytes);

    public static string EncodeRecordAsDataUrl(ImageRecord record, int maxDimension = MaxDimension)
        => ToDataUrl(EncodeJpegForRecord(record, maxDimension));

    public static string EncodeRecordAsDataUrlForMode(ImageRecord record, string? mode)
        => ToDataUrl(EncodeJpegForRecord(record, MaxDimensionForMode(mode)));
}
