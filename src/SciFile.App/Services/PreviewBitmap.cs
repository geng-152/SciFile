using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SciFile.App.Services;

internal static class PreviewBitmap
{
    internal static BitmapSource Decode(Stream source, int pixelWidth, int pixelHeight = 0)
    {
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = pixelWidth;
        bitmap.DecodePixelHeight = pixelHeight;
        bitmap.StreamSource = source;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    internal static BitmapSource FitInside(BitmapSource source, int maxEdge)
    {
        int edge = Math.Max(source.PixelWidth, source.PixelHeight);
        if (edge <= maxEdge) return source;

        double scale = (double)maxEdge / edge;
        var resized = new TransformedBitmap(source, new ScaleTransform(scale, scale));
        resized.Freeze();
        return resized;
    }

    internal static BitmapSource OnWhite(BitmapSource source, CancellationToken cancellationToken)
    {
        PixelFormat format = source.Format;
        if (format != PixelFormats.Pbgra32 && format != PixelFormats.Bgra32 &&
            format != PixelFormats.Prgba64 && format != PixelFormats.Rgba64 &&
            format != PixelFormats.Prgba128Float && format != PixelFormats.Rgba128Float &&
            source.Palette?.Colors.Any(color => color.A < 255) != true)
        {
            return source;
        }

        BitmapSource premultiplied = format == PixelFormats.Pbgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        int stride = checked(source.PixelWidth * 4);
        byte[] pixels = new byte[checked(stride * source.PixelHeight)];
        premultiplied.CopyPixels(pixels, stride, 0);
        bool hasTransparency = false;
        for (int row = 0; row < pixels.Length; row += stride)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int pixel = row; pixel < row + stride; pixel += 4)
            {
                int white = 255 - pixels[pixel + 3];
                if (white == 0) continue;

                hasTransparency = true;
                pixels[pixel] = (byte)Math.Min(255, pixels[pixel] + white);
                pixels[pixel + 1] = (byte)Math.Min(255, pixels[pixel + 1] + white);
                pixels[pixel + 2] = (byte)Math.Min(255, pixels[pixel + 2] + white);
                pixels[pixel + 3] = 255;
            }
        }

        if (!hasTransparency) return source;
        var flattened = BitmapSource.Create(
            source.PixelWidth, source.PixelHeight, source.DpiX, source.DpiY, PixelFormats.Bgr32, null, pixels, stride);
        flattened.Freeze();
        return flattened;
    }
}
