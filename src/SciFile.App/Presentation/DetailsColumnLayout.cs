namespace SciFile.App.Presentation;

internal enum DetailsColumnKind { Name, Type, Size, Status, Summary, Created, Modified, Field }

internal readonly record struct DetailsColumn(DetailsColumnKind Kind, double? UserWidth = null);

/// <summary>仅计算本次显示的列宽。0 表示暂时收起，原始偏好由窗口单独保留。</summary>
internal static class DetailsColumnLayout
{
    public const double Indent = 12;
    private static readonly DetailsColumnKind[] HideOrder =
    [
        DetailsColumnKind.Summary, DetailsColumnKind.Modified, DetailsColumnKind.Status,
        DetailsColumnKind.Created, DetailsColumnKind.Field, DetailsColumnKind.Size
    ];

    // 改名后仍读写原来的列宽设置，用户自定义属性列另按编号保存。
    public static string PreferenceKey(string header) => header switch
    {
        "笔记" => "简介", "添加时间" => "入库时间", _ => header
    };

    // 旧窗口连同无标题的收藏列一起保存了所有默认宽度，不要把它们当成手动调整。
    public static double? RestoreWidth(string key, double width, bool savedDefaults)
    {
        if (key.Length == 0 || !double.IsFinite(width) || width <= 0) return null;
        if (savedDefaults && (key, width) is ("名称", 200) or ("简介", 180) or ("大小 / 代号", 90))
            return null;
        return Math.Clamp(width, 40, 2000);
    }

    public static double[] Resolve(IReadOnlyList<DetailsColumn> columns, double available,
        double nameMinimum, bool compact)
    {
        var widths = new double[columns.Count];
        int name = -1, summary = -1;
        for (int i = 0; i < columns.Count; i++)
        {
            var (kind, preferred) = columns[i];
            if (kind == DetailsColumnKind.Name) name = i;
            if (kind == DetailsColumnKind.Summary) summary = i;
            double standard = kind switch
            {
                DetailsColumnKind.Name => 220,
                DetailsColumnKind.Type => 72,
                DetailsColumnKind.Size => 96,
                DetailsColumnKind.Status => 110,
                DetailsColumnKind.Summary => 150,
                DetailsColumnKind.Created or DetailsColumnKind.Modified => 155,
                _ => 120
            };
            widths[i] = compact ? standard : preferred ?? standard;
        }

        widths[name] = Math.Max(widths[name], nameMinimum);
        double spare = Math.Floor(available) - widths.Sum();
        foreach (var kind in HideOrder)
        {
            // 同类属性从右往左收起，能放下的仍可直接编辑。
            for (int i = columns.Count - 1; i >= 0 && (compact || spare < 0); i--)
            {
                if (columns[i].Kind != kind) continue;
                spare += widths[i];
                widths[i] = 0;
            }
        }

        bool autoName = compact || columns[name].UserWidth is null;
        bool autoSummary = summary >= 0 && widths[summary] > 0 && columns[summary].UserWidth is null;
        if (autoName && autoSummary)
        {
            double extra = Math.Floor(spare * 0.6);
            widths[name] += extra;
            widths[summary] += spare - extra;
        }
        else if (autoName || spare < 0)
            widths[name] = Math.Max(nameMinimum, widths[name] + spare);
        else if (autoSummary)
            widths[summary] += spare;

        return widths;
    }
}
