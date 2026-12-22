using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PicViewer.Core.Imaging;
using PicViewer.Core.Models;

namespace PicViewer.Core;

public static class AiImageEncoder
{
    public const int MaxDimension = 1600;
    public const int JpegQuality = 88;

    /// <summary>
    /// Decode the original read-only, apply orientation correction, bound longest edge to 1600,
    /// and re-encode JPEG at quality 88 without carrying original metadata (EXIF/GPS).
    /// </summary>
    public static byte[] EncodeJpeg(string filePath, int maxDimension = MaxDimension)
    {
        var record = new ImageRecord { FilePath = filePath };
        var decoded = ImageDecodeHelper.DecodeOriented(record, maxDimension)
                      ?? throw new InvalidDataException("无法解码图片以生成 AI 输入。");
        return EncodeBitmap(decoded);
    }

    public static byte[] EncodeJpegForRecord(ImageRecord record, int maxDimension = MaxDimension)
    {
        var decoded = ImageDecodeHelper.DecodeOriented(record, maxDimension)
                      ?? throw new InvalidDataException("无法解码图片以生成 AI 输入。");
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

    public static string EncodeRecordAsDataUrl(ImageRecord record)
        => ToDataUrl(EncodeJpegForRecord(record));
}
