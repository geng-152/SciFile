-- SciFile 字段类型精简与数值范围迁移脚本：
-- 1. 扩展 field_definitions.data_type 检查约束纳入 'number_range'
-- 2. 为 field_values 增加 number_max_value 列支持数值范围上下限检索与排序

CREATE TABLE field_definitions_new (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    name TEXT NOT NULL,
    data_type TEXT NOT NULL CHECK (data_type IN (
        'text', 'number', 'number_with_unit', 'number_range', 'date', 'datetime',
        'boolean', 'single_select', 'multi_select', 'url', 'object_ref'
    )),
    format_config_json TEXT,
    is_disabled INTEGER NOT NULL DEFAULT 0 CHECK (is_disabled IN (0, 1)),
    sort_order INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

INSERT INTO field_definitions_new (id, guid, name, data_type, format_config_json, is_disabled, sort_order, created_at, updated_at)
SELECT id, guid, name, data_type, format_config_json, is_disabled, sort_order, created_at, updated_at
FROM field_definitions;

DROP TABLE field_definitions;
ALTER TABLE field_definitions_new RENAME TO field_definitions;

ALTER TABLE field_values ADD COLUMN number_max_value REAL;

CREATE INDEX IF NOT EXISTS ix_field_values_num_range
    ON field_values(field_id, unit_text, number_value, number_max_value, object_id);
