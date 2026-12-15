using System.Text;
using Microsoft.Data.Sqlite;
using SciFile.Core.Domain;

namespace SciFile.Core.Search;

/// <summary>
/// 共用 SQL 条件构造器：统一目录范围、记录状态（含归档）、文件状态、扩展名、标签与自定义属性筛选。
/// </summary>
public static class FileQueryFilterBuilder
{
    public static void AppendWhereClauses(
        StringBuilder sql,
        SqliteCommand cmd,
        BrowseFilter filter,
        long? objectId = null,
        long afterObjectId = 0,
        bool treatNullRecordStatusAsNonTrashed = false)
    {
        if (treatNullRecordStatusAsNonTrashed || (filter.IncludeArchived && filter.RecordStatus == RecordStatus.Active))
        {
            sql.Append(" AND o.record_status IN ('active', 'archived')");
        }
        else
        {
            sql.Append(" AND o.record_status = $recordStatus");
            cmd.Parameters.AddWithValue("$recordStatus", ToSqlRecordStatus(filter.RecordStatus));
        }

        if (objectId is long targetId)
        {
            sql.Append(" AND o.id = $objectId");
            cmd.Parameters.AddWithValue("$objectId", targetId);
        }

        if (afterObjectId > 0)
        {
            sql.Append(" AND o.id > $afterObjectId");
            cmd.Parameters.AddWithValue("$afterObjectId", afterObjectId);
        }

        bool hasFileOnlyScope =
            !string.IsNullOrWhiteSpace(filter.DirectoryKey)
            || filter.OnlyMissing
            || filter.OnlyOrphanedFromFolders
            || filter.FileStatus is not null
            || !string.IsNullOrWhiteSpace(filter.Extension);

        if (filter.Kind is ObjectKind selectedKind)
        {
            sql.Append(" AND o.kind = $filterKind");
            cmd.Parameters.AddWithValue("$filterKind", ObjectKindHelper.ToSql(selectedKind));
        }
        else if (hasFileOnlyScope || !filter.IncludeVirtualEntities)
        {
            sql.Append(" AND o.kind = 'file'");
        }

        if (filter.OnlyMissing)
        {
            sql.Append(" AND f.file_status = 'missing'");
        }
        else if (filter.FileStatus is FileAccessStatus status && status != FileAccessStatus.Detached)
        {
            sql.Append(" AND f.file_status = $filterFileStatus");
            cmd.Parameters.AddWithValue("$filterFileStatus", ToSqlFileStatus(status));
        }

        string? dirKey = string.IsNullOrWhiteSpace(filter.DirectoryKey)
            ? null
            : PathNormalizer.ToPathKey(filter.DirectoryKey);
        if (dirKey is not null)
        {
            if (filter.IncludeSubdirectories)
            {
                sql.Append(" AND (f.parent_dir_key = $dirKey OR f.parent_dir_key LIKE $dirPrefix ESCAPE '\\')");
                cmd.Parameters.AddWithValue("$dirKey", dirKey);
                cmd.Parameters.AddWithValue("$dirPrefix", BuildDirPrefixLikePattern(dirKey));
            }
            else
            {
                sql.Append(" AND f.parent_dir_key = $dirKey");
                cmd.Parameters.AddWithValue("$dirKey", dirKey);
            }
        }

        if (!string.IsNullOrWhiteSpace(filter.Extension))
        {
            string trimmedExt = filter.Extension.Trim().ToLowerInvariant();
            if (!trimmedExt.StartsWith('.'))
            {
                trimmedExt = "." + trimmedExt;
            }
            sql.Append(" AND f.ext = $ext");
            cmd.Parameters.AddWithValue("$ext", trimmedExt);
        }

        if (filter.TagIds is { Count: > 0 })
        {
            int idx = 0;
            foreach (long tagId in filter.TagIds.Distinct())
            {
                string param = $"$tagId_{idx}";
                if (filter.IncludeChildTags)
                {
                    sql.Append($"""
                         AND EXISTS (
                            WITH RECURSIVE tag_tree_{idx}(id) AS (
                                SELECT {param}
                                UNION ALL
                                SELECT t.id FROM tags t INNER JOIN tag_tree_{idx} tt ON t.parent_id = tt.id
                            )
                            SELECT 1 FROM object_tags ot_{idx}
                            WHERE ot_{idx}.object_id = o.id
                              AND ot_{idx}.tag_id IN (SELECT id FROM tag_tree_{idx})
                        )
                        """);
                }
                else
                {
                    sql.Append($" AND EXISTS (SELECT 1 FROM object_tags ot_{idx} WHERE ot_{idx}.object_id = o.id AND ot_{idx}.tag_id = {param})");
                }
                cmd.Parameters.AddWithValue(param, tagId);
                idx++;
            }
        }

        if (filter.RelatedObjectId is long relId)
        {
            cmd.Parameters.AddWithValue("$relatedObjectId", relId);
            sql.Append("""
                 AND (
                    o.id = $relatedObjectId
                    OR EXISTS (SELECT 1 FROM object_field_refs ofr_rel WHERE ofr_rel.object_id = o.id AND ofr_rel.target_object_id = $relatedObjectId)
                    OR EXISTS (SELECT 1 FROM object_field_refs ofr_rev WHERE ofr_rev.target_object_id = o.id AND ofr_rev.object_id = $relatedObjectId)
                    OR EXISTS (SELECT 1 FROM file_links fl_rel WHERE (fl_rel.object_a_id = o.id AND fl_rel.object_b_id = $relatedObjectId) OR (fl_rel.object_b_id = o.id AND fl_rel.object_a_id = $relatedObjectId))
                    OR EXISTS (SELECT 1 FROM object_derivations od_rel WHERE (od_rel.source_object_id = o.id AND od_rel.target_object_id = $relatedObjectId) OR (od_rel.target_object_id = o.id AND od_rel.source_object_id = $relatedObjectId))
                )
                """);
        }

        if (filter.CollectionId is long collectionId)
        {
            cmd.Parameters.AddWithValue("$collectionId", collectionId);
            sql.Append("""
                 AND EXISTS (
                    SELECT 1 FROM collection_items ci_f
                    WHERE ci_f.collection_id = $collectionId AND ci_f.object_id = o.id
                )
                """);
        }

        if (filter.LinkFilter != FileLinkFilterMode.All)
        {
            string linkExistsClause = """
                EXISTS (
                    SELECT 1
                    FROM file_links fl_flt
                    INNER JOIN objects peer_flt ON peer_flt.id = CASE
                        WHEN fl_flt.object_a_id = o.id THEN fl_flt.object_b_id
                        ELSE fl_flt.object_a_id
                    END
                    WHERE (fl_flt.object_a_id = o.id OR fl_flt.object_b_id = o.id)
                      AND (o.record_status = 'trashed' OR peer_flt.record_status != 'trashed')
                )
                """;
            sql.Append(filter.LinkFilter == FileLinkFilterMode.LinkedOnly
                ? $" AND {linkExistsClause}"
                : $" AND NOT {linkExistsClause}");
        }

        if (filter.DerivationFilter != DerivationFilterMode.All)
        {
            // 上下游不分方向：source 或 target 命中即算已建立；指向回收站对端的关系不计入。
            string derivationExists = """
                EXISTS (
                    SELECT 1
                    FROM object_derivations od_flt
                    INNER JOIN objects peer_od ON peer_od.id = CASE
                        WHEN od_flt.source_object_id = o.id THEN od_flt.target_object_id
                        ELSE od_flt.source_object_id
                    END
                    WHERE (od_flt.source_object_id = o.id OR od_flt.target_object_id = o.id)
                      AND (o.record_status = 'trashed' OR peer_od.record_status != 'trashed')
                )
                """;
            sql.Append(filter.DerivationFilter == DerivationFilterMode.HasDerivation
                ? $" AND {derivationExists}"
                : $" AND NOT {derivationExists}");
        }

        if (filter.FieldFilters is { Count: > 0 })
        {
            int idx = 0;
            foreach (FieldFilterCriterion criterion in filter.FieldFilters)
            {
                AppendFieldCriterion(sql, cmd, criterion, idx);
                idx++;
            }
        }

        if (filter.OnlyOrphanedFromFolders)
        {
            sql.Append("""
                 AND NOT EXISTS (
                    SELECT 1
                    FROM scan_roots sr
                    WHERE sr.entry_type = 'dir'
                      AND sr.is_enabled = 1
                      AND (
                          f.parent_dir_key = sr.root_path_key
                          OR (
                              sr.include_subdirs = 1
                              AND f.parent_dir_key LIKE (
                                  REPLACE(REPLACE(REPLACE(rtrim(sr.root_path_key, '\'), '\', '\\'), '%', '\%'), '_', '\_') || '\\%'
                              ) ESCAPE '\'
                          )
                      )
                )
                """);
        }
    }

    public static string BuildDirPrefixLikePattern(string dirKey)
        => EscapeLikePattern(dirKey.TrimEnd('\\')) + @"\\"+"%";

    public static string EscapeLikePattern(string value)
        => value
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);

    private static void AppendFieldCriterion(
        StringBuilder sql,
        SqliteCommand cmd,
        FieldFilterCriterion c,
        int idx)
    {
        string fidParam = $"$ffId_{idx}";
        cmd.Parameters.AddWithValue(fidParam, c.FieldId);

        switch (c.Operator)
        {
            case FieldFilterOperator.HasFieldAttached:
                sql.Append($"""
                     AND EXISTS (
                        SELECT 1 FROM field_values fv_{idx}
                        WHERE fv_{idx}.object_id = o.id AND fv_{idx}.field_id = {fidParam}
                    )
                    """);
                break;

            case FieldFilterOperator.AttachedButEmpty:
                sql.Append($"""
                     AND EXISTS (
                        SELECT 1 FROM field_values fv_{idx}
                        WHERE fv_{idx}.object_id = o.id AND fv_{idx}.field_id = {fidParam}
                          AND NULLIF(TRIM(fv_{idx}.text_value), '') IS NULL
                          AND NULLIF(TRIM(fv_{idx}.raw_text), '') IS NULL
                          AND fv_{idx}.number_value IS NULL
                          AND NULLIF(TRIM(fv_{idx}.unit_text), '') IS NULL
                          AND fv_{idx}.bool_value IS NULL
                          AND NULLIF(TRIM(fv_{idx}.date_value), '') IS NULL
                          AND fv_{idx}.choice_id IS NULL
                          AND NOT EXISTS (
                              SELECT 1 FROM field_value_choices fvc_{idx}
                              WHERE fvc_{idx}.object_id = fv_{idx}.object_id AND fvc_{idx}.field_id = fv_{idx}.field_id
                          )
                          AND NOT EXISTS (
                              SELECT 1 FROM object_field_refs ofr_{idx}
                              WHERE ofr_{idx}.object_id = fv_{idx}.object_id AND ofr_{idx}.field_id = fv_{idx}.field_id
                          )
                    )
                    """);
                break;

            case FieldFilterOperator.IsMissing:
                sql.Append($"""
                     AND NOT EXISTS (
                        SELECT 1 FROM field_values fv_{idx}
                        WHERE fv_{idx}.object_id = o.id AND fv_{idx}.field_id = {fidParam}
                          AND (
                              NULLIF(TRIM(fv_{idx}.text_value), '') IS NOT NULL
                              OR NULLIF(TRIM(fv_{idx}.raw_text), '') IS NOT NULL
                              OR fv_{idx}.number_value IS NOT NULL
                              OR NULLIF(TRIM(fv_{idx}.unit_text), '') IS NOT NULL
                              OR fv_{idx}.bool_value IS NOT NULL
                              OR NULLIF(TRIM(fv_{idx}.date_value), '') IS NOT NULL
                              OR fv_{idx}.choice_id IS NOT NULL
                              OR EXISTS (
                                  SELECT 1 FROM field_value_choices fvc_{idx}
                                  WHERE fvc_{idx}.object_id = fv_{idx}.object_id AND fvc_{idx}.field_id = fv_{idx}.field_id
                              )
                              OR EXISTS (
                                  SELECT 1 FROM object_field_refs ofr_{idx}
                                  WHERE ofr_{idx}.object_id = fv_{idx}.object_id AND ofr_{idx}.field_id = fv_{idx}.field_id
                              )
                          )
                    )
                    """);
                break;

            case FieldFilterOperator.UnitMissing:
                sql.Append($"""
                     AND EXISTS (
                        SELECT 1 FROM field_values fv_{idx}
                        WHERE fv_{idx}.object_id = o.id AND fv_{idx}.field_id = {fidParam}
                          AND (fv_{idx}.number_value IS NOT NULL OR NULLIF(TRIM(fv_{idx}.raw_text), '') IS NOT NULL)
                          AND NULLIF(TRIM(fv_{idx}.unit_text), '') IS NULL
                    )
                    """);
                break;

            case FieldFilterOperator.EqualsBool when c.BoolValue is bool bv:
                cmd.Parameters.AddWithValue($"$ffBool_{idx}", bv ? 1 : 0);
                sql.Append($"""
                     AND EXISTS (
                        SELECT 1 FROM field_values fv_{idx}
                        WHERE fv_{idx}.object_id = o.id AND fv_{idx}.field_id = {fidParam}
                          AND fv_{idx}.bool_value = $ffBool_{idx}
                    )
                    """);
                break;

            case FieldFilterOperator.EqualsChoice when c.ChoiceId is long cid:
                cmd.Parameters.AddWithValue($"$ffChoice_{idx}", cid);
                sql.Append($"""
                     AND EXISTS (
                        SELECT 1 FROM field_values fv_{idx}
                        WHERE fv_{idx}.object_id = o.id AND fv_{idx}.field_id = {fidParam}
                          AND (
                              fv_{idx}.choice_id = $ffChoice_{idx}
                              OR EXISTS (
                                  SELECT 1 FROM field_value_choices fvc_{idx}
                                  WHERE fvc_{idx}.object_id = o.id AND fvc_{idx}.field_id = {fidParam}
                                    AND fvc_{idx}.choice_id = $ffChoice_{idx}
                              )
                          )
                    )
                    """);
                break;

            case FieldFilterOperator.ContainsText when !string.IsNullOrWhiteSpace(c.TextValue):
                string pat = $"%{EscapeLikePattern(c.TextValue.Trim())}%";
                cmd.Parameters.AddWithValue($"$ffPat_{idx}", pat);
                sql.Append($"""
                     AND EXISTS (
                        SELECT 1 FROM field_values fv_{idx}
                        LEFT JOIN field_choices fc_{idx} ON fc_{idx}.field_id = fv_{idx}.field_id AND fc_{idx}.id = fv_{idx}.choice_id
                        WHERE fv_{idx}.object_id = o.id AND fv_{idx}.field_id = {fidParam}
                          AND (
                              lower(COALESCE(fv_{idx}.text_value, '')) LIKE lower($ffPat_{idx}) ESCAPE '\'
                              OR lower(COALESCE(fv_{idx}.raw_text, '')) LIKE lower($ffPat_{idx}) ESCAPE '\'
                              OR lower(COALESCE(fv_{idx}.date_value, '')) LIKE lower($ffPat_{idx}) ESCAPE '\'
                              OR lower(COALESCE(fc_{idx}.label, '')) LIKE lower($ffPat_{idx}) ESCAPE '\'
                              OR EXISTS (
                                  SELECT 1 FROM field_value_choices fvc_{idx}
                                  INNER JOIN field_choices fcm_{idx} ON fcm_{idx}.field_id = fvc_{idx}.field_id AND fcm_{idx}.id = fvc_{idx}.choice_id
                                  WHERE fvc_{idx}.object_id = o.id AND fvc_{idx}.field_id = {fidParam}
                                    AND lower(fcm_{idx}.label) LIKE lower($ffPat_{idx}) ESCAPE '\'
                              )
                              OR EXISTS (
                                  SELECT 1 FROM object_field_refs ofr_{idx}
                                  LEFT JOIN files fr_{idx} ON fr_{idx}.object_id = ofr_{idx}.target_object_id
                                  LEFT JOIN entities er_{idx} ON er_{idx}.object_id = ofr_{idx}.target_object_id
                                  WHERE ofr_{idx}.object_id = o.id AND ofr_{idx}.field_id = {fidParam}
                                    AND (
                                        lower(COALESCE(fr_{idx}.name, er_{idx}.title, '')) LIKE lower($ffPat_{idx}) ESCAPE '\'
                                        OR lower(COALESCE(er_{idx}.code, '')) LIKE lower($ffPat_{idx}) ESCAPE '\'
                                    )
                              )
                          )
                    )
                    """);
                break;

            case FieldFilterOperator.ReferencesObject when c.TargetObjectId is long targetRefId:
                cmd.Parameters.AddWithValue($"$ffRefTarget_{idx}", targetRefId);
                sql.Append($"""
                     AND EXISTS (
                        SELECT 1 FROM object_field_refs ofr_{idx}
                        WHERE ofr_{idx}.object_id = o.id
                          AND ofr_{idx}.field_id = {fidParam}
                          AND ofr_{idx}.target_object_id = $ffRefTarget_{idx}
                    )
                    """);
                break;

            case FieldFilterOperator.NumberRange:
                var numCond = new StringBuilder($"fv_{idx}.object_id = o.id AND fv_{idx}.field_id = {fidParam} AND fv_{idx}.number_value IS NOT NULL");
                if (c.NumberMin is double minVal)
                {
                    numCond.Append($" AND COALESCE(fv_{idx}.number_max_value, fv_{idx}.number_value) >= $ffMin_{idx}");
                    cmd.Parameters.AddWithValue($"$ffMin_{idx}", minVal);
                }
                if (c.NumberMax is double maxVal)
                {
                    numCond.Append($" AND fv_{idx}.number_value <= $ffMax_{idx}");
                    cmd.Parameters.AddWithValue($"$ffMax_{idx}", maxVal);
                }
                if (c.UnitText is not null)
                {
                    if (string.IsNullOrWhiteSpace(c.UnitText))
                    {
                        numCond.Append($" AND NULLIF(TRIM(fv_{idx}.unit_text), '') IS NULL");
                    }
                    else
                    {
                        numCond.Append($" AND fv_{idx}.unit_text = $ffUnit_{idx}");
                        cmd.Parameters.AddWithValue($"$ffUnit_{idx}", c.UnitText.Trim());
                    }
                }
                sql.Append($" AND EXISTS (SELECT 1 FROM field_values fv_{idx} WHERE {numCond})");
                break;

            case FieldFilterOperator.DateRange:
                var dateCond = new StringBuilder($"fv_{idx}.object_id = o.id AND fv_{idx}.field_id = {fidParam} AND NULLIF(TRIM(fv_{idx}.date_value), '') IS NOT NULL");
                if (!string.IsNullOrWhiteSpace(c.DateFrom))
                {
                    dateCond.Append($" AND fv_{idx}.date_value >= $ffDateFrom_{idx}");
                    cmd.Parameters.AddWithValue($"$ffDateFrom_{idx}", c.DateFrom.Trim());
                }
                if (!string.IsNullOrWhiteSpace(c.DateTo))
                {
                    dateCond.Append($" AND fv_{idx}.date_value <= $ffDateTo_{idx}");
                    cmd.Parameters.AddWithValue($"$ffDateTo_{idx}", c.DateTo.Trim());
                }
                sql.Append($" AND EXISTS (SELECT 1 FROM field_values fv_{idx} WHERE {dateCond})");
                break;
        }
    }

    private static string ToSqlRecordStatus(RecordStatus status) => status switch
    {
        RecordStatus.Active => "active",
        RecordStatus.Archived => "archived",
        RecordStatus.Trashed => "trashed",
        _ => "active"
    };

    private static string ToSqlFileStatus(FileAccessStatus status) => status switch
    {
        FileAccessStatus.Changed => "changed",
        FileAccessStatus.Missing => "missing",
        FileAccessStatus.ReadFailed => "read_failed",
        FileAccessStatus.Detached => "detached",
        _ => "accessible"
    };
}
