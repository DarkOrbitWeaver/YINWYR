-- Adds dead-letter state and bounded error tracking to pending_purges
-- so permanently failing Durable Object purges stop retrying after max attempts
-- and surface cleanly to operators.
ALTER TABLE pending_purges ADD COLUMN dead_lettered INTEGER NOT NULL DEFAULT 0 CHECK(dead_lettered IN (0, 1));
ALTER TABLE pending_purges ADD COLUMN last_error TEXT NULL;
CREATE INDEX IF NOT EXISTS idx_pending_purges_active_due
    ON pending_purges(dead_lettered, next_attempt_at);
