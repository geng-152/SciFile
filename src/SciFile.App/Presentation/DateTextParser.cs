using System.Globalization;

namespace SciFile.App.Presentation;

/// <summary>
/// 日期文本解析：行内日期允许键盘直接输入 `2025-12-02`、`2025/12/2`、`2025.12.2`、
/// `20251202` 或 `2025年12月2日`（含全角数字与全角斜杠/短横线），保存时统一成 `yyyy-MM-dd`。
/// 纯函数，供行草稿校验与日历联动共用。
/// </summary>
public static class DateTextParser
{
    private static readonly string[] Formats =
    [
        "yyyy-M-d",
        "yyyy/M/d",
        "yyyy.M.d",
        "yyyyMMdd",
        "yyyy年M月d日",
        "yyyy年M月d",
        "yyyy年M月d号"
    ];

    public static bool TryParse(string? text, out DateTime value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        string normalized = Normalize(text);
        return DateTime.TryParseExact(normalized, Formats, CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    public static string Format(DateTime value) => value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>统一全角数字/斜杠/短横线并去掉空白，便于逐字符输入后再解析。</summary>
    internal static string Normalize(string text)
    {
        var builder = new System.Text.StringBuilder(text.Length);
        foreach (char raw in text)
        {
            char current = raw;
            if (current is >= '０' and <= '９')
            {
                current = (char)('0' + (current - '０'));
            }
            else if (current is '／' or '－' or '—' or '–' or '−')
            {
                current = current == '／' ? '/' : '-';
            }

            if (!char.IsWhiteSpace(current))
            {
                builder.Append(current);
            }
        }

        return builder.ToString();
    }
}
