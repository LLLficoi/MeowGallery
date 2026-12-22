using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PicViewer.Core.Models;

namespace PicViewer.Core.Imaging;

internal static class ImageDecodeHelper
{
    /// <summary>
    /// Decodes with WIC downscaling, then applies EXIF orientation in memory only.
    /// The returned bitmap is frozen and safe to hand to the UI thread.
    /// </summary>
    public static BitmapSource DecodeOriented(ImageRecord record, int maxDimension, bool verifySignature = false)
    {
        var image = new BitmapImage();
        using (var stream = new FileStream(
                   record.FilePath,
                   FileMode.Open,
                   FileAccess.Read,
                   verifySignature ? FileShare.Read : FileShare.ReadWrite | FileShare.Delete,
                   64 * 1024,
                   FileOptions.SequentialScan))
        {
            // Discovery must decode the exact file checked here, with replacement and writes
            // excluded while WIC reads the stream. Ordinary previews retain permissive sharing.
            if (verifySignature && (stream.Length != record.FileSize ||
                File.GetLastWriteTimeUtc(stream.SafeFileHandle).Ticks != record.ModifiedUtcTicks))
            {
                throw new IOException("图片已变化，请重新扫描后再识别。");
            }

            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
            image.StreamSource = stream;

            // Record dimensions describe the displayed (already oriented) image.
            // WIC decodes the stored bitmap, so un-swap quarter-turn cases for decode sizing.
            var rawWidth = record.RawWidth;
            var rawHeight = record.RawHeight;
            var longest = Math.Max(rawWidth, rawHeight);
            if (longest > maxDimension && rawWidth > 0 && rawHeight > 0)
            {
                if (rawWidth >= rawHeight)
                {
                    image.DecodePixelWidth = maxDimension;
                }
                else
                {
                    image.DecodePixelHeight = maxDimension;
                }
            }

            image.EndInit();
        }

        image.Freeze();
        return ApplyOrientation(image, record.Orientation);
    }

    private static BitmapSource ApplyOrientation(BitmapSource source, int orientation)
    {
        if (orientation is <= 1 or > 8)
        {
            return source;
        }

        return orientation switch
        {
            2 => FlipHorizontal(source),
            3 => Rotate(source, 180),
            4 => FlipVertical(source),
            5 => FlipHorizontal(Rotate(source, 90)),
            6 => Rotate(source, 90),
            7 => FlipHorizontal(Rotate(source, 270)),
            8 => Rotate(source, 270),
            _ => source
        };
    }

    private static BitmapSource Rotate(BitmapSource source, double angle)
    {
        var transformed = new TransformedBitmap(source, new RotateTransform(angle));
        transformed.Freeze();
        return transformed;
    }

    private static BitmapSource FlipHorizontal(BitmapSource source)
    {
        var transformed = new TransformedBitmap(source, new ScaleTransform(-1, 1));
        transformed.Freeze();
        return transformed;
    }

    private static BitmapSource FlipVertical(BitmapSource source)
    {
        var transformed = new TransformedBitmap(source, new ScaleTransform(1, -1));
        transformed.Freeze();
        return transformed;
    }
}
