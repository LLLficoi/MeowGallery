using System.Runtime.InteropServices;
using PicViewer.Core.Models;

namespace PicViewer.Core;

/// <summary>Natural, case-insensitive ordering in the spirit of Windows Explorer.</summary>
public sealed class NaturalStringComparer : IComparer<string>
{
    public static NaturalStringComparer Instance { get; } = new();

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StrCmpLogicalW(string x, string y);

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null)
        {
            return -1;
        }

        if (y is null)
        {
            return 1;
        }

        try
        {
            var result = StrCmpLogicalW(x, y);
            return result != 0 ? result : string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
        }
        catch (DllNotFoundException)
        {
            return string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
        }
    }
}

public sealed class PhotoRecordComparer : IComparer<ImageRecord>
{
    private readonly PhotoSortField _field;
    private readonly bool _descending;

    public PhotoRecordComparer(PhotoSortField field, bool descending)
    {
        _field = field;
        _descending = descending;
    }

    public int Compare(ImageRecord? x, ImageRecord? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null)
        {
            return -1;
        }

        if (y is null)
        {
            return 1;
        }

        int primary;
        if (_field == PhotoSortField.Name)
        {
            primary = NaturalStringComparer.Instance.Compare(x.FileName, y.FileName);
        }
        else
        {
            primary = x.ModifiedUtcTicks.CompareTo(y.ModifiedUtcTicks);
            if (primary == 0)
            {
                primary = NaturalStringComparer.Instance.Compare(x.FileName, y.FileName);
            }
        }

        if (primary == 0)
        {
            primary = string.Compare(x.FilePath, y.FilePath, StringComparison.OrdinalIgnoreCase);
        }

        if (_descending)
        {
            primary = -primary;
        }

        return primary != 0
            ? primary
            : string.Compare(x.FilePath, y.FilePath, StringComparison.Ordinal);
    }
}

public static class PhotoComparer
{
    public static IComparer<ImageRecord> Create(PhotoSortField field, bool descending)
    {
        return new PhotoRecordComparer(field, descending);
    }
}
