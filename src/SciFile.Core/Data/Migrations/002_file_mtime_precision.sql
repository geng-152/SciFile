-- Existing rows keep their whole-second baseline until the next observation.
ALTER TABLE files ADD COLUMN mtime_utc_ticks INTEGER;
