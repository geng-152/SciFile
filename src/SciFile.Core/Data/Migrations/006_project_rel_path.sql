-- 项目文件夹化第一步：为文件记录保存项目内相对路径。
-- 打开项目副本、从备份恢复或整体搬家时按相对路径重建绝对位置；本迁移不删除 scan_roots，旧扫描流程移除时再处理。
ALTER TABLE files ADD COLUMN project_rel_path TEXT;

CREATE INDEX IF NOT EXISTS ix_files_project_rel_path
    ON files(project_rel_path);
