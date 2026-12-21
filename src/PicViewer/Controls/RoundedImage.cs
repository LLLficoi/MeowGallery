using System.Windows;
using System.Windows.Media;

namespace PicViewer.Controls;

/// <summary>
/// A lightweight, hit-test-transparent image element that draws an image aspect-fit into a
/// rounded rectangle. Avoids the heavy visual tree of a Border + Image + clipping geometry.
/// </summary>
public sealed class RoundedImage : FrameworkElement
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
        nameof(Source),
        typeof(ImageSource),
        typeof(RoundedImage),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(
        nameof(Radius),
        typeof(double),
        typeof(RoundedImage),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public RoundedImage()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);
    }

    public ImageSource? Source
    {
        get => (ImageSource?)GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public double Radius
    {
        get => (double)GetValue(RadiusProperty);
        set => SetValue(RadiusProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var width = double.IsInfinity(availableSize.Width) ? (Source?.Width ?? 0) : availableSize.Width;
        var height = double.IsInfinity(availableSize.Height) ? (Source?.Height ?? 0) : availableSize.Height;
        return new Size(Math.Max(0, width), Math.Max(0, height));
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (Source is not { } source || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var sourceWidth = source.Width;
        var sourceHeight = source.Height;
        if (sourceWidth <= 0 || sourceHeight <= 0 || double.IsNaN(sourceWidth) || double.IsNaN(sourceHeight))
        {
            return;
        }

        var scale = Math.Min(ActualWidth / sourceWidth, ActualHeight / sourceHeight);
        if (scale <= 0 || double.IsInfinity(scale))
        {
            return;
        }

        var width = sourceWidth * scale;
        var height = sourceHeight * scale;
        var x = (ActualWidth - width) / 2.0;
        var y = (ActualHeight - height) / 2.0;
        var radius = Math.Min(Radius, Math.Min(ActualWidth, ActualHeight) / 2.0);

        drawingContext.PushClip(new RectangleGeometry(new Rect(x, y, width, height), radius, radius));
        drawingContext.DrawImage(source, new Rect(x, y, width, height));
        drawingContext.Pop();
    }
}
