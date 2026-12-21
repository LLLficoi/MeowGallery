using System.Globalization;

namespace PicViewer.ViewModels;

public static class DisplayFormatter
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private static readonly CultureInfo Chinese = CultureInfo.GetCultureInfo("zh-CN");

    public static string FormatDate(DateTime local)
    {
        return local.ToString("yyyy.MM.dd  HH:mm", Invariant);
    }

    public static string FormatDate(DateTimeOffset value)
    {
        return value.ToString("yyyy.MM.dd  HH:mm", Invariant);
    }

    public static string FormatDateLong(DateTimeOffset value)
    {
        return value.ToString("yyyy年M月d日  HH:mm", Chinese);
    }

    public static string FormatCompactDate(DateTimeOffset value)
    {
        return value.ToString("yyyy.MM.dd HH:mm", Invariant);
    }

    public static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        double value = bytes / 1024.0;
        string[] units = { "KB", "MB", "GB", "TB" };
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024.0;
            unit++;
        }

        var format = value >= 100 ? "0" : value >= 10 ? "0.0" : "0.##";
        return value.ToString(format, Invariant) + " " + units[unit];
    }

    public static string FormatCount(int count)
    {
        return count.ToString("N0", Invariant);
    }
}
