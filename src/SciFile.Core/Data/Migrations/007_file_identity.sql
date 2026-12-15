-- 文件身份与疑似替换标记：Windows 卷序列号 + 文件索引，用于区分改名/移动与另一个文件替换。
ALTER TABLE files ADD COLUMN file_identity TEXT;
ALTER TABLE files ADD COLUMN identity_changed INTEGER NOT NULL DEFAULT 0 CHECK (identity_changed IN (0, 1));

CREATE INDEX IF NOT EXISTS ix_files_file_identity
    ON files(file_identity);
