using SciFile.App.Services;

namespace SciFile.App.Presentation;

internal static class PreviewCaptionBuilder
{
    public static string Table(int rows, int columns, PreviewLimits? limits, string? encoding = null)
    {
        var parts = new List<string>();
        if (limits?.FirstSheet == true) parts.Add("首个工作表");
        if (limits is { Rows: true, Columns: true })
        {
            parts.Add($"仅预览前 {rows:N0} 行、前 {columns:N0} 列");
        }
        else if (limits?.Rows == true)
        {
            parts.Add($"仅预览前 {rows:N0} 行 · {columns:N0} 列");
        }
        else if (limits?.Columns == true)
        {
            parts.Add($"{rows:N0} 行 · 仅预览前 {columns:N0} 列");
        }
        else
        {
            parts.Add($"{rows:N0} 行 × {columns:N0} 列");
        }

        if (limits?.Bytes is int bytes) parts.Add($"仅读取前 {FormatBytes(bytes)}");
        if (encoding is not null) parts.Add(encoding);
        return string.Join(" · ", parts);
    }

    public static string Text(PreviewLimits? limits, string? encoding = null, string? context = null)
    {
        string? range = limits switch
        {
            { Bytes: int bytes } => $"仅预览前 {FormatBytes(bytes)}",
            { Characters: int characters } => $"仅预览前 {characters:N0} 个字符",
            _ => null
        };
        return string.Join(" · ", new[] { context, range, encoding }.OfType<string>());
    }

    private static string FormatBytes(int bytes) => bytes switch
    {
        >= 1024 * 1024 when bytes % (1024 * 1024) == 0 => $"{bytes / (1024 * 1024):N0} MB",
        >= 1024 when bytes % 1024 == 0 => $"{bytes / 1024:N0} KB",
        _ => $"{bytes:N0} 字节"
    };
}
