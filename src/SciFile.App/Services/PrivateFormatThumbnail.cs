using System.IO;
using System.Windows.Media.Imaging;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using PdfTextDocument = UglyToad.PdfPig.PdfDocument;

namespace SciFile.App.Services;

internal static class PrivateFormatThumbnail
{
    private enum Format { Unsupported, Shell, Office, Illustrator }

    private static Format GetFormat(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".opju" or ".opj" or ".doc" or ".ppt" or ".xls" or
        ".af" or ".afdesign" or ".afphoto" or ".afpub" or ".psd" => Format.Shell,
        ".docx" or ".pptx" or ".xlsx" => Format.Office,
        ".ai" => Format.Illustrator,
        _ => Format.Unsupported,
    };

    internal static bool Supports(string path) => GetFormat(path) != Format.Unsupported;

    internal static async Task<BitmapSource?> LoadAsync(string path, int maxEdge, CancellationToken cancellationToken)
    {
        Format format = GetFormat(path);
        if (format == Format.Unsupported) return null;

        BitmapSource? systemImage = await ShellThumbnailService.LoadAsync(path, maxEdge, cancellationToken).ConfigureAwait(false);
        if (systemImage is not null) return systemImage;
        cancellationToken.ThrowIfCancellationRequested();

        return format switch
        {
            Format.Office => OfficeThumbnailReader.Load(path, maxEdge, cancellationToken),
            Format.Illustrator => await LoadIllustratorFallbackAsync(path, maxEdge, cancellationToken).ConfigureAwait(false),
            _ => null,
        };
    }

    internal static async Task<BitmapSource?> LoadIllustratorFallbackAsync(
        string path, int maxEdge, CancellationToken cancellationToken)
    {
        if (!HasIllustratorArtwork(path, cancellationToken)) return null;

        PreviewOutcome rendered = await PreviewService.LoadPdfFirstPageAsync(path, maxEdge, cancellationToken).ConfigureAwait(false);
        return rendered.Image is { } image ? PreviewBitmap.FitInside(image, maxEdge) : null;
    }

    internal static bool HasIllustratorArtwork(string path, CancellationToken cancellationToken)
    {
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> signature = stackalloc byte[5];
            if (stream.Length > PreviewService.MaxPdfPreviewBytes ||
                stream.ReadAtLeast(signature, signature.Length, false) != signature.Length ||
                !signature.SequenceEqual("%PDF-"u8))
            {
                return false;
            }

            stream.Position = 0;
            using var pdf = PdfTextDocument.Open(stream);
            if (pdf.NumberOfPages == 0) return false;

            // Some AI files contain a valid PDF wrapper whose first page is Adobe's compatibility notice.
            string text = ContentOrderTextExtractor.GetText(pdf.GetPage(1));
            cancellationToken.ThrowIfCancellationRequested();
            string words = string.Concat(text.Where(char.IsLetterOrDigit));
            return !words.Contains("savedwithoutpdfcontent", StringComparison.OrdinalIgnoreCase) &&
                   !words.Contains("createpdfcompatiblefileoptionturnedon", StringComparison.OrdinalIgnoreCase);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            return false;
        }
    }
}
