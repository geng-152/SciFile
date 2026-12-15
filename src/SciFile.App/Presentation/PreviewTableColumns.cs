using System.Data;

namespace SciFile.App.Presentation;

/// <summary>预览列：表头只用于显示，绑定用数据行索引器路径，避免列名中的 / , ' " 破坏属性路径。</summary>
public sealed record PreviewTableColumn(string Header, string BindingPath);

/// <summary>把表格列转换为可直接建立 DataGridTextColumn 的展示规格。</summary>
public static class PreviewTableColumns
{
    public static IReadOnlyList<PreviewTableColumn> Build(DataTable table)
    {
        ArgumentNullException.ThrowIfNull(table);
        var columns = new List<PreviewTableColumn>(table.Columns.Count);
        foreach (DataColumn column in table.Columns)
        {
            string header = string.IsNullOrWhiteSpace(column.Caption) ? column.ColumnName : column.Caption;
            columns.Add(new PreviewTableColumn(header, "[" + column.ColumnName + "]"));
        }

        return columns;
    }
}
