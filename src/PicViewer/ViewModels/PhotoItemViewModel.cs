using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PicViewer.Core.Imaging;
using PicViewer.Core.Models;

namespace PicViewer.ViewModels;

public sealed class PhotoItemViewModel : ObservableObject
{
    private readonly ThumbnailService _thumbnailService;
    private WeakReference<BitmapSource>? _thumbnailReference;
    private bool _isLoadingThumbnail;
    private bool _thumbnailFailed;
    private bool _isSelected;
    private bool _isBatchSelected;
    private int _displayIndex;

    public PhotoItemViewModel(ImageRecord record, ThumbnailService thumbnailService)
    {
        Record = record;
        _thumbnailService = thumbnailService;
        ModifiedDisplay = DisplayFormatter.FormatDate(
            new DateTime(record.ModifiedUtcTicks, DateTimeKind.Utc).ToLocalTime());
    }

    public ImageRecord Record { get; }
    public string FileName => Record.FileName;
    public string ModifiedDisplay { get; }
    public string CaptureDisplay => Record.CapturedAt is { } captured
        ? DisplayFormatter.FormatDateLong(captured)
        : "未记录";
    public string CaptureCompactDisplay => Record.CapturedAt is { } captured
        ? DisplayFormatter.FormatCompactDate(captured)
        : "—";
    public string SizeDisplay => DisplayFormatter.FormatSize(Record.FileSize);
    public string DimensionsDisplay => Record.Width > 0 && Record.Height > 0
        ? $"{Record.Width} × {Record.Height}"
        : "未知尺寸";
    public string FormatDisplay => string.IsNullOrWhiteSpace(Record.FormatName) ? "图片" : Record.FormatName;
    public string SourceAlbum => Record.SourceAlbum;
    public string FolderDisplay => Path.GetDirectoryName(Record.FilePath) ?? string.Empty;
    public string FilePath => Record.FilePath;
    public string ModifiedLongDisplay => DisplayFormatter.FormatDateLong(
        new DateTimeOffset(new DateTime(Record.ModifiedUtcTicks, DateTimeKind.Utc).ToLocalTime()));
    public bool HasLocation => Record.HasLocation;
    public bool HasKeywords => Record.HasKeywords;
    public bool HasCameraParams => !string.IsNullOrWhiteSpace(CameraParamsDisplay);
    public bool HasSourceTitle => !string.IsNullOrWhiteSpace(Record.Title);
    public string TitleDisplay => Record.Title ?? string.Empty;
    public string KeywordsDisplay => Record.Keywords ?? string.Empty;
    public string LocationDisplay
    {
        get
        {
            if (Record.Latitude is not { } lat || Record.Longitude is not { } lon)
            {
                return "未记录拍摄地点";
            }

            var latitudeText = $"{Math.Abs(lat):F6}° {(lat >= 0 ? "N" : "S")}";
            var longitudeText = $"{Math.Abs(lon):F6}° {(lon >= 0 ? "E" : "W")}";
            var altitude = Record.AltitudeMeters is { } alt ? $"  ·  海拔 {alt:0.#} m" : string.Empty;
            return $"{latitudeText}  {longitudeText}{altitude}";
        }
    }

    public string CameraDisplay
    {
        get
        {
            var maker = Record.CameraMaker?.Trim();
            var model = Record.CameraModel?.Trim();
            if (string.IsNullOrWhiteSpace(model))
            {
                return string.IsNullOrWhiteSpace(maker) ? "未记录" : maker;
            }

            if (string.IsNullOrWhiteSpace(maker) ||
                model.StartsWith(maker, StringComparison.OrdinalIgnoreCase))
            {
                return model;
            }

            return $"{maker}  {model}";
        }
    }

    public string CameraParamsDisplay
    {
        get
        {
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(Record.LensModel))
            {
                parts.Add(Record.LensModel.Trim());
            }

            if (Record.ExposureTimeSeconds is { } seconds && seconds > 0)
            {
                if (seconds < 1)
                {
                    var denominator = (int)Math.Round(1.0 / seconds);
                    parts.Add($"1/{Math.Max(1, denominator)} 秒");
                }
                else
                {
                    parts.Add($"{seconds:0.#} 秒");
                }
            }

            if (Record.FNumber is { } fNumber && fNumber > 0)
            {
                parts.Add($"ƒ/{fNumber:0.#}");
            }

            if (Record.IsoSpeed is { } iso && iso > 0)
            {
                parts.Add($"ISO {iso}");
            }

            if (Record.FocalLengthMm is { } focal && focal > 0)
            {
                parts.Add($"{focal:0.#} mm");
            }

            return string.Join("  ·  ", parts);
        }
    }

    public string AccessibleName => $"{FileName}，修改时间 {ModifiedDisplay}，{DimensionsDisplay}，{SizeDisplay}";
    public string LightboxSubtitle => $"{CaptureDisplay}  ·  {DimensionsDisplay}  ·  {SizeDisplay}";

    public int DisplayIndex
    {
        get => _displayIndex;
        set => _displayIndex = value;
    }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }

    public bool IsBatchSelected
    {
        get => _isBatchSelected;
        set
        {
            if (_isBatchSelected == value)
            {
                return;
            }

            _isBatchSelected = value;
            OnPropertyChanged();
        }
    }

    public bool IsThumbnailFailed => _thumbnailFailed;

    /// <summary>
    /// WPF bindings read this property as virtualized cards are realized. The property starts
    /// an asynchronous load on demand, but only holds a weak reference so off-screen items
    /// cannot accumulate decoded bitmaps; the service's bounded LRU remains the strong cache.
    /// </summary>
    public ImageSource? Thumbnail
    {
        get
        {
            if (_thumbnailReference is not null && _thumbnailReference.TryGetTarget(out var cached))
            {
                return cached;
            }

            if (!_thumbnailFailed && !_isLoadingThumbnail)
            {
                _ = LoadThumbnailAsync();
            }

            return null;
        }
    }

    public BitmapSource? GetLoadedThumbnail()
    {
        return _thumbnailReference is not null && _thumbnailReference.TryGetTarget(out var cached)
            ? cached
            : null;
    }

    public async Task LoadThumbnailAsync()
    {
        if (_thumbnailReference is not null && _thumbnailReference.TryGetTarget(out _))
        {
            return;
        }

        if (_isLoadingThumbnail || _thumbnailFailed)
        {
            return;
        }

        _isLoadingThumbnail = true;
        try
        {
            // Let the current binding pass finish before notifying the UI.
            await Task.Yield();
            var bitmap = await _thumbnailService.GetThumbnailAsync(Record);
            if (bitmap is null)
            {
                _thumbnailFailed = true;
                OnPropertyChanged(nameof(IsThumbnailFailed));
                return;
            }

            _thumbnailReference = new WeakReference<BitmapSource>(bitmap);
            _thumbnailFailed = false;
            OnPropertyChanged(nameof(Thumbnail));
            OnPropertyChanged(nameof(IsThumbnailFailed));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            _thumbnailFailed = true;
            OnPropertyChanged(nameof(IsThumbnailFailed));
        }
        finally
        {
            _isLoadingThumbnail = false;
        }
    }
}
