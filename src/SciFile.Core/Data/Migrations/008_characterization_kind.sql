-- Widen the kind constraint without changing existing IDs, kinds, FKs or search documents.
CREATE TEMP TABLE object_sequence AS
    SELECT seq FROM sqlite_sequence WHERE name = 'objects';

CREATE TABLE objects_new (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    guid TEXT NOT NULL UNIQUE,
    kind TEXT NOT NULL CHECK (kind IN ('file', 'sample', 'prep', 'experiment', 'project', 'instrument', 'characterization')),
    record_status TEXT NOT NULL DEFAULT 'active' CHECK (record_status IN ('active', 'archived', 'trashed')),
    summary TEXT NOT NULL DEFAULT '',
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

INSERT INTO objects_new (id, guid, kind, record_status, summary, created_at, updated_at)
SELECT id, guid, kind, record_status, summary, created_at, updated_at FROM objects;

DROP TABLE objects;
ALTER TABLE objects_new RENAME TO objects;

-- Preserve the high-water mark when the highest assigned object was already deleted.
DELETE FROM sqlite_sequence WHERE name = 'objects';
INSERT INTO sqlite_sequence(name, seq)
SELECT 'objects', MAX(seq)
FROM (SELECT seq FROM object_sequence UNION ALL SELECT MAX(id) AS seq FROM objects)
HAVING MAX(seq) IS NOT NULL;
DROP TABLE object_sequence;

CREATE INDEX ix_objects_kind_status ON objects(kind, record_status, id);

CREATE TRIGGER trg_objects_ai AFTER INSERT ON objects BEGIN
    INSERT INTO search_documents(object_id, name, display_path, summary, extra_text)
    VALUES (new.id, '', '', COALESCE(new.summary, ''), '');
    INSERT INTO objects_fts(rowid, name, display_path, summary, extra_text)
    SELECT object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = new.id;
END;

CREATE TRIGGER trg_objects_au AFTER UPDATE OF summary ON objects BEGIN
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

CREATE TRIGGER trg_objects_bd BEFORE DELETE ON objects BEGIN
    INSERT INTO objects_fts(objects_fts, rowid, name, display_path, summary, extra_text)
    SELECT 'delete', object_id, name, display_path, summary, extra_text
    FROM search_documents WHERE object_id = old.id;
END;
