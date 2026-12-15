-- 009: 为有向衍生关系记录自动核对标识；既有记录默认 0，保留原核对进度。
ALTER TABLE object_derivations ADD COLUMN auto_acknowledged INTEGER NOT NULL DEFAULT 0 CHECK (auto_acknowledged IN (0, 1));
