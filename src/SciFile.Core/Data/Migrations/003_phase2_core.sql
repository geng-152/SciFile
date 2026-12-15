-- SciFile 第二阶段核心迁移脚本：虚拟实体、对象引用、有向衍生溯源、集合/收藏/工作区、多级标签
CREATE TABLE IF NOT EXISTS entities (
    object_id INTEGER PRIMARY KEY REFERENCES objects(id) ON DELETE CASCADE,
    title TEXT NOT NULL,
    title_key TEXT NOT NULL,
    code TEXT NOT NULL DEFAULT ''
);

CREATE INDEX IF NOT EXISTS ix_entities_title_key
    ON entities(title_key, object_id);

CREATE TRIGGER IF NOT EXISTS trg_entities_ai AFTER INSERT ON entities BEGIN
    INSERT INTO objects_fts(objects_fts, rowid, name, display_path, summary, extra_text)
    SELECT 'delete', object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = new.object_id;

    UPDATE search_documents
    SET name = new.title,
        display_path = COALESCE(new.code, '')
    WHERE object_id = new.object_id;

    INSERT INTO objects_fts(rowid, name, display_path, summary, extra_text)
    SELECT object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = new.object_id;
END;

CREATE TRIGGER IF NOT EXISTS trg_entities_au AFTER UPDATE OF title, code ON entities BEGIN
    INSERT INTO objects_fts(objects_fts, rowid, name, display_path, summary, extra_text)
    SELECT 'delete', object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = old.object_id;

    UPDATE search_documents
    SET name = new.title,
        display_path = COALESCE(new.code, '')
    WHERE object_id = new.object_id;

    INSERT INTO objects_fts(rowid, name, display_path, summary, extra_text)
    SELECT object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = new.object_id;
END;

CREATE TABLE IF NOT EXISTS object_field_refs (
    object_id INTEGER NOT NULL,
    field_id INTEGER NOT NULL,
    target_object_id INTEGER NOT NULL REFERENCES objects(id) ON DELETE CASCADE,
    sort_order INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (object_id, field_id, target_object_id),
    FOREIGN KEY (object_id, field_id) REFERENCES field_values(object_id, field_id) ON DELETE CASCADE
);

CREATE INDEX IF NOT EXISTS ix_object_field_refs_target
    ON object_field_refs(target_object_id, field_id, object_id);

CREATE TABLE IF NOT EXISTS object_derivations (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    source_object_id INTEGER NOT NULL REFERENCES objects(id) ON DELETE CASCADE,
    target_object_id INTEGER NOT NULL REFERENCES objects(id) ON DELETE CASCADE,
    relation_note TEXT NOT NULL DEFAULT '',
    software_info TEXT NOT NULL DEFAULT '',
    reviewed_source_revision INTEGER NOT NULL DEFAULT 1,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL,
    CHECK (source_object_id != target_object_id)
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_object_derivations_edge
    ON object_derivations(source_object_id, target_object_id);

CREATE INDEX IF NOT EXISTS ix_object_derivations_target
    ON object_derivations(target_object_id, source_object_id);

CREATE TABLE IF NOT EXISTS collections (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    kind TEXT NOT NULL CHECK (kind IN ('manual', 'favorite', 'workspace')),
    parent_id INTEGER REFERENCES collections(id) ON DELETE CASCADE,
    name TEXT NOT NULL,
    description TEXT NOT NULL DEFAULT '',
    sort_order INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS ix_collections_kind_parent
    ON collections(kind, parent_id, sort_order, id);

CREATE UNIQUE INDEX IF NOT EXISTS ux_collections_single_favorite
    ON collections(kind)
    WHERE kind = 'favorite';

CREATE TABLE IF NOT EXISTS collection_items (
    collection_id INTEGER NOT NULL REFERENCES collections(id) ON DELETE CASCADE,
    object_id INTEGER NOT NULL REFERENCES objects(id) ON DELETE CASCADE,
    sort_order INTEGER NOT NULL DEFAULT 0,
    added_at INTEGER NOT NULL,
    PRIMARY KEY (collection_id, object_id)
);

CREATE INDEX IF NOT EXISTS ix_collection_items_object
    ON collection_items(object_id, collection_id);

-- 重建 tags 表以支持多级父子关系与“同级唯一、允许跨分支同名子标签”
CREATE TABLE tags_new (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    parent_id INTEGER REFERENCES tags_new(id) ON DELETE SET NULL,
    name TEXT NOT NULL,
    color_hex TEXT NOT NULL DEFAULT '#6B7280',
    created_at INTEGER NOT NULL
);

INSERT INTO tags_new (id, guid, parent_id, name, color_hex, created_at)
SELECT id, guid, NULL, name, color_hex, created_at
FROM tags;

DROP TABLE tags;
ALTER TABLE tags_new RENAME TO tags;

CREATE UNIQUE INDEX IF NOT EXISTS ux_tags_root_name
    ON tags(name)
    WHERE parent_id IS NULL;

CREATE UNIQUE INDEX IF NOT EXISTS ux_tags_child_name
    ON tags(parent_id, name)
    WHERE parent_id IS NOT NULL;

CREATE INDEX IF NOT EXISTS ix_tags_parent
    ON tags(parent_id, id);

INSERT INTO app_meta (key, value) VALUES ('schema_version', '3')
ON CONFLICT(key) DO UPDATE SET value = excluded.value;
