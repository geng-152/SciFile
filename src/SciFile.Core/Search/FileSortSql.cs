using Microsoft.Data.Sqlite;
using SciFile.Core.Domain;
using System.Text;

namespace SciFile.Core.Search;

/// <summary>浏览与搜索使用同一排序；ID 作为最后一级键，搜索游标锚定排序值和 ID。</summary>
public static class FileSortSql
{
    internal const string ModifiedTimeExpression =
        "CASE WHEN o.kind = 'file' THEN NULLIF(f.mtime_utc, 0) ELSE o.updated_at END";

    private static string Expression(BrowseFilter filter) => filter.Sort switch
    {
        BrowseSort.ModifiedTime => ModifiedTimeExpression,
        BrowseSort.Size => "COALESCE(f.size_bytes, 0)",
        BrowseSort.Extension => "COALESCE(f.ext, '')",
        BrowseSort.CreatedTime => "o.created_at",
        BrowseSort.Kind => "CASE o.kind WHEN 'file' THEN UPPER(LTRIM(f.ext, '.')) WHEN 'sample' THEN '样品' WHEN 'prep' THEN '制备' WHEN 'experiment' THEN '测试' WHEN 'characterization' THEN '表征' WHEN 'project' THEN '项目' ELSE '仪器' END",
        BrowseSort.Status => "CASE WHEN o.kind != 'file' THEN o.kind ELSE COALESCE(f.file_status, '') END",
        BrowseSort.Summary => "o.summary",
        BrowseSort.Path => "COALESCE(f.display_path, e.code, '')",
        BrowseSort.Field when filter.SortFieldId is > 0 => FieldExpression(filter.SortFieldId.Value),
        _ => "COALESCE(f.name_key, e.title_key, '')"
    };

    // The validated integer ID is the only interpolated input. Keep numbers numeric;
    // sorting formatted strings in the current page would put 100 before 20.
    private static string FieldExpression(long fieldId) => $"""
        (SELECT CASE fd.data_type
            WHEN 'number' THEN fv.number_value
            WHEN 'number_with_unit' THEN fv.number_value
            WHEN 'number_range' THEN fv.number_value
            WHEN 'boolean' THEN fv.bool_value
            WHEN 'date' THEN fv.date_value
            WHEN 'datetime' THEN fv.date_value
            WHEN 'single_select' THEN (SELECT label FROM field_choices WHERE id=fv.choice_id)
            WHEN 'multi_select' THEN (SELECT group_concat(label, '; ') FROM
                (SELECT fc.label FROM field_value_choices fvc JOIN field_choices fc ON fc.id=fvc.choice_id
                 WHERE fvc.object_id=o.id AND fvc.field_id={fieldId} ORDER BY fc.id))
            WHEN 'object_ref' THEN (SELECT group_concat(title, '; ') FROM
                (SELECT COALESCE(rf.name, re.title, '') AS title FROM object_field_refs r
                 JOIN objects ro ON ro.id=r.target_object_id
                 LEFT JOIN files rf ON rf.object_id=ro.id LEFT JOIN entities re ON re.object_id=ro.id
                 WHERE r.object_id=o.id AND r.field_id={fieldId} ORDER BY r.sort_order, r.target_object_id))
            ELSE NULLIF(COALESCE(fv.text_value, fv.raw_text, ''), '') END
         FROM field_values fv JOIN field_definitions fd ON fd.id=fv.field_id
         WHERE fv.object_id=o.id AND fv.field_id={fieldId})
        """;

    // Different unit strings form separate groups; no implicit unit conversion.
    private static string UnitGroup(BrowseFilter filter) => filter.Sort == BrowseSort.Field && filter.SortFieldId is > 0
        ? $"COALESCE((SELECT CASE WHEN d.data_type IN ('number_with_unit', 'number_range') THEN v.unit_text ELSE '' END FROM field_values v JOIN field_definitions d ON d.id=v.field_id WHERE v.object_id=o.id AND v.field_id={filter.SortFieldId.Value}), '')"
        : "''";

    public static string OrderBy(BrowseFilter filter)
    {
        string direction = filter.SortDescending ? "DESC" : "ASC";
        string expression = Expression(filter);
        return $"ORDER BY ({expression} IS NULL) ASC, {UnitGroup(filter)} ASC, {expression} {direction}, o.id {direction}";
    }

    public static void AppendAfter(StringBuilder sql, SqliteCommand cmd, BrowseFilter filter, long afterId)
    {
        if (afterId <= 0) return;
        string op = filter.SortDescending ? "<" : ">";
        string expression = Expression(filter);
        string unitGroup = UnitGroup(filter);
        const string anchor = "FROM objects o LEFT JOIN files f ON f.object_id=o.id LEFT JOIN entities e ON e.object_id=o.id WHERE o.id=$sortAnchor";
        // NULL values remain last in either direction, including across search pages.
        sql.Append($" AND (({expression} IS NULL) > (SELECT ({expression} IS NULL) {anchor}) OR (({expression} IS NULL) = (SELECT ({expression} IS NULL) {anchor}) AND ({unitGroup} > (SELECT {unitGroup} {anchor}) OR ({unitGroup} = (SELECT {unitGroup} {anchor}) AND (COALESCE({expression}, ''), o.id) {op} (SELECT COALESCE({expression}, ''), o.id {anchor})))))");
        cmd.Parameters.AddWithValue("$sortAnchor", afterId);
    }
}
