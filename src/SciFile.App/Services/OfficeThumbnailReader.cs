using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.IO.Compression;
using System.Windows.Media.Imaging;
using System.Xml;

namespace SciFile.App.Services;

internal static class OfficeThumbnailReader
{
    private const int MaxRelationshipsBytes = 256 * 1024;
    private const int MaxThumbnailBytes = 8 * 1024 * 1024;
    private const string RelationshipNamespace = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string ThumbnailRelationship = RelationshipNamespace + "/metadata/thumbnail";

    internal static BitmapSource? Load(string path, int maxEdge, CancellationToken cancellationToken)
    {
        try
        {
            using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var package = new ZipArchive(source, ZipArchiveMode.Read);
            if (package.GetEntry("_rels/.rels") is not { Length: > 0 and <= MaxRelationshipsBytes } relationships)
            {
                return null;
            }

            string? name = FindThumbnail(relationships, cancellationToken);
            if (name is null || package.GetEntry(name) is not { Length: > 0 and <= MaxThumbnailBytes } imagePart)
            {
                return null;
            }

            byte[] bytes = new byte[(int)imagePart.Length];
            using (Stream part = imagePart.Open()) part.ReadExactly(bytes);
            cancellationToken.ThrowIfCancellationRequested();
            using var image = new MemoryStream(bytes, writable: false);
            return Path.GetExtension(name).ToLowerInvariant() is ".emf" or ".wmf"
                ? DecodeMetafile(image, maxEdge)
                : DecodeRaster(image, maxEdge);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? FindThumbnail(ZipArchiveEntry relationships, CancellationToken cancellationToken)
    {
        using Stream source = relationships.Open();
        using var reader = XmlReader.Create(source, new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxRelationshipsBytes,
        });
        if (reader.MoveToContent() != XmlNodeType.Element ||
            reader.LocalName != "Relationships" || reader.NamespaceURI != RelationshipNamespace)
        {
            return null;
        }

        while (reader.Read())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (reader.NodeType != XmlNodeType.Element || reader.Depth != 1 ||
                reader.LocalName != "Relationship" || reader.NamespaceURI != RelationshipNamespace ||
                reader.GetAttribute("Type") != ThumbnailRelationship ||
                string.Equals(reader.GetAttribute("TargetMode"), "External", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string target = Uri.UnescapeDataString(reader.GetAttribute("Target") ?? string.Empty);
            if (target.Length == 0 || target.StartsWith("//", StringComparison.Ordinal) ||
                target.IndexOfAny(['\\', ':', '?', '#', '\0']) >= 0)
            {
                continue;
            }

            string name = target.TrimStart('/');
            if (name.Split('/').All(segment => segment is not ("" or "." or ".."))) return name;
        }

        return null;
    }

    private static BitmapSource? DecodeRaster(MemoryStream stream, int maxEdge)
    {
        var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
        BitmapFrame first = decoder.Frames[0];
        int width = first.PixelWidth;
        int height = first.PixelHeight;
        if (width <= 0 || height <= 0) return null;

        stream.Position = 0;
        return width >= height
            ? PreviewBitmap.Decode(stream, Math.Min(width, maxEdge))
            : PreviewBitmap.Decode(stream, 0, Math.Min(height, maxEdge));
    }

    private static BitmapSource? DecodeMetafile(MemoryStream stream, int maxEdge)
    {
        using var metafile = new Metafile(stream);
        if (metafile.Width <= 0 || metafile.Height <= 0) return null;

        double scale = Math.Min(1, (double)maxEdge / Math.Max(metafile.Width, metafile.Height));
        int width = Math.Max(1, (int)Math.Round(metafile.Width * scale));
        int height = Math.Max(1, (int)Math.Round(metafile.Height * scale));
        using var raster = new System.Drawing.Bitmap(width, height, PixelFormat.Format32bppPArgb);
        using (var graphics = System.Drawing.Graphics.FromImage(raster))
        {
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.DrawImage(metafile, 0, 0, width, height);
        }
        using var png = new MemoryStream();
        raster.Save(png, ImageFormat.Png);
        png.Position = 0;
        return PreviewBitmap.Decode(png, 0);
    }
}
