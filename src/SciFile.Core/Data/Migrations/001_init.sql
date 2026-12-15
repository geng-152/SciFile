-- SciFile 第一阶段初始化建表脚本 (SQLite + WAL + FTS5 trigram)
PRAGMA foreign_keys = ON;
PRAGMA journal_mode = WAL;
PRAGMA synchronous = FULL;

CREATE TABLE IF NOT EXISTS app_meta (
    key TEXT PRIMARY KEY,
    value TEXT NOT NULL
);

INSERT OR IGNORE INTO app_meta (key, value) VALUES ('schema_version', '1');

-- 1. 统一业务对象主表（表内整数主键做关联分页，guid 使用 Guid.CreateVersion7() 跨导出/恢复保留）
CREATE TABLE IF NOT EXISTS objects (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    kind TEXT NOT NULL CHECK (kind IN ('file', 'sample', 'prep', 'experiment', 'project', 'instrument')),
    record_status TEXT NOT NULL DEFAULT 'active' CHECK (record_status IN ('active', 'archived', 'trashed')),
    summary TEXT NOT NULL DEFAULT '',
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_objects_kind_status ON objects(kind, record_status, id);

-- 2. 文件物理定位与观测状态表
CREATE TABLE IF NOT EXISTS files (
    object_id INTEGER PRIMARY KEY REFERENCES objects(id) ON DELETE CASCADE,
    display_path TEXT NOT NULL,
    path_key TEXT,
    parent_dir_key TEXT,
    name TEXT NOT NULL,
    name_key TEXT NOT NULL,
    ext TEXT,
    size_bytes INTEGER,
    mtime_utc INTEGER,
    file_status TEXT NOT NULL DEFAULT 'accessible' CHECK (file_status IN ('accessible', 'changed', 'missing', 'read_failed', 'detached')),
    revision INTEGER NOT NULL DEFAULT 1
);

-- 正常及回收站记录占用唯一物理路径；已脱钩(detached)历史记录不参与唯一约束
CREATE UNIQUE INDEX IF NOT EXISTS ux_files_active_path
    ON files(path_key)
    WHERE file_status != 'detached' AND path_key IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_files_parent_dir
    ON files(parent_dir_key, name_key, object_id);

CREATE INDEX IF NOT EXISTS ix_files_ext
    ON files(ext, object_id);

-- 3. 监测根目录与单文件纳入、忽略规则
CREATE TABLE IF NOT EXISTS scan_roots (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    entry_type TEXT NOT NULL CHECK (entry_type IN ('dir', 'file')),
    root_path TEXT NOT NULL,
    root_path_key TEXT NOT NULL UNIQUE,
    include_subdirs INTEGER NOT NULL DEFAULT 1 CHECK (include_subdirs IN (0, 1)),
    is_enabled INTEGER NOT NULL DEFAULT 1 CHECK (is_enabled IN (0, 1)),
    created_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS ignore_rules (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    rule_type TEXT NOT NULL CHECK (rule_type IN ('default', 'pattern', 'exact_path')),
    rule_key TEXT NOT NULL, -- exact_path 一律存归一化小写 path_key
    note TEXT,
    is_enabled INTEGER NOT NULL DEFAULT 1 CHECK (is_enabled IN (0, 1)),
    created_at INTEGER NOT NULL
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_ignore_rules_type_key
    ON ignore_rules(rule_type, rule_key);

-- 4. 自定义字段定义（首版创建后 data_type 锁定不可改）与选项
CREATE TABLE IF NOT EXISTS field_definitions (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    name TEXT NOT NULL,
    data_type TEXT NOT NULL CHECK (data_type IN (
        'text', 'number', 'number_with_unit', 'date', 'datetime',
        'boolean', 'single_select', 'multi_select', 'url', 'object_ref'
    )),
    format_config_json TEXT,
    is_disabled INTEGER NOT NULL DEFAULT 0 CHECK (is_disabled IN (0, 1)),
    sort_order INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS field_choices (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    field_id INTEGER NOT NULL REFERENCES field_definitions(id) ON DELETE CASCADE,
    label TEXT NOT NULL,
    sort_order INTEGER NOT NULL DEFAULT 0,
    is_disabled INTEGER NOT NULL DEFAULT 0 CHECK (is_disabled IN (0, 1)),
    UNIQUE (field_id, id)
);

-- 5. 对象属性值（number_value 存 REAL 用于筛选比较，raw_text 保留原始录入格式/科学计数法）
CREATE TABLE IF NOT EXISTS field_values (
    object_id INTEGER NOT NULL REFERENCES objects(id) ON DELETE CASCADE,
    field_id INTEGER NOT NULL REFERENCES field_definitions(id) ON DELETE RESTRICT,
    text_value TEXT,
    raw_text TEXT,
    number_value REAL,
    unit_text TEXT,
    bool_value INTEGER CHECK (bool_value IN (0, 1)),
    date_value TEXT,      -- YYYY-MM-DD 或 ISO-8601 UTC
    choice_id INTEGER,
    updated_at INTEGER NOT NULL,
    PRIMARY KEY (object_id, field_id),
    FOREIGN KEY (field_id, choice_id) REFERENCES field_choices(field_id, id) ON DELETE RESTRICT
);

CREATE INDEX IF NOT EXISTS ix_field_values_num
    ON field_values(field_id, unit_text, number_value, object_id);

CREATE TABLE IF NOT EXISTS field_value_choices (
    object_id INTEGER NOT NULL,
    field_id INTEGER NOT NULL,
    choice_id INTEGER NOT NULL,
    PRIMARY KEY (object_id, field_id, choice_id),
    FOREIGN KEY (object_id, field_id) REFERENCES field_values(object_id, field_id) ON DELETE CASCADE,
    FOREIGN KEY (field_id, choice_id) REFERENCES field_choices(field_id, id) ON DELETE RESTRICT
);

-- 6. 模板与模板字段
CREATE TABLE IF NOT EXISTS templates (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    name TEXT NOT NULL,
    description TEXT NOT NULL DEFAULT '',
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS template_fields (
    template_id INTEGER NOT NULL REFERENCES templates(id) ON DELETE CASCADE,
    field_id INTEGER NOT NULL REFERENCES field_definitions(id) ON DELETE RESTRICT,
    sort_order INTEGER NOT NULL DEFAULT 0,
    default_value_json TEXT,
    hint_text TEXT,
    PRIMARY KEY (template_id, field_id)
);

-- 7. 标签与评论
CREATE TABLE IF NOT EXISTS tags (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    name TEXT NOT NULL UNIQUE,
    color_hex TEXT NOT NULL DEFAULT '#6B7280',
    created_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS object_tags (
    object_id INTEGER NOT NULL REFERENCES objects(id) ON DELETE CASCADE,
    tag_id INTEGER NOT NULL REFERENCES tags(id) ON DELETE CASCADE,
    created_at INTEGER NOT NULL,
    PRIMARY KEY (object_id, tag_id)
);

CREATE INDEX IF NOT EXISTS ix_object_tags_tag ON object_tags(tag_id, object_id);

CREATE TABLE IF NOT EXISTS comments (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    object_id INTEGER NOT NULL REFERENCES objects(id) ON DELETE CASCADE,
    content TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_comments_object ON comments(object_id, created_at);

-- 8. 第一阶段：文件间普通双向链接（强制 object_a_id < object_b_id；记录各自已核对的对方 revision）
CREATE TABLE IF NOT EXISTS file_links (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    object_a_id INTEGER NOT NULL REFERENCES objects(id) ON DELETE CASCADE,
    object_b_id INTEGER NOT NULL REFERENCES objects(id) ON DELETE CASCADE,
    note TEXT NOT NULL DEFAULT '',
    a_reviewed_b_revision INTEGER NOT NULL DEFAULT 1,
    b_reviewed_a_revision INTEGER NOT NULL DEFAULT 1,
    created_at INTEGER NOT NULL,
    CHECK (object_a_id < object_b_id)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_file_links_pair ON file_links(object_a_id, object_b_id);
CREATE INDEX IF NOT EXISTS ix_file_links_b ON file_links(object_b_id, object_a_id);

-- 9. 不可变封面资产与对象引用
CREATE TABLE IF NOT EXISTS cover_assets (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    rel_path TEXT NOT NULL UNIQUE,
    sha256 TEXT NOT NULL,
    size_bytes INTEGER NOT NULL,
    created_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS object_covers (
    object_id INTEGER PRIMARY KEY REFERENCES objects(id) ON DELETE CASCADE,
    cover_id INTEGER NOT NULL REFERENCES cover_assets(id) ON DELETE RESTRICT,
    updated_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS settings (
    key TEXT PRIMARY KEY,
    value_json TEXT NOT NULL,
    updated_at INTEGER NOT NULL
);

-- 10. 物化搜索文档表 + FTS5 trigram 全文检索表（方案 B：FTS 只绑定单一物化表）
CREATE TABLE IF NOT EXISTS search_documents (
    object_id INTEGER PRIMARY KEY REFERENCES objects(id) ON DELETE CASCADE,
    name TEXT NOT NULL DEFAULT '',
    display_path TEXT NOT NULL DEFAULT '',
    summary TEXT NOT NULL DEFAULT '',
    extra_text TEXT NOT NULL DEFAULT '' -- 拼接 tags + field_values + comments，由单写队列同事务刷新
);

CREATE VIRTUAL TABLE IF NOT EXISTS objects_fts USING fts5(
    name,
    display_path,
    summary,
    extra_text,
    content='search_documents',
    content_rowid='object_id',
    tokenize='trigram'
);

CREATE TRIGGER IF NOT EXISTS trg_objects_ai AFTER INSERT ON objects BEGIN
    INSERT INTO search_documents(object_id, name, display_path, summary, extra_text)
    VALUES (new.id, '', '', COALESCE(new.summary, ''), '');
    INSERT INTO objects_fts(rowid, name, display_path, summary, extra_text)
    SELECT object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = new.id;
END;

CREATE TRIGGER IF NOT EXISTS trg_files_ai AFTER INSERT ON files BEGIN
    INSERT INTO objects_fts(objects_fts, rowid, name, display_path, summary, extra_text)
    SELECT 'delete', object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = new.object_id;

    UPDATE search_documents
    SET name = new.name, display_path = new.display_path
    WHERE object_id = new.object_id;

    INSERT INTO objects_fts(rowid, name, display_path, summary, extra_text)
    SELECT object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = new.object_id;
END;

CREATE TRIGGER IF NOT EXISTS trg_files_au AFTER UPDATE OF name, display_path ON files BEGIN
    INSERT INTO objects_fts(objects_fts, rowid, name, display_path, summary, extra_text)
    SELECT 'delete', object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = old.object_id;

    UPDATE search_documents
    SET name = new.name, display_path = new.display_path
    WHERE object_id = new.object_id;

    INSERT INTO objects_fts(rowid, name, display_path, summary, extra_text)
    SELECT object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = new.object_id;
END;

CREATE TRIGGER IF NOT EXISTS trg_objects_au AFTER UPDATE OF summary ON objects BEGIN
    INSERT INTO objects_fts(objects_fts, rowid, name, display_path, summary, extra_text)
    SELECT 'delete', object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = old.id;

    UPDATE search_documents
    SET summary = COALESCE(new.summary, '')
    WHERE object_id = new.id;

    INSERT INTO objects_fts(rowid, name, display_path, summary, extra_text)
    SELECT object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = new.id;
END;

-- 必须使用 BEFORE DELETE，避免 ON DELETE CASCADE 先清空 search_documents 导致 FTS5 残留
CREATE TRIGGER IF NOT EXISTS trg_objects_bd BEFORE DELETE ON objects BEGIN
    INSERT INTO objects_fts(objects_fts, rowid, name, display_path, summary, extra_text)
    SELECT 'delete', object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = old.id;
END;

CREATE TRIGGER IF NOT EXISTS trg_search_documents_extra_bu BEFORE UPDATE OF extra_text ON search_documents BEGIN
    INSERT INTO objects_fts(objects_fts, rowid, name, display_path, summary, extra_text)
    VALUES ('delete', old.object_id, old.name, old.display_path, old.summary, old.extra_text);
END;

CREATE TRIGGER IF NOT EXISTS trg_search_documents_extra_au AFTER UPDATE OF extra_text ON search_documents BEGIN
    INSERT INTO objects_fts(rowid, name, display_path, summary, extra_text)
    VALUES (new.object_id, new.name, new.display_path, new.summary, new.extra_text);
END;
