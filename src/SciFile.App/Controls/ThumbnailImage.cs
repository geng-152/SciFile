using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SciFile.App.Controls;

// The thumbnail is already decoded. Materialize just its on-screen pixels once per
// realized card, so translating the card does not resample the source every frame.
public sealed class ThumbnailImage : Image
{
    // Repeated width changes move every card in both panes. For ordinary
    // scrolling let WPF draw directly, without a per-item resampling pass.
    private static readonly DependencyProperty SplitProperty = DependencyProperty.RegisterAttached(
        "Split", typeof(bool), typeof(ThumbnailImage), new FrameworkPropertyMetadata(false,
            FrameworkPropertyMetadataOptions.Inherits, OnSplitChanged));

    internal static void SetSplit(DependencyObject target, bool enabled) => target.SetValue(SplitProperty, enabled);

    private static void OnSplitChanged(DependencyObject target, DependencyPropertyChangedEventArgs args)
    {
        if (target is not ThumbnailImage image) return;
        image._pixels = null;
        image.InvalidateVisual();
    }

    private BitmapSource? _pixels;

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        if (e.Property == SourceProperty) _pixels = null;
        base.OnPropertyChanged(e);
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        _pixels = null;
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (!(bool)GetValue(SplitProperty) || Source is not BitmapSource { IsFrozen: true } source)
        {
            base.OnRender(dc);
            return;
        }
        var dpi = VisualTreeHelper.GetDpi(this);
        int width = (int)Math.Round(RenderSize.Width * dpi.DpiScaleX);
        int height = (int)Math.Round(RenderSize.Height * dpi.DpiScaleY);
        if (width < 1 || height < 1 || width > 512 || height > 512 ||
            width > source.PixelWidth || height > source.PixelHeight)
        {
            base.OnRender(dc);
            return;
        }
        if (_pixels == null || _pixels.PixelWidth != width || _pixels.PixelHeight != height)
        {
            try
            {
                var resized = new TransformedBitmap(source,
                    new ScaleTransform((double)width / source.PixelWidth, (double)height / source.PixelHeight));
                var premultiplied = new FormatConvertedBitmap(resized, PixelFormats.Pbgra32, null, 0);
                _pixels = new CachedBitmap(premultiplied, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
                _pixels.Freeze();
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or NotSupportedException
                or System.Runtime.InteropServices.COMException)
            {
                base.OnRender(dc);
                return;
            }
        }
        dc.DrawImage(_pixels, new Rect(0, 0, width / dpi.DpiScaleX, height / dpi.DpiScaleY));
    }
}
