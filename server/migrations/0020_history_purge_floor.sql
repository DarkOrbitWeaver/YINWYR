ALTER TABLE pending_purges ADD COLUMN history_floor INTEGER
    CHECK(history_floor IS NULL OR (kind = 'history' AND history_floor >= 0));
