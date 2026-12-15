using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SciFile.Core.Data;
using SciFile.Core.Domain;
using SciFile.Core.Search;

namespace SciFile.Core.Services;

/// <summary>
/// 开放数据导出服务：完整 JSON 快照（含字段定义、选项、属性值、模板、标签、批注、封面引用与双向链接）与选定/筛选记录 CSV（UTF-8 with BOM）。
/// </summary>
public sealed class ExportService
{
    private readonly SqliteConnectionFactory _connectionFactory;

    private sealed record ExportFieldDef(
        long Id,
        string Guid,
        string Name,
        string DataType,
        string? FormatConfigJson,
        bool IsDisabled,
        int SortOrder);

    private sealed record ExportChoiceDef(
        long Id,
        string Guid,
        long FieldId,
        string Label,
        int SortOrder,
        bool IsDisabled);

    private sealed record ExportFieldVal(
        long ObjectId,
        long FieldId,
        string? TextValue,
        string? RawText,
        double? NumberValue,
        string? UnitText,
        bool? BoolValue,
        string? DateValue,
        long? ChoiceId,
        double? NumberMaxValue);

    public ExportService(SqliteConnectionFactory connectionFactory)
    {
        _connectionFactory = connectionFactory;
    }

    public async Task ExportJsonSnapshotAsync(string outputPath, CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        int schemaVersion = await ReadSchemaVersionAsync(conn, cancellationToken).ConfigureAwait(false);
        List<ExportFieldDef> fieldDefs = await LoadFieldDefinitionsAsync(conn, cancellationToken).ConfigureAwait(false);
        Dictionary<long, ExportFieldDef> fieldDefById = fieldDefs.ToDictionary(f => f.Id);
        List<ExportChoiceDef> choices = await LoadFieldChoicesAsync(conn, cancellationToken).ConfigureAwait(false);
        Dictionary<long, ExportChoiceDef> choiceById = choices.ToDictionary(c => c.Id);
        ILookup<long, ExportChoiceDef> choicesByField = choices.ToLookup(c => c.FieldId);

        Dictionary<long, (string Guid, long? ParentId, string Name, string ColorHex, long CreatedAt)> tagsById =
            await LoadTagsAsync(conn, cancellationToken).ConfigureAwait(false);
        Dictionary<long, List<long>> tagIdsByObject = await LoadObjectTagIdsAsync(conn, cancellationToken).ConfigureAwait(false);
        Dictionary<long, List<object>> commentsByObject = await LoadCommentsByObjectAsync(conn, cancellationToken).ConfigureAwait(false);
        Dictionary<long, string> coverGuidByObject = await LoadObjectCoverGuidsAsync(conn, cancellationToken).ConfigureAwait(false);
        Dictionary<long, List<ExportFieldVal>> fieldValuesByObject = await LoadFieldValuesAsync(conn, null, cancellationToken).ConfigureAwait(false);
        Dictionary<(long ObjectId, long FieldId), List<long>> multiChoiceIds = await LoadMultiChoicesAsync(conn, null, cancellationToken).ConfigureAwait(false);
        Dictionary<(long ObjectId, long FieldId), List<(string TargetGuid, string TargetName)>> objectRefsMap =
            await LoadObjectRefsAsync(conn, null, cancellationToken).ConfigureAwait(false);

        var scanRoots = await LoadScanRootsAsync(conn, cancellationToken).ConfigureAwait(false);
        var ignoreRules = await LoadIgnoreRulesAsync(conn, cancellationToken).ConfigureAwait(false);
        var templates = await LoadTemplatesAsync(conn, fieldDefById, cancellationToken).ConfigureAwait(false);
        var coverAssets = await LoadCoverAssetsAsync(conn, cancellationToken).ConfigureAwait(false);
        var derivations = await LoadDerivationsAsync(conn, cancellationToken).ConfigureAwait(false);
        var collections = await LoadCollectionsAsync(conn, cancellationToken).ConfigureAwait(false);

        object[] BuildObjectFieldValues(long objId)
        {
            if (!fieldValuesByObject.TryGetValue(objId, out var vals))
            {
                return Array.Empty<object>();
            }

            return vals.Where(v => fieldDefById.ContainsKey(v.FieldId)).Select(v =>
            {
                ExportFieldDef def = fieldDefById[v.FieldId];
                ExportChoiceDef? singleChoice = v.ChoiceId is long cid && choiceById.TryGetValue(cid, out var c) ? c : null;
                var multiIds = multiChoiceIds.TryGetValue((objId, v.FieldId), out var mids) ? mids : new List<long>();
                var multiList = multiIds.Where(choiceById.ContainsKey).Select(id => choiceById[id]).ToArray();
                var refList = objectRefsMap.TryGetValue((objId, v.FieldId), out var refs)
                    ? refs
                    : new List<(string TargetGuid, string TargetName)>();
                return new
                {
                    field_guid = def.Guid,
                    field_name = def.Name,
                    data_type = def.DataType,
                    text_value = v.TextValue,
                    raw_text = v.RawText,
                    number_value = v.NumberValue,
                    unit_text = v.UnitText,
                    bool_value = v.BoolValue,
                    date_value = v.DateValue,
                    choice_guid = singleChoice?.Guid,
                    choice_label = singleChoice?.Label,
                    multi_choice_guids = multiList.Select(x => x.Guid).ToArray(),
                    multi_choice_labels = multiList.Select(x => x.Label).ToArray(),
                    object_ref_guids = refList.Select(x => x.TargetGuid).ToArray(),
                    object_ref_names = refList.Select(x => x.TargetName).ToArray()
                };
            }).ToArray<object>();
        }

        var files = new List<object>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT o.id, o.guid, o.kind, o.record_status, o.summary, o.created_at, o.updated_at,
                       f.display_path, f.name, COALESCE(f.ext, ''), COALESCE(f.size_bytes, 0),
                       f.mtime_utc, f.mtime_utc_ticks, f.file_status, f.revision
                FROM objects o
                INNER JOIN files f ON f.object_id = o.id
                ORDER BY o.id ASC;
                """;
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long objId = reader.GetInt64(0);
                var objTagGuids = tagIdsByObject.TryGetValue(objId, out var tids)
                    ? tids.Where(tagsById.ContainsKey).Select(tid => tagsById[tid].Guid).ToArray()
                    : Array.Empty<string>();
                var objComments = commentsByObject.TryGetValue(objId, out var cmts)
                    ? cmts.ToArray()
                    : Array.Empty<object>();

                files.Add(new
                {
                    guid = reader.GetString(1),
                    kind = reader.GetString(2),
                    record_status = reader.GetString(3),
                    summary = reader.GetString(4),
                    created_at = reader.GetInt64(5),
                    updated_at = reader.GetInt64(6),
                    display_path = reader.GetString(7),
                    name = reader.GetString(8),
                    ext = reader.GetString(9),
                    size_bytes = reader.GetInt64(10),
                    mtime_utc = reader.IsDBNull(11) ? (long?)null : reader.GetInt64(11),
                    mtime_utc_ticks = reader.IsDBNull(12) ? (long?)null : reader.GetInt64(12),
                    file_status = reader.GetString(13),
                    revision = reader.GetInt64(14),
                    cover_guid = coverGuidByObject.TryGetValue(objId, out string? cguid) ? cguid : null,
                    tag_guids = objTagGuids,
                    comments = objComments,
                    field_values = BuildObjectFieldValues(objId)
                });
            }
        }

        var entities = new List<object>();
        await using (var entCmd = conn.CreateCommand())
        {
            entCmd.CommandText = """
                SELECT o.id, o.guid, o.kind, o.record_status, e.title, e.code, o.summary, o.created_at, o.updated_at
                FROM objects o
                INNER JOIN entities e ON e.object_id = o.id
                WHERE o.kind != 'file'
                ORDER BY o.id ASC;
                """;
            await using var reader = await entCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                long objId = reader.GetInt64(0);
                var objTagGuids = tagIdsByObject.TryGetValue(objId, out var tids)
                    ? tids.Where(tagsById.ContainsKey).Select(tid => tagsById[tid].Guid).ToArray()
                    : Array.Empty<string>();
                var objComments = commentsByObject.TryGetValue(objId, out var cmts)
                    ? cmts.ToArray()
                    : Array.Empty<object>();

                entities.Add(new
                {
                    guid = reader.GetString(1),
                    kind = reader.GetString(2),
                    record_status = reader.GetString(3),
                    title = reader.GetString(4),
                    code = reader.GetString(5),
                    summary = reader.GetString(6),
                    created_at = reader.GetInt64(7),
                    updated_at = reader.GetInt64(8),
                    cover_guid = coverGuidByObject.TryGetValue(objId, out string? cguid) ? cguid : null,
                    tag_guids = objTagGuids,
                    comments = objComments,
                    field_values = BuildObjectFieldValues(objId)
                });
            }
        }

        var links = new List<object>();
        await using (var linkCmd = conn.CreateCommand())
        {
            linkCmd.CommandText = """
                SELECT fl.guid, oa.guid, ob.guid, fl.a_reviewed_b_revision, fl.b_reviewed_a_revision, fl.note, fl.created_at
                FROM file_links fl
                INNER JOIN objects oa ON oa.id = fl.object_a_id
                INNER JOIN objects ob ON ob.id = fl.object_b_id
                ORDER BY fl.id ASC;
                """;
            await using var reader = await linkCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                links.Add(new
                {
                    guid = reader.GetString(0),
                    endpoint_a_guid = reader.GetString(1),
                    endpoint_b_guid = reader.GetString(2),
                    a_reviewed_b_revision = reader.GetInt64(3),
                    b_reviewed_a_revision = reader.GetInt64(4),
                    note = reader.GetString(5),
                    created_at = reader.GetInt64(6)
                });
            }
        }

        var snapshot = new
        {
            schema_version = schemaVersion,
            exported_at_utc = DateTimeOffset.UtcNow.ToString("O"),
            scan_roots = scanRoots,
            ignore_rules = ignoreRules,
            field_definitions = fieldDefs.Select(def => new
            {
                guid = def.Guid,
                name = def.Name,
                data_type = def.DataType,
                format_config_json = def.FormatConfigJson,
                is_disabled = def.IsDisabled,
                sort_order = def.SortOrder,
                choices = choicesByField[def.Id].Select(c => new
                {
                    guid = c.Guid,
                    label = c.Label,
                    sort_order = c.SortOrder,
                    is_disabled = c.IsDisabled
                }).ToArray()
            }).ToArray(),
            templates,
            tags = tagsById.Values.Select(t => new
            {
                guid = t.Guid,
                parent_guid = t.ParentId is long pid && tagsById.TryGetValue(pid, out var parentTag) ? parentTag.Guid : null,
                name = t.Name,
                color_hex = t.ColorHex,
                created_at = t.CreatedAt
            }).ToArray(),
            cover_assets = coverAssets,
            files,
            entities,
            file_links = links,
            derivations,
            collections
        };

        EnsureParentDirectory(outputPath);
        await File.WriteAllTextAsync(
            outputPath,
            JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task ExportCsvAsync(
        string outputPath,
        IReadOnlyList<long>? objectIds = null,
        BrowseFilter? filter = null,
        CancellationToken cancellationToken = default)
    {
        await using var conn = await _connectionFactory.CreateOpenConnectionAsync(cancellationToken).ConfigureAwait(false);

        var rows = new List<(long ObjectId, string Guid, string Name, string Ext, string FileStatus, string RecordStatus, long Revision, long SizeBytes, string DisplayPath, string Summary)>();
        await using (var cmd = conn.CreateCommand())
        {
            var sql = new StringBuilder("""
                SELECT o.id, o.guid, COALESCE(f.name, e.title, ''), COALESCE(f.ext, ''),
                       COALESCE(f.file_status, o.kind), o.record_status,
                       COALESCE(f.revision, 1), COALESCE(f.size_bytes, 0),
                       COALESCE(f.display_path, e.code, ''), o.summary
                FROM objects o
                LEFT JOIN files f ON f.object_id = o.id
                LEFT JOIN entities e ON e.object_id = o.id
                WHERE (o.kind != 'file' OR f.object_id IS NOT NULL)
                """);

            if (objectIds is { Count: > 0 })
            {
                sql.Append(" AND o.id IN (SELECT value FROM json_each($ids))");
                cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(objectIds.Distinct().ToArray()));
            }
            else if (filter is not null)
            {
                sql.Append(" AND (o.kind != 'file' OR f.file_status != 'detached')");
                FileQueryFilterBuilder.AppendWhereClauses(sql, cmd, filter);
            }

            sql.Append(" ORDER BY o.id ASC;");
            cmd.CommandText = sql.ToString();

            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows.Add((
                    reader.GetInt64(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetInt64(6),
                    reader.GetInt64(7),
                    reader.GetString(8),
                    reader.GetString(9)));
            }
        }

        IReadOnlyList<long>? targetIds = rows.Select(r => r.ObjectId).ToArray();
        List<ExportFieldDef> allFields = await LoadFieldDefinitionsAsync(conn, cancellationToken).ConfigureAwait(false);
        Dictionary<long, List<ExportFieldVal>> fieldValuesByObj = await LoadFieldValuesAsync(conn, targetIds, cancellationToken).ConfigureAwait(false);
        HashSet<long> usedFieldIds = fieldValuesByObj.Values.SelectMany(v => v).Select(v => v.FieldId).ToHashSet();
        List<ExportFieldDef> columns = allFields.Where(f => !f.IsDisabled || usedFieldIds.Contains(f.Id)).ToList();

        List<ExportChoiceDef> choices = await LoadFieldChoicesAsync(conn, cancellationToken).ConfigureAwait(false);
        Dictionary<long, ExportChoiceDef> choiceById = choices.ToDictionary(c => c.Id);
        Dictionary<(long ObjectId, long FieldId), List<long>> multiChoices = await LoadMultiChoicesAsync(conn, targetIds, cancellationToken).ConfigureAwait(false);
        Dictionary<(long ObjectId, long FieldId), List<(string TargetGuid, string TargetName)>> objectRefs =
            await LoadObjectRefsAsync(conn, targetIds, cancellationToken).ConfigureAwait(false);
        Dictionary<long, (string Guid, long? ParentId, string Name, string ColorHex, long CreatedAt)> tagsById =
            await LoadTagsAsync(conn, cancellationToken).ConfigureAwait(false);
        Dictionary<long, List<long>> tagIdsByObj = await LoadObjectTagIdsAsync(conn, cancellationToken).ConfigureAwait(false);

        var sb = new StringBuilder();
        sb.Append("guid,name,ext,file_status,record_status,revision,size_bytes,display_path,summary,tags");
        var duplicateNames = columns.GroupBy(c => c.Name, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();
        foreach (ExportFieldDef col in columns)
        {
            string header = duplicateNames.Contains(col.Name) ? $"{col.Name} (#{col.Id})" : col.Name;
            sb.Append(',').Append(EscapeCsv(header));
        }
        sb.AppendLine();

        foreach (var row in rows)
        {
            sb.Append(EscapeCsv(row.Guid)).Append(',');
            sb.Append(EscapeCsv(row.Name)).Append(',');
            sb.Append(EscapeCsv(row.Ext)).Append(',');
            sb.Append(EscapeCsv(row.FileStatus)).Append(',');
            sb.Append(EscapeCsv(row.RecordStatus)).Append(',');
            sb.Append(row.Revision).Append(',');
            sb.Append(row.SizeBytes).Append(',');
            sb.Append(EscapeCsv(row.DisplayPath)).Append(',');
            sb.Append(EscapeCsv(row.Summary)).Append(',');

            string tagsText = tagIdsByObj.TryGetValue(row.ObjectId, out var objTagIds)
                ? string.Join("; ", objTagIds.Where(tagsById.ContainsKey).Select(tid => tagsById[tid].Name))
                : string.Empty;
            sb.Append(EscapeCsv(tagsText));

            Dictionary<long, ExportFieldVal> valMap = fieldValuesByObj.TryGetValue(row.ObjectId, out var vals)
                ? vals.ToDictionary(v => v.FieldId)
                : new Dictionary<long, ExportFieldVal>();

            foreach (ExportFieldDef col in columns)
            {
                string formatted = string.Empty;
                if (valMap.TryGetValue(col.Id, out ExportFieldVal? val))
                {
                    formatted = FormatCsvFieldValue(col.DataType, val, choiceById, multiChoices, objectRefs);
                }
                sb.Append(',').Append(EscapeCsv(formatted));
            }
            sb.AppendLine();
        }

        EnsureParentDirectory(outputPath);
        await File.WriteAllTextAsync(
            outputPath,
            sb.ToString(),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: true),
            cancellationToken).ConfigureAwait(false);
    }

    private static string FormatCsvFieldValue(
        string dataType,
        ExportFieldVal val,
        IReadOnlyDictionary<long, ExportChoiceDef> choiceById,
        IReadOnlyDictionary<(long ObjectId, long FieldId), List<long>> multiChoices,
        IReadOnlyDictionary<(long ObjectId, long FieldId), List<(string TargetGuid, string TargetName)>> objectRefs)
    {
        return dataType switch
        {
            "single_select" => val.ChoiceId is long cid && choiceById.TryGetValue(cid, out var c) ? c.Label : string.Empty,
            "multi_select" => multiChoices.TryGetValue((val.ObjectId, val.FieldId), out var cids)
                ? string.Join("; ", cids.Where(choiceById.ContainsKey).Select(id => choiceById[id].Label))
                : string.Empty,
            "object_ref" => objectRefs.TryGetValue((val.ObjectId, val.FieldId), out var refs)
                ? string.Join("; ", refs.Select(r => r.TargetName))
                : string.Empty,
            "boolean" => val.BoolValue switch
            {
                true => "是",
                false => "否",
                _ => val.TextValue ?? string.Empty
            },
            "number_with_unit" => FormatNumberWithUnit(val),
            "number_range" => MetadataService.FormatNumberRangeDisplay(val.NumberValue, val.NumberMaxValue, val.UnitText, val.RawText),
            "number" => val.RawText ?? (val.NumberValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty),
            "date" or "datetime" => val.DateValue ?? val.TextValue ?? string.Empty,
            _ => val.TextValue ?? val.RawText ?? string.Empty
        };
    }

    private static string FormatNumberWithUnit(ExportFieldVal val)
    {
        string num = val.RawText ?? (val.NumberValue?.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
        string unit = val.UnitText?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(num) && string.IsNullOrEmpty(unit))
        {
            return string.Empty;
        }
        return string.IsNullOrEmpty(unit) ? num : $"{num} {unit}".Trim();
    }

    private static async Task<int> ReadSchemaVersionAsync(SqliteConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT value FROM app_meta WHERE key = 'schema_version';";
        object? raw = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return int.TryParse(raw?.ToString(), out int v) ? v : 1;
    }

    private static async Task<List<ExportFieldDef>> LoadFieldDefinitionsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var list = new List<ExportFieldDef>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, guid, name, data_type, format_config_json, is_disabled, sort_order
            FROM field_definitions
            ORDER BY sort_order ASC, id ASC;
            """;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new ExportFieldDef(
                r.GetInt64(0),
                r.GetString(1),
                r.GetString(2),
                r.GetString(3),
                r.IsDBNull(4) ? null : r.GetString(4),
                r.GetInt64(5) == 1,
                r.GetInt32(6)));
        }
        return list;
    }

    private static async Task<List<ExportChoiceDef>> LoadFieldChoicesAsync(SqliteConnection conn, CancellationToken ct)
    {
        var list = new List<ExportChoiceDef>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT id, guid, field_id, label, sort_order, is_disabled
            FROM field_choices
            ORDER BY sort_order ASC, id ASC;
            """;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new ExportChoiceDef(
                r.GetInt64(0),
                r.GetString(1),
                r.GetInt64(2),
                r.GetString(3),
                r.GetInt32(4),
                r.GetInt64(5) == 1));
        }
        return list;
    }

    private static async Task<Dictionary<long, (string Guid, long? ParentId, string Name, string ColorHex, long CreatedAt)>> LoadTagsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var dict = new Dictionary<long, (string, long?, string, string, long)>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, guid, parent_id, name, color_hex, created_at FROM tags ORDER BY id ASC;";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            dict[r.GetInt64(0)] = (
                r.GetString(1),
                r.IsDBNull(2) ? null : r.GetInt64(2),
                r.GetString(3),
                r.GetString(4),
                r.GetInt64(5));
        }
        return dict;
    }

    private static async Task<Dictionary<(long ObjectId, long FieldId), List<(string TargetGuid, string TargetName)>>> LoadObjectRefsAsync(
        SqliteConnection conn,
        IReadOnlyList<long>? objectIds,
        CancellationToken ct)
    {
        var dict = new Dictionary<(long, long), List<(string, string)>>();
        if (objectIds is { Count: 0 })
        {
            return dict;
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = objectIds is null
            ? """
              SELECT ofr.object_id, ofr.field_id, o.guid, COALESCE(f.name, e.title, '#' || CAST(o.id AS TEXT))
              FROM object_field_refs ofr
              INNER JOIN objects o ON o.id = ofr.target_object_id
              LEFT JOIN files f ON f.object_id = o.id
              LEFT JOIN entities e ON e.object_id = o.id
              ORDER BY ofr.object_id ASC, ofr.field_id ASC, ofr.sort_order ASC, ofr.target_object_id ASC;
              """
            : """
              SELECT ofr.object_id, ofr.field_id, o.guid, COALESCE(f.name, e.title, '#' || CAST(o.id AS TEXT))
              FROM object_field_refs ofr
              INNER JOIN objects o ON o.id = ofr.target_object_id
              LEFT JOIN files f ON f.object_id = o.id
              LEFT JOIN entities e ON e.object_id = o.id
              WHERE ofr.object_id IN (SELECT value FROM json_each($ids))
              ORDER BY ofr.object_id ASC, ofr.field_id ASC, ofr.sort_order ASC, ofr.target_object_id ASC;
              """;
        if (objectIds is not null)
        {
            cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(objectIds));
        }

        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = (r.GetInt64(0), r.GetInt64(1));
            if (!dict.TryGetValue(key, out var list))
            {
                list = new List<(string, string)>();
                dict[key] = list;
            }
            list.Add((r.GetString(2), r.GetString(3)));
        }
        return dict;
    }

    private static async Task<List<object>> LoadDerivationsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var list = new List<object>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT d.guid, s.guid, t.guid, d.reviewed_source_revision, d.created_at, d.updated_at
            FROM object_derivations d
            INNER JOIN objects s ON s.id = d.source_object_id
            INNER JOIN objects t ON t.id = d.target_object_id
            ORDER BY d.id ASC;
            """;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new
            {
                guid = r.GetString(0),
                source_guid = r.GetString(1),
                target_guid = r.GetString(2),
                reviewed_source_revision = r.GetInt64(3),
                created_at = r.GetInt64(4),
                updated_at = r.GetInt64(5)
            });
        }
        return list;
    }

    private static async Task<List<object>> LoadCollectionsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var membersByCol = new Dictionary<long, List<string>>();
        await using (var mCmd = conn.CreateCommand())
        {
            mCmd.CommandText = """
                SELECT ci.collection_id, o.guid
                FROM collection_items ci
                INNER JOIN objects o ON o.id = ci.object_id
                ORDER BY ci.collection_id ASC, ci.sort_order ASC, ci.added_at ASC;
                """;
            await using var mr = await mCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await mr.ReadAsync(ct).ConfigureAwait(false))
            {
                long cid = mr.GetInt64(0);
                if (!membersByCol.TryGetValue(cid, out var list))
                {
                    list = new List<string>();
                    membersByCol[cid] = list;
                }
                list.Add(mr.GetString(1));
            }
        }

        var result = new List<object>();
        await using var cCmd = conn.CreateCommand();
        cCmd.CommandText = """
            SELECT c.id, c.guid, c.kind, p.guid, c.name, c.description, c.sort_order, c.created_at, c.updated_at
            FROM collections c
            LEFT JOIN collections p ON p.id = c.parent_id
            ORDER BY c.id ASC;
            """;
        await using var cr = await cCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await cr.ReadAsync(ct).ConfigureAwait(false))
        {
            long id = cr.GetInt64(0);
            result.Add(new
            {
                guid = cr.GetString(1),
                kind = cr.GetString(2),
                parent_guid = cr.IsDBNull(3) ? null : cr.GetString(3),
                name = cr.GetString(4),
                description = cr.GetString(5),
                sort_order = cr.GetInt32(6),
                created_at = cr.GetInt64(7),
                updated_at = cr.GetInt64(8),
                member_guids = membersByCol.TryGetValue(id, out var members) ? members.ToArray() : Array.Empty<string>()
            });
        }
        return result;
    }

    private static async Task<Dictionary<long, List<long>>> LoadObjectTagIdsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var dict = new Dictionary<long, List<long>>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT object_id, tag_id FROM object_tags ORDER BY object_id ASC, tag_id ASC;";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            long oid = r.GetInt64(0);
            if (!dict.TryGetValue(oid, out var list))
            {
                list = new List<long>();
                dict[oid] = list;
            }
            list.Add(r.GetInt64(1));
        }
        return dict;
    }

    private static async Task<Dictionary<long, List<object>>> LoadCommentsByObjectAsync(SqliteConnection conn, CancellationToken ct)
    {
        var dict = new Dictionary<long, List<object>>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT object_id, guid, content, created_at, updated_at FROM comments ORDER BY created_at ASC, id ASC;";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            long oid = r.GetInt64(0);
            if (!dict.TryGetValue(oid, out var list))
            {
                list = new List<object>();
                dict[oid] = list;
            }
            list.Add(new
            {
                guid = r.GetString(1),
                content = r.GetString(2),
                created_at = r.GetInt64(3),
                updated_at = r.GetInt64(4)
            });
        }
        return dict;
    }

    private static async Task<Dictionary<long, string>> LoadObjectCoverGuidsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var dict = new Dictionary<long, string>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT oc.object_id, ca.guid
            FROM object_covers oc
            INNER JOIN cover_assets ca ON ca.id = oc.cover_id;
            """;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            dict[r.GetInt64(0)] = r.GetString(1);
        }
        return dict;
    }

    private static async Task<Dictionary<long, List<ExportFieldVal>>> LoadFieldValuesAsync(
        SqliteConnection conn,
        IReadOnlyList<long>? objectIds,
        CancellationToken ct)
    {
        var dict = new Dictionary<long, List<ExportFieldVal>>();
        if (objectIds is { Count: 0 })
        {
            return dict;
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = objectIds is null
            ? """
              SELECT object_id, field_id, text_value, raw_text, number_value, unit_text, bool_value, date_value, choice_id, number_max_value
              FROM field_values
              ORDER BY object_id ASC, field_id ASC;
              """
            : """
              SELECT object_id, field_id, text_value, raw_text, number_value, unit_text, bool_value, date_value, choice_id, number_max_value
              FROM field_values
              WHERE object_id IN (SELECT value FROM json_each($ids))
              ORDER BY object_id ASC, field_id ASC;
              """;
        if (objectIds is not null)
        {
            cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(objectIds));
        }

        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            long oid = r.GetInt64(0);
            if (!dict.TryGetValue(oid, out var list))
            {
                list = new List<ExportFieldVal>();
                dict[oid] = list;
            }
            list.Add(new ExportFieldVal(
                oid,
                r.GetInt64(1),
                r.IsDBNull(2) ? null : r.GetString(2),
                r.IsDBNull(3) ? null : r.GetString(3),
                r.IsDBNull(4) ? null : r.GetDouble(4),
                r.IsDBNull(5) ? null : r.GetString(5),
                r.IsDBNull(6) ? null : r.GetInt64(6) == 1,
                r.IsDBNull(7) ? null : r.GetString(7),
                r.IsDBNull(8) ? null : r.GetInt64(8),
                r.IsDBNull(9) ? null : r.GetDouble(9)));
        }
        return dict;
    }

    private static async Task<Dictionary<(long ObjectId, long FieldId), List<long>>> LoadMultiChoicesAsync(
        SqliteConnection conn,
        IReadOnlyList<long>? objectIds,
        CancellationToken ct)
    {
        var dict = new Dictionary<(long, long), List<long>>();
        if (objectIds is { Count: 0 })
        {
            return dict;
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = objectIds is null
            ? "SELECT object_id, field_id, choice_id FROM field_value_choices ORDER BY object_id ASC, field_id ASC, choice_id ASC;"
            : """
              SELECT object_id, field_id, choice_id
              FROM field_value_choices
              WHERE object_id IN (SELECT value FROM json_each($ids))
              ORDER BY object_id ASC, field_id ASC, choice_id ASC;
              """;
        if (objectIds is not null)
        {
            cmd.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(objectIds));
        }

        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var key = (r.GetInt64(0), r.GetInt64(1));
            if (!dict.TryGetValue(key, out var list))
            {
                list = new List<long>();
                dict[key] = list;
            }
            list.Add(r.GetInt64(2));
        }
        return dict;
    }

    private static async Task<List<object>> LoadScanRootsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var list = new List<object>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT guid, entry_type, root_path, include_subdirs, is_enabled, created_at FROM scan_roots ORDER BY id ASC;";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new
            {
                guid = r.GetString(0),
                entry_type = r.GetString(1),
                root_path = r.GetString(2),
                include_subdirs = r.GetInt64(3) == 1,
                is_enabled = r.GetInt64(4) == 1,
                created_at = r.GetInt64(5)
            });
        }
        return list;
    }

    private static async Task<List<object>> LoadIgnoreRulesAsync(SqliteConnection conn, CancellationToken ct)
    {
        var list = new List<object>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT rule_type, rule_key, note, is_enabled, created_at FROM ignore_rules ORDER BY id ASC;";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new
            {
                rule_type = r.GetString(0),
                rule_key = r.GetString(1),
                note = r.IsDBNull(2) ? null : r.GetString(2),
                is_enabled = r.GetInt64(3) == 1,
                created_at = r.GetInt64(4)
            });
        }
        return list;
    }

    private static async Task<List<object>> LoadTemplatesAsync(
        SqliteConnection conn,
        IReadOnlyDictionary<long, ExportFieldDef> fieldDefById,
        CancellationToken ct)
    {
        var fieldsByTpl = new Dictionary<long, List<object>>();
        await using (var tfCmd = conn.CreateCommand())
        {
            tfCmd.CommandText = "SELECT template_id, field_id, sort_order, default_value_json, hint_text FROM template_fields ORDER BY sort_order ASC, field_id ASC;";
            await using var r = await tfCmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                long tid = r.GetInt64(0);
                long fid = r.GetInt64(1);
                if (!fieldDefById.TryGetValue(fid, out var def))
                {
                    continue;
                }
                if (!fieldsByTpl.TryGetValue(tid, out var list))
                {
                    list = new List<object>();
                    fieldsByTpl[tid] = list;
                }
                list.Add(new
                {
                    field_guid = def.Guid,
                    sort_order = r.GetInt32(2),
                    default_value_json = r.IsDBNull(3) ? null : r.GetString(3),
                    hint_text = r.IsDBNull(4) ? null : r.GetString(4)
                });
            }
        }

        var templates = new List<object>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT id, guid, name, description, created_at, updated_at FROM templates ORDER BY id ASC;";
        await using var r2 = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r2.ReadAsync(ct).ConfigureAwait(false))
        {
            long id = r2.GetInt64(0);
            templates.Add(new
            {
                guid = r2.GetString(1),
                name = r2.GetString(2),
                description = r2.GetString(3),
                created_at = r2.GetInt64(4),
                updated_at = r2.GetInt64(5),
                fields = fieldsByTpl.TryGetValue(id, out var f) ? f.ToArray() : Array.Empty<object>()
            });
        }
        return templates;
    }

    private static async Task<List<object>> LoadCoverAssetsAsync(SqliteConnection conn, CancellationToken ct)
    {
        var list = new List<object>();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT guid, rel_path, sha256, size_bytes, created_at FROM cover_assets ORDER BY id ASC;";
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            list.Add(new
            {
                guid = r.GetString(0),
                rel_path = r.GetString(1),
                sha256 = r.GetString(2),
                size_bytes = r.GetInt64(3),
                created_at = r.GetInt64(4)
            });
        }
        return list;
    }

    private static void EnsureParentDirectory(string outputPath)
    {
        string? dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    private static string EscapeCsv(string value)
    {
        if (value.Contains('"') || value.Contains(',') || value.Contains('\n') || value.Contains('\r'))
        {
            return $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
        }
        return value;
    }
}
