using System.IO;
using System.Text;

namespace SciFile.App.Services;

internal sealed record PreviewTextSample(string Text, string Encoding, int? ByteLimit);

internal static class PreviewTextReader
{
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly UnicodeEncoding Utf16Le = new(false, true, true);
    private static readonly UnicodeEncoding Utf16Be = new(true, true, true);
    private static readonly UTF32Encoding Utf32Le = new(false, true, true);
    private static readonly UTF32Encoding Utf32Be = new(true, true, true);
    private static readonly Encoding Gb18030 = CodePagesEncodingProvider.Instance.GetEncoding(
        54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback)!;

    internal static PreviewTextSample? Read(string path, int byteLimit, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] buffer;
        int read;
        int? truncatedAt;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            buffer = new byte[(int)Math.Min(byteLimit, stream.Length)];
            read = stream.ReadAtLeast(buffer, buffer.Length, false);
            truncatedAt = stream.Length > read ? read : null;
        }
        cancellationToken.ThrowIfCancellationRequested();
        ReadOnlySpan<byte> prefix = buffer.AsSpan(0, read);
        if (HasBinaryHeader(prefix)) return null;

        // UTF-32 LE shares the first two bytes of the UTF-16 LE preamble.
        if (prefix.StartsWith(Utf32Le.Preamble)) return ReadBom(Utf32Le, "UTF-32 LE");
        if (prefix.StartsWith(Utf32Be.Preamble)) return ReadBom(Utf32Be, "UTF-32 BE");
        if (prefix.StartsWith(Utf16Le.Preamble)) return ReadBom(Utf16Le, "UTF-16 LE");
        if (prefix.StartsWith(Utf16Be.Preamble)) return ReadBom(Utf16Be, "UTF-16 BE");
        if (prefix.StartsWith("\uFEFF"u8)) return Decode(prefix[3..], Utf8, "UTF-8", truncatedAt);

        return Decode(prefix, Utf8, "UTF-8", truncatedAt) ?? Decode(prefix, Gb18030, "GBK/GB18030", truncatedAt);

        PreviewTextSample? ReadBom(Encoding encoding, string name) =>
            Decode(buffer.AsSpan(encoding.Preamble.Length, read - encoding.Preamble.Length), encoding, name, truncatedAt);
    }

    private static PreviewTextSample? Decode(ReadOnlySpan<byte> bytes, Encoding encoding, string name, int? truncatedAt)
    {
        try
        {
            string text;
            if (truncatedAt is null)
            {
                text = encoding.GetString(bytes);
            }
            else
            {
                // Leave a partial character at the byte boundary in the decoder instead of displaying a replacement.
                var chars = new char[encoding.GetMaxCharCount(bytes.Length)];
                encoding.GetDecoder().Convert(bytes, chars, flush: false, out _, out int written, out _);
                text = new string(chars, 0, written);
            }

            foreach (char character in text)
            {
                if (char.IsControl(character) && character is not ('\t' or '\r' or '\n' or '\f')) return null;
            }

            return new PreviewTextSample(text, name, truncatedAt);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }

    private static bool HasBinaryHeader(ReadOnlySpan<byte> data) =>
        data.StartsWith("%PDF-"u8) || data.StartsWith("GIF87a"u8) || data.StartsWith("GIF89a"u8) ||
        data.StartsWith(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) ||
        data.StartsWith(new byte[] { 0xFF, 0xD8, 0xFF }) || data.StartsWith(new byte[] { 0x1F, 0x8B, 0x08 }) ||
        data.StartsWith("PK\u0003\u0004"u8) || data.StartsWith("PK\u0005\u0006"u8) ||
        data.StartsWith("SQLite format 3\0"u8) ||
        data.Length >= 12 && data.StartsWith("RIFF"u8) && data[8..].StartsWith("WEBP"u8);
}
