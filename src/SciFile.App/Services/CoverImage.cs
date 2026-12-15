using System.IO;
using System.Windows.Media.Imaging;

namespace SciFile.App.Services;

internal static class CoverImage
{
    internal static void Validate(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var image = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
        if (image.Frames.Count == 0 || image.Frames[0].PixelWidth < 1 || image.Frames[0].PixelHeight < 1)
            throw new InvalidDataException("无法读取这张图片。");
    }
}
