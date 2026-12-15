namespace SciFile.Core.Services;

/// <summary>以 objects o 为当前记录，忽略清理和重新定位接管均在写事务内复核。</summary>
internal static class FileRecordProtection
{
    internal const string HasUserData = """
        trim(COALESCE(o.summary, '')) != ''
        OR EXISTS (SELECT 1 FROM field_values WHERE object_id = o.id)
        OR EXISTS (SELECT 1 FROM field_value_choices WHERE object_id = o.id)
        OR EXISTS (SELECT 1 FROM object_field_refs WHERE object_id = o.id OR target_object_id = o.id)
        OR EXISTS (SELECT 1 FROM object_tags WHERE object_id = o.id)
        OR EXISTS (SELECT 1 FROM comments WHERE object_id = o.id)
        OR EXISTS (SELECT 1 FROM file_links WHERE object_a_id = o.id OR object_b_id = o.id)
        OR EXISTS (SELECT 1 FROM object_derivations WHERE source_object_id = o.id OR target_object_id = o.id)
        OR EXISTS (SELECT 1 FROM collection_items WHERE object_id = o.id)
        OR EXISTS (SELECT 1 FROM object_covers WHERE object_id = o.id)
        """;
}
