using System.IO;

namespace PicViewer.Core;

public static class PathUtility
{
    public static string NormalizeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("文件夹路径不能为空。", nameof(path));
        }

        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim().Trim('"')));
    }

    public static bool IsUnder(string filePath, string sourceFolder)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceFolder));
        var rootWithSeparator = Path.EndsInDirectorySeparator(root)
            ? root
            : root + Path.DirectorySeparatorChar;
        return filePath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase);
    }

    public static string FolderDisplayName(string folder)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(folder);
        var name = Path.GetFileName(trimmed);
        return string.IsNullOrWhiteSpace(name) ? trimmed : name;
    }
}
