using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Windows.Media.Imaging;
using PicViewer.Core.Models;

namespace PicViewer.Core.Metadata;

public interface IImageMetadataReader
{
    ImageRecord Read(ImageRecord fileIdentity);
}

/// <summary>
/// Reads standard photo properties through the Windows Property System. Opening a property
/// store with GPS_DEFAULT is read-only; the image file is never written to.
/// </summary>
public sealed class WindowsPropertyMetadataReader : IImageMetadataReader
{
    private static readonly Guid IidPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");

    private enum Key
    {
        DateTaken,
        CameraMaker,
        CameraModel,
        LensModel,
        Album,
        Orientation,
        Latitude,
        LatitudeRef,
        Longitude,
        LongitudeRef,
        Altitude,
        AltitudeRef,
        IsoSpeed,
        ExposureTime,
        FNumber,
        FocalLength,
        Keywords,
        Title,
        Copyright,
        Width,
        Height
    }

    private static readonly PROPERTYKEY?[] PropertyKeys = BuildKeys();

    private static PROPERTYKEY?[] BuildKeys()
    {
        string[] names =
        {
            "System.Photo.DateTaken",
            "System.Photo.CameraManufacturer",
            "System.Photo.CameraModel",
            "System.Photo.LensModel",
            "System.Photo.Album",
            "System.Photo.Orientation",
            "System.GPS.Latitude",
            "System.GPS.LatitudeRef",
            "System.GPS.Longitude",
            "System.GPS.LongitudeRef",
            "System.GPS.Altitude",
            "System.GPS.AltitudeRef",
            "System.Photo.ISOSpeed",
            "System.Photo.ExposureTime",
            "System.Photo.FNumber",
            "System.Photo.FocalLength",
            "System.Photo.Keywords",
            "System.Photo.Title",
            "System.Photo.Copyright",
            "System.Image.HorizontalSize",
            "System.Image.VerticalSize"
        };

        var keys = new PROPERTYKEY?[names.Length];
        for (var i = 0; i < names.Length; i++)
        {
            keys[i] = TryGetPropertyKey(names[i]);
        }

        return keys;
    }

    public ImageRecord Read(ImageRecord fileIdentity)
    {
        IPropertyStore? store = null;
        try
        {
            var iid = IidPropertyStore;
            var hr = SHGetPropertyStoreFromParsingName(
                fileIdentity.FilePath, IntPtr.Zero, 0, ref iid, out store);
            if (hr != 0 || store is null)
            {
                return WithProbeFallback(fileIdentity, 0, 1, false);
            }

            var width = (int)Math.Min(GetUInt32(store, Key.Width) ?? 0, int.MaxValue);
            var height = (int)Math.Min(GetUInt32(store, Key.Height) ?? 0, int.MaxValue);
            var orientation = (int)(GetUInt32(store, Key.Orientation) ?? 1);
            if (orientation is < 1 or > 8)
            {
                orientation = 1;
            }

            var captured = GetFileTimeLocal(store, Key.DateTaken);
            var latitude = ReadCoordinate(store, Key.Latitude, Key.LatitudeRef);
            var longitude = ReadCoordinate(store, Key.Longitude, Key.LongitudeRef);
            var altitude = GetDouble(store, Key.Altitude);
            if (altitude is not null && (GetUInt32(store, Key.AltitudeRef) ?? 0) == 1)
            {
                altitude = -altitude;
            }

            var maker = Clean(GetString(store, Key.CameraMaker));
            var model = Clean(GetString(store, Key.CameraModel));
            var lens = Clean(GetString(store, Key.LensModel));
            var album = Clean(GetString(store, Key.Album));
            var keywords = JoinTags(GetStringList(store, Key.Keywords));
            var title = Clean(GetString(store, Key.Title));
            var copyright = Clean(GetString(store, Key.Copyright));
            var isoValue = GetUInt32(store, Key.IsoSpeed);
            uint? iso = isoValue is > 0 ? isoValue : null;
            var exposure = GetDouble(store, Key.ExposureTime);
            if (exposure is <= 0)
            {
                exposure = null;
            }

            var fNumber = GetDouble(store, Key.FNumber);
            if (fNumber is <= 0)
            {
                fNumber = null;
            }

            var focal = GetDouble(store, Key.FocalLength);
            if (focal is <= 0)
            {
                focal = null;
            }

            var record = fileIdentity with
            {
                Width = width,
                Height = height,
                Orientation = orientation,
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
                FocalLengthMm = focal,
                MetadataRead = true
            };

            return WithProbeFallback(record, width, orientation, true);
        }
        catch (Exception ex) when (IsRecoverable(ex))
        {
            return WithProbeFallback(fileIdentity, 0, 1, false);
        }
        finally
        {
            if (store is not null)
            {
                try
                {
                    Marshal.ReleaseComObject(store);
                }
                catch (Exception)
                {
                }
            }
        }
    }

    private static ImageRecord WithProbeFallback(ImageRecord identity, int width, int orientation, bool metadataRead)
    {
        if (width <= 0 || identity.Height <= 0)
        {
            try
            {
                using var stream = new FileStream(identity.FilePath, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 32 * 1024, FileOptions.SequentialScan);
                var decoder = BitmapDecoder.Create(stream,
                    BitmapCreateOptions.DelayCreation | BitmapCreateOptions.IgnoreColorProfile,
                    BitmapCacheOption.None);
                if (decoder.Frames.Count > 0)
                {
                    var frame = decoder.Frames[0];
                    width = frame.PixelWidth;
                    var height = frame.PixelHeight;
                    if (width > 0 && height > 0)
                    {
                        if (orientation is 5 or 6 or 7 or 8)
                        {
                            (width, height) = (height, width);
                        }

                        return identity with
                        {
                            Width = width,
                            Height = height,
                            Orientation = orientation,
                            MetadataRead = metadataRead
                        };
                    }
                }
            }
            catch (Exception ex) when (IsRecoverable(ex))
            {
            }
        }

        return identity with
        {
            Width = width,
            Orientation = orientation,
            MetadataRead = metadataRead
        };
    }

    private static bool IsRecoverable(Exception ex)
    {
        return ex is IOException
            or UnauthorizedAccessException
            or COMException
            or ArgumentException
            or FormatException
            or OverflowException
            or NotSupportedException
            or InvalidOperationException
            or System.Security.SecurityException;
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().TrimEnd('\0').Trim();
    }

    private static string? JoinTags(List<string>? values)
    {
        if (values is null || values.Count == 0)
        {
            return null;
        }

        var cleaned = values.Select(Clean).Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().Take(64).ToArray();
        return cleaned.Length == 0 ? null : string.Join("、", cleaned);
    }

    private static double? ReadCoordinate(IPropertyStore store, Key valueKey, Key refKey)
    {
        var values = GetDoubleList(store, valueKey);
        if (values is null || values.Count == 0)
        {
            return null;
        }

        double degrees;
        if (values.Count >= 3)
        {
            degrees = values[0] + values[1] / 60.0 + values[2] / 3600.0;
        }
        else if (values.Count == 2)
        {
            degrees = values[0] + values[1] / 60.0;
        }
        else
        {
            degrees = values[0];
        }

        var reference = Clean(GetString(store, refKey));
        if (!string.IsNullOrEmpty(reference) &&
            (reference.StartsWith("S", StringComparison.OrdinalIgnoreCase) ||
             reference.StartsWith("W", StringComparison.OrdinalIgnoreCase)))
        {
            degrees = -Math.Abs(degrees);
        }

        if (double.IsNaN(degrees) || double.IsInfinity(degrees) || degrees is < -180 or > 180)
        {
            return null;
        }

        return degrees;
    }

    private static string? GetString(IPropertyStore store, Key key)
    {
        if (!TryGetValue(store, key, out var value))
        {
            return null;
        }

        try
        {
            return ExtractString(ref value);
        }
        finally
        {
            Clear(ref value);
        }
    }

    private static List<string>? GetStringList(IPropertyStore store, Key key)
    {
        if (!TryGetValue(store, key, out var value))
        {
            return null;
        }

        try
        {
            var vt = value.VarType;
            var isVector = (vt & 0x1000) != 0;
            var elementType = (ushort)(vt & 0x0FFF);
            if (!isVector)
            {
                var single = ExtractString(ref value);
                return string.IsNullOrWhiteSpace(single) ? null : new List<string> { single };
            }

            if (value.PointerValue == IntPtr.Zero)
            {
                return null;
            }

            var vector = value.Vector;
            if (vector.Count > 4096)
            {
                return null;
            }

            var result = new List<string>((int)Math.Min(vector.Count, 4096));
            for (var i = 0; i < vector.Count; i++)
            {
                var pointer = Marshal.ReadIntPtr(vector.Pointer, i * IntPtr.Size);
                if (pointer == IntPtr.Zero)
                {
                    continue;
                }

                var text = elementType switch
                {
                    31 => Marshal.PtrToStringUni(pointer),
                    8 => Marshal.PtrToStringBSTR(pointer),
                    30 => Marshal.PtrToStringAnsi(pointer),
                    _ => null
                };
                if (!string.IsNullOrWhiteSpace(text))
                {
                    result.Add(text);
                }
            }

            return result;
        }
        finally
        {
            Clear(ref value);
        }
    }

    private static List<double>? GetDoubleList(IPropertyStore store, Key key)
    {
        if (!TryGetValue(store, key, out var value))
        {
            return null;
        }

        try
        {
            var vt = value.VarType;
            var isVector = (vt & 0x1000) != 0;
            var elementType = (ushort)(vt & 0x0FFF);
            if (!isVector)
            {
                var single = ExtractDouble(ref value);
                return single.HasValue ? new List<double> { single.Value } : null;
            }

            if (value.PointerValue == IntPtr.Zero)
            {
                return null;
            }

            var vector = value.Vector;
            if (vector.Count is 0 or > 4096)
            {
                return null;
            }

            var result = new List<double>((int)vector.Count);
            var count = (int)vector.Count;
            if (elementType == 5) // VT_R8
            {
                var buffer = new double[count];
                Marshal.Copy(vector.Pointer, buffer, 0, count);
                result.AddRange(buffer);
            }
            else if (elementType == 4) // VT_R4
            {
                var buffer = new float[count];
                Marshal.Copy(vector.Pointer, buffer, 0, count);
                result.AddRange(buffer.Select(v => (double)v));
            }
            else if (elementType is 18 or 19) // VT_UI2 / VT_UI4
            {
                for (var i = 0; i < count; i++)
                {
                    var raw = elementType == 18
                        ? (uint)Marshal.ReadInt16(vector.Pointer, i * 2)
                        : (uint)Marshal.ReadInt32(vector.Pointer, i * 4);
                    result.Add(raw);
                }
            }
            else
            {
                return null;
            }

            return result;
        }
        finally
        {
            Clear(ref value);
        }
    }

    private static uint? GetUInt32(IPropertyStore store, Key key)
    {
        if (!TryGetValue(store, key, out var value))
        {
            return null;
        }

        try
        {
            return ExtractUInt32(ref value);
        }
        finally
        {
            Clear(ref value);
        }
    }

    private static double? GetDouble(IPropertyStore store, Key key)
    {
        if (!TryGetValue(store, key, out var value))
        {
            return null;
        }

        try
        {
            return ExtractDouble(ref value);
        }
        finally
        {
            Clear(ref value);
        }
    }

    private static DateTimeOffset? GetFileTimeLocal(IPropertyStore store, Key key)
    {
        if (!TryGetValue(store, key, out var value))
        {
            return null;
        }

        try
        {
            if (value.VarType == 64) // VT_FILETIME
            {
                var fileTime = ((long)(uint)value.FileTime.dwHighDateTime << 32) |
                               (uint)value.FileTime.dwLowDateTime;
                if (fileTime <= 0)
                {
                    return null;
                }

                var utc = DateTime.FromFileTimeUtc(fileTime);
                return new DateTimeOffset(utc).ToLocalTime();
            }

            if (value.VarType == 7) // VT_DATE
            {
                var date = DateTime.FromOADate(value.DoubleValue);
                return new DateTimeOffset(DateTime.SpecifyKind(date, DateTimeKind.Local));
            }

            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
        finally
        {
            Clear(ref value);
        }
    }

    private static string? ExtractString(ref PropVariant value)
    {
        return value.VarType switch
        {
            31 => Marshal.PtrToStringUni(value.PointerValue),
            8 => Marshal.PtrToStringBSTR(value.PointerValue),
            30 => Marshal.PtrToStringAnsi(value.PointerValue),
            _ => null
        };
    }

    private static uint? ExtractUInt32(ref PropVariant value)
    {
        return value.VarType switch
        {
            2 => value.Int16Value >= 0 ? (uint)value.Int16Value : null,
            3 => (uint)value.Int32Value,
            17 => value.ByteValue,
            18 => value.UInt16Value,
            19 => value.UInt32Value,
            20 => value.Int64Value is >= 0 and <= uint.MaxValue ? (uint)value.Int64Value : null,
            21 => value.UInt64Value <= uint.MaxValue ? (uint)value.UInt64Value : null,
            11 => value.BoolValue != 0 ? 1u : 0u,
            _ => null
        };
    }

    private static double? ExtractDouble(ref PropVariant value)
    {
        if (value.VarType == 5)
        {
            return value.DoubleValue;
        }

        if (value.VarType == 4)
        {
            return value.FloatValue;
        }

        var integer = ExtractUInt32(ref value);
        if (integer.HasValue)
        {
            return integer.Value;
        }

        if (value.VarType is 31 or 8)
        {
            var text = ExtractString(ref value);
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
            {
                return parsed;
            }
        }

        return null;
    }

    private static bool TryGetValue(IPropertyStore store, Key key, out PropVariant value)
    {
        value = default;
        var pk = PropertyKeys[(int)key];
        if (pk is null)
        {
            return false;
        }

        var propertyKey = pk.Value;
        if (store.GetValue(ref propertyKey, out value) != 0)
        {
            return false;
        }

        if (value.VarType is 0 or 1)
        {
            return false;
        }

        return true;
    }

    private static void Clear(ref PropVariant value)
    {
        if (value.VarType != 0)
        {
            PropVariantClear(ref value);
        }
    }

    private static PROPERTYKEY? TryGetPropertyKey(string canonicalName)
    {
        try
        {
            return PSGetPropertyKeyFromName(canonicalName, out var key) == 0 ? key : null;
        }
        catch (DllNotFoundException)
        {
            return null;
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PROPERTYKEY
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CAVector
    {
        public uint Count;
        public IntPtr Pointer;
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort VarType;
        [FieldOffset(8)] public IntPtr PointerValue;
        [FieldOffset(8)] public byte ByteValue;
        [FieldOffset(8)] public short Int16Value;
        [FieldOffset(8)] public ushort UInt16Value;
        [FieldOffset(8)] public int Int32Value;
        [FieldOffset(8)] public uint UInt32Value;
        [FieldOffset(8)] public long Int64Value;
        [FieldOffset(8)] public ulong UInt64Value;
        [FieldOffset(8)] public short BoolValue;
        [FieldOffset(8)] public float FloatValue;
        [FieldOffset(8)] public double DoubleValue;
        [FieldOffset(8)] public FILETIME FileTime;
        [FieldOffset(8)] public CAVector Vector;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint propertyCount);

        [PreserveSig]
        int GetAt(uint propertyIndex, out PROPERTYKEY key);

        [PreserveSig]
        int GetValue(ref PROPERTYKEY key, out PropVariant value);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHGetPropertyStoreFromParsingName(
        string path,
        IntPtr propertyBag,
        uint flags,
        ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);

    [DllImport("propsys.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int PSGetPropertyKeyFromName(string name, out PROPERTYKEY key);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int PropVariantClear(ref PropVariant value);
}
