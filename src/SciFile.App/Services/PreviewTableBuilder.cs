using System.Data;
using System.Text;

namespace SciFile.App.Services;

/// <summary>
/// 表格预览产物：列名统一为 c0..cN（安全绑定名），真实表头放在 DataColumn.Caption；
/// 同时报告是否因行/列/字节上限被截断。
/// </summary>
public sealed record PreviewTableBuildResult(
    DataTable Table,
    bool TruncatedRows,
    bool TruncatedColumns);

/// <summary>
/// CSV/TSV/XLSX 共用的只读表格构建器。解析遵循 RFC 4180 的宽容读法：
/// 只有字段开头的双引号才进入引用，字段中间的裸引号按普通字符，
/// 因此 Z"/ohm、Z'/ohm 这类表头不会再吞掉后续分隔符。
/// </summary>
public static class PreviewTableBuilder
{
    public const int MaxRows = PreviewService.MaxTablePreviewRows;
    public const int MaxColumns = PreviewService.MaxTablePreviewCols;
    private const string FallbackHeaderPrefix = "列";

    /// <summary>解析分隔符文本；首条记录为表头，空行跳过，未闭合引用按字面保留。</summary>
    public static PreviewTableBuildResult FromDelimitedText(string text, char delimiter)
    {
        ArgumentNullException.ThrowIfNull(text);
        return FromRecords(ParseDelimitedRecords(text, delimiter));
    }

    /// <summary>由已切分好的记录构建表格；首条记录为表头。</summary>
    public static PreviewTableBuildResult FromRecords(IReadOnlyList<IReadOnlyList<string>> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var table = new DataTable();
        if (records.Count == 0)
        {
            return new PreviewTableBuildResult(table, false, false);
        }

        IReadOnlyList<string> headers = records[0];
        int headerCount = headers.Count == 0 ? 1 : headers.Count;
        int columnCount = Math.Min(headerCount, MaxColumns);
        for (int c = 0; c < columnCount; c++)
        {
            string raw = c < headers.Count && !string.IsNullOrWhiteSpace(headers[c])
                ? headers[c].Trim()
                : FallbackHeaderPrefix + (c + 1);
            DataColumn column = table.Columns.Add("c" + c, typeof(string));
            // 表头只做展示，不参与绑定路径；重复表头允许并存。
            column.Caption = raw;
        }

        bool truncatedRows = records.Count - 1 > MaxRows;
        int rowLimit = Math.Min(records.Count - 1, MaxRows);
        for (int r = 0; r < rowLimit; r++)
        {
            IReadOnlyList<string> record = records[r + 1];
            DataRow row = table.NewRow();
            for (int c = 0; c < columnCount; c++)
            {
                row[c] = c < record.Count ? record[c] : string.Empty;
            }

            table.Rows.Add(row);
        }

        return new PreviewTableBuildResult(table, truncatedRows, headers.Count > MaxColumns);
    }

    /// <summary>RFC 4180 宽容切分：支持 CRLF/LF/CR、引号内分隔符与换行、两个双引号转义。</summary>
    public static List<List<string>> ParseDelimitedRecords(string text, char delimiter)
    {
        ArgumentNullException.ThrowIfNull(text);

        var records = new List<List<string>>();
        var fields = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i += 2;
                        continue;
                    }

                    inQuotes = false;
                    i++;
                    continue;
                }

                field.Append(c);
                i++;
                continue;
            }

            if (c == '"' && field.Length == 0)
            {
                inQuotes = true;
                i++;
                continue;
            }

            if (c == delimiter)
            {
                fields.Add(field.ToString());
                field.Clear();
                i++;
                continue;
            }

            if (c is '\r' or '\n')
            {
                i += c == '\r' && i + 1 < text.Length && text[i + 1] == '\n' ? 2 : 1;
                fields.Add(field.ToString());
                field.Clear();
                AddRecordIfNotBlank(records, fields);
                fields = [];
                continue;
            }

            field.Append(c);
            i++;
        }

        if (field.Length > 0 || fields.Count > 0)
        {
            fields.Add(field.ToString());
            AddRecordIfNotBlank(records, fields);
        }

        return records;
    }

    private static void AddRecordIfNotBlank(List<List<string>> records, List<string> fields)
    {
        if (fields.Count == 1 && fields[0].Length == 0)
        {
            return;
        }

        records.Add(new List<string>(fields));
    }
}
