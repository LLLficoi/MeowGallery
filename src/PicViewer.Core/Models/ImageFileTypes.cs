using System.IO;

namespace PicViewer.Core.Models;

public static class ImageFileTypes
{
    private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif",
        ".png", ".bmp", ".gif", ".tif", ".tiff",
        ".webp", ".heic", ".heif", ".avif", ".jxr", ".wdp"
    };

    public static IReadOnlyCollection<string> All => Extensions;

    public static bool IsSupported(string path) => Extensions.Contains(Path.GetExtension(path));
}
