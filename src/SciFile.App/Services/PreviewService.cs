using System.Data;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Windows.Media.Imaging;
using System.Xml;
using System.Xml.Linq;
using SciFile.Core.Domain;
using Windows.Data.Pdf;
using Windows.Storage.Streams;

namespace SciFile.App.Services;

public sealed record PreviewOutcome(
    BitmapSource? Image,
    string? TextPreview,
    string? Message,
    DataView? TablePreview = null,
    PreviewLimits? Limits = null,
    string? TextEncoding = null,
    bool DisplayAtNativeSize = false);

public sealed record PreviewLimits(bool Rows = false, bool Columns = false, int? Bytes = null,
    int? Characters = null, bool FirstSheet = false);

/// <summary>
/// 科研图、SVG 矢量、PDF、CSV/TSV/XLSX 表格与纯文本零句柄占用预览服务：读取后立即关闭原文件流并释放 PdfPage 与内存流。
/// </summary>
public static class PreviewService
{
    public const long MaxPdfPreviewBytes = 50L * 1024 * 1024;
    public const long MaxXlsxPreviewBytes = 20L * 1024 * 1024;
    public const long MaxSvgPreviewBytes = 15L * 1024 * 1024;
    public const int MaxTextPreviewBytes = 64 * 1024;
    public const int MaxTablePreviewRows = 200;
    public const int MaxTablePreviewCols = 40;
    public const int MaxDelimitedPreviewBytes = 2 * 1024 * 1024;

    public static bool SupportsThumbnailRendering(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        string ext = Path.GetExtension(filePath).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tif" or ".tiff" or ".webp" or ".pdf" or ".svg" ||
            PrivateFormatThumbnail.Supports(filePath);
    }

    public static Task<PreviewOutcome> LoadPreviewAsync(
        string filePath,
        int decodePixelWidth = 640,
        CancellationToken cancellationToken = default)
        => Task.Run(() => LoadPreviewCoreAsync(filePath, decodePixelWidth, false, null, cancellationToken), cancellationToken);

    internal static Task<PreviewOutcome> LoadPreviewWithCachedThumbnailAsync(
        string filePath, Func<int, CancellationToken, Task<BitmapSource?>> getThumbnail, CancellationToken cancellationToken)
        => Task.Run(() => LoadPreviewCoreAsync(filePath, 640, false, getThumbnail, cancellationToken), cancellationToken);

    internal static Task<PreviewOutcome> LoadThumbnailAsync(
        string filePath, int decodePixelWidth, CancellationToken cancellationToken)
        => Task.Run(() => LoadPreviewCoreAsync(filePath, decodePixelWidth, true, null, cancellationToken), cancellationToken);

    internal static bool UsesViewportThumbnailQueue(string path) =>
        string.Equals(Path.GetExtension(path), ".svg", StringComparison.OrdinalIgnoreCase) ||
        PrivateFormatThumbnail.Supports(path);

    // Limit complete decodes, including the PDF input buffers before WARP.
    private static readonly SemaphoreSlim Images = new(2);
    private static readonly SemaphoreSlim Vectors = new(1);
    private static readonly SemaphoreSlim Pdfs = new(1);

    private sealed class DecodeSlot(SemaphoreSlim gate) : IDisposable
    {
        public void Dispose() => gate.Release();
    }

    private static async Task<IDisposable?> AcquireAsync(string ext, CancellationToken ct)
    {
        var gate = ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tif" or ".tiff" or ".webp" => Images,
            ".svg" => Vectors,
            _ => null
        };
        if (gate is null) return null;
        await gate.WaitAsync(ct).ConfigureAwait(false);
        return new DecodeSlot(gate);
    }


    private static async Task<PreviewOutcome> LoadPreviewCoreAsync(
        string filePath, int decodePixelWidth, bool thumbnailOnly,
        Func<int, CancellationToken, Task<BitmapSource?>>? getThumbnail, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return new PreviewOutcome(null, null, "找不到文件位置");
        }

        string safePath = PathNormalizer.ToLongPath(filePath);
        if (!File.Exists(safePath))
        {
            return new PreviewOutcome(null, null, "文件不存在或暂时无法访问");
        }

        cancellationToken.ThrowIfCancellationRequested();
        string ext = Path.GetExtension(safePath).ToLowerInvariant();
        using var slot = await AcquireAsync(ext, cancellationToken).ConfigureAwait(false);
        PreviewOutcome? specialized = ext switch
        {
            ".png" or ".jpg" or ".jpeg" or ".bmp" or ".tif" or ".tiff" or ".webp" => LoadImage(safePath, decodePixelWidth),
            ".svg" when thumbnailOnly => SvgPreviewRenderer.Load(safePath, decodePixelWidth, cancellationToken),
            ".svg" => LoadSvgPreview(safePath, cancellationToken),
            ".pdf" => await LoadPdfFirstPageAsync(safePath, decodePixelWidth, cancellationToken).ConfigureAwait(false),
            ".csv" or ".tsv" when !thumbnailOnly => LoadDelimitedTable(safePath, ext == ".tsv" ? '\t' : ',', cancellationToken),
            ".xlsx" when !thumbnailOnly => LoadXlsxTable(safePath),
            _ => null,
        };
        cancellationToken.ThrowIfCancellationRequested();
        if (specialized?.Image is { } nativeImage)
        {
            return specialized with { Image = PreviewBitmap.OnWhite(nativeImage, cancellationToken) };
        }
        if (specialized?.TablePreview is null && PrivateFormatThumbnail.Supports(filePath))
        {
            int size = thumbnailOnly ? decodePixelWidth : ShellThumbnailService.MaxEdge;
            BitmapSource? thumbnail = getThumbnail is null
                ? await PrivateFormatThumbnail.LoadAsync(safePath, size, cancellationToken).ConfigureAwait(false)
                : await getThumbnail(size, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (thumbnail is not null)
            {
                return new PreviewOutcome(PreviewBitmap.OnWhite(thumbnail, cancellationToken), null, null, DisplayAtNativeSize: true);
            }
        }
        if (thumbnailOnly || ext == ".svg" ||
            specialized is { TablePreview: not null } or { TextPreview: not null })
        {
            return specialized ?? new PreviewOutcome(null, null, null);
        }

        PreviewOutcome text = LoadTextHead(safePath, cancellationToken);
        return text.TextPreview is not null || specialized is null ? text : specialized;
    }

    private static PreviewOutcome LoadImage(string safePath, int decodePixelWidth)
    {
        try
        {
            using var fs = new FileStream(safePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return new PreviewOutcome(PreviewBitmap.Decode(fs, decodePixelWidth), null, null);
        }
        catch (Exception ex)
        {
            return new PreviewOutcome(null, null, $"图片预览失败：{Presentation.FailureText.Describe(ex)}");
        }
    }

    private static PreviewOutcome LoadTextHead(string safePath, CancellationToken cancellationToken)
    {
        try
        {
            PreviewTextSample? sample = PreviewTextReader.Read(safePath, MaxTextPreviewBytes, cancellationToken);
            return sample is null
                ? new PreviewOutcome(null, null, "无法直接显示这个文件的内容。请用电脑上的其他程序打开。")
                : new PreviewOutcome(null, sample.Text, null, Limits: new(Bytes: sample.ByteLimit), TextEncoding: sample.Encoding);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new PreviewOutcome(null, null, $"文本读取失败：{Presentation.FailureText.Describe(ex)}");
        }
    }

    public static PreviewOutcome LoadDelimitedTable(string safePath, char delimiter) =>
        LoadDelimitedTable(safePath, delimiter, CancellationToken.None);

    private static PreviewOutcome LoadDelimitedTable(string safePath, char delimiter, CancellationToken cancellationToken)
    {
        try
        {
            PreviewTextSample? sample = PreviewTextReader.Read(safePath, MaxDelimitedPreviewBytes, cancellationToken);
            if (sample is null)
            {
                return new PreviewOutcome(null, null, "无法正确读取表格中的文字。请用表格软件打开。");
            }

            string text = sample.Text;
            if (text.Length == 0)
            {
                return new PreviewOutcome(null, string.Empty, "空表格文件");
            }

            // 只有字段开头的双引号才算引用，Z"/ohm 这类表头不会再吞掉后续列。
            PreviewTableBuildResult built = PreviewTableBuilder.FromDelimitedText(text, delimiter);
            if (built.Table.Columns.Count == 0)
            {
                return new PreviewOutcome(null, string.Empty, "空表格文件");
            }

            var limits = new PreviewLimits(built.TruncatedRows, built.TruncatedColumns, sample.ByteLimit);
            return new PreviewOutcome(null, null, null, built.Table.DefaultView, limits, sample.Encoding);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new PreviewOutcome(null, null, $"表格预览失败：{Presentation.FailureText.Describe(ex)}");
        }
    }

    public static PreviewOutcome LoadXlsxTable(string safePath)
    {
        try
        {
            var info = new FileInfo(safePath);
            if (info.Length > MaxXlsxPreviewBytes)
            {
                return new PreviewOutcome(null, null, "XLSX 超过 20 MB 预览上限");
            }

            byte[] bytes = File.ReadAllBytes(safePath);
            using var ms = new MemoryStream(bytes, writable: false);
            using var zip = new ZipArchive(ms, ZipArchiveMode.Read, leaveOpen: false);

            var sharedStrings = ReadXlsxSharedStrings(zip);
            ZipArchiveEntry? sheetEntry = zip.GetEntry("xl/worksheets/sheet1.xml")
                ?? zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("xl/worksheets/sheet", StringComparison.OrdinalIgnoreCase) &&
                                                   e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
            if (sheetEntry is null)
            {
                return new PreviewOutcome(null, null, "XLSX 中未找到可读取的工作表");
            }

            using Stream sheetStream = sheetEntry.Open();
            XDocument sheetDoc = LoadXmlSafely(sheetStream);
            XNamespace ns = sheetDoc.Root?.Name.Namespace ?? XNamespace.None;

            var parsedRows = new List<List<string>>();
            bool truncatedRows = false;
            bool truncatedColumns = false;

            foreach (XElement rowEl in sheetDoc.Descendants(ns + "row"))
            {
                if (parsedRows.Count >= MaxTablePreviewRows + 1)
                {
                    truncatedRows = true;
                    break;
                }

                var rowCells = new List<string>();
                foreach (XElement cEl in rowEl.Elements(ns + "c"))
                {
                    string? cellRef = cEl.Attribute("r")?.Value;
                    int colIdx = ParseColumnIndex(cellRef) ?? rowCells.Count;
                    if (colIdx >= MaxTablePreviewCols)
                    {
                        truncatedColumns = true;
                        continue;
                    }

                    while (rowCells.Count <= colIdx)
                    {
                        rowCells.Add(string.Empty);
                    }

                    rowCells[colIdx] = ReadXlsxCellText(cEl, ns, sharedStrings);
                }

                parsedRows.Add(rowCells);
            }

            if (parsedRows.Count == 0)
            {
                return new PreviewOutcome(null, null, "工作表为空");
            }

            PreviewTableBuildResult built = PreviewTableBuilder.FromRecords(parsedRows);
            var limits = new PreviewLimits(truncatedRows || built.TruncatedRows, truncatedColumns || built.TruncatedColumns,
                FirstSheet: true);
            return new PreviewOutcome(null, null, null, built.Table.DefaultView, limits);
        }
        catch (Exception ex)
        {
            return new PreviewOutcome(null, null, $"XLSX 预览失败：{Presentation.FailureText.Describe(ex)}");
        }
    }

    public static PreviewOutcome LoadSvgPreview(string safePath) => LoadSvgPreview(safePath, CancellationToken.None);

    private static PreviewOutcome LoadSvgPreview(string safePath, CancellationToken cancellationToken)
    {
        PreviewOutcome rendered = SvgPreviewRenderer.Load(safePath, null, cancellationToken);
        if (rendered.Image is not null) return rendered;

        PreviewOutcome text = LoadTextHead(safePath, cancellationToken);
        return text.TextPreview is not null ? text with { Message = rendered.Message } : rendered;
    }

    private static XDocument LoadXmlSafely(Stream stream)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using XmlReader xr = XmlReader.Create(stream, settings);
        return XDocument.Load(xr);
    }


    private static List<string> ReadXlsxSharedStrings(ZipArchive zip)
    {
        var list = new List<string>();
        ZipArchiveEntry? entry = zip.GetEntry("xl/sharedStrings.xml");
        if (entry is null) return list;

        using Stream s = entry.Open();
        XDocument doc = LoadXmlSafely(s);
        XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;
        foreach (XElement si in doc.Descendants(ns + "si"))
        {
            list.Add(string.Concat(si.Descendants(ns + "t").Select(t => t.Value)));
        }
        return list;
    }

    private static string ReadXlsxCellText(XElement cEl, XNamespace ns, IReadOnlyList<string> sharedStrings)
    {
        string? type = cEl.Attribute("t")?.Value;
        if (type == "inlineStr")
        {
            return string.Concat(cEl.Descendants(ns + "t").Select(t => t.Value));
        }

        string? val = cEl.Element(ns + "v")?.Value;
        if (val is null) return string.Empty;
        if (type == "s" && int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int idx) &&
            idx >= 0 && idx < sharedStrings.Count)
        {
            return sharedStrings[idx];
        }
        if (type == "b") return val == "1" ? "TRUE" : "FALSE";
        return val;
    }

    private static int? ParseColumnIndex(string? cellRef)
    {
        if (string.IsNullOrWhiteSpace(cellRef)) return null;
        int col = 0;
        bool hasLetter = false;
        foreach (char ch in cellRef)
        {
            if (!char.IsLetter(ch)) break;
            hasLetter = true;
            col = col * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
        }
        return hasLetter ? col - 1 : null;
    }

    internal static async Task<PreviewOutcome> LoadPdfFirstPageAsync(string safePath, int decodePixelWidth, CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(safePath);
            if (info.Length > MaxPdfPreviewBytes)
            {
                return new PreviewOutcome(null, null, "PDF 超过 50 MB 预览上限");
            }

            await Pdfs.WaitAsync(cancellationToken).ConfigureAwait(false);
            using var slot = new DecodeSlot(Pdfs);
            byte[] pdfBytes = await File.ReadAllBytesAsync(safePath, cancellationToken).ConfigureAwait(false);

            using var inputStream = new InMemoryRandomAccessStream();
            await inputStream.WriteAsync(pdfBytes.AsBuffer()).AsTask(cancellationToken).ConfigureAwait(false);
            inputStream.Seek(0);

            PdfDocument pdfDoc = await PdfDocument.LoadFromStreamAsync(inputStream).AsTask(cancellationToken).ConfigureAwait(false);
            if (pdfDoc.PageCount == 0)
            {
                return new PreviewOutcome(null, null, "这份 PDF 没有可预览的页面");
            }

            using PdfPage page = pdfDoc.GetPage(0);
            BitmapSource bitmap = await PdfSoftwareRenderer.RenderAsync(page, decodePixelWidth, cancellationToken).ConfigureAwait(false);
            return new PreviewOutcome(bitmap, null, null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            return new PreviewOutcome(null, null, $"PDF 预览失败：{Presentation.FailureText.Describe(ex)}");
        }
    }
}
