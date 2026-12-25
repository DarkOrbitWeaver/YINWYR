-- Tracks failed Durable Object purges triggered by account deletion (op=8)
-- so retention sweeps can retry them with backoff until they succeed.
CREATE TABLE IF NOT EXISTS pending_purges (
    id INTEGER PRIMARY KEY AUTOINCREMENT,
    kind TEXT NOT NULL CHECK(kind IN ('intro', 'history', 'media', 'inbox', 'inbox_owner')),
    target_id TEXT NOT NULL,
    account_id TEXT NOT NULL,
    attempts INTEGER NOT NULL DEFAULT 0 CHECK(attempts >= 0),
    next_attempt_at INTEGER NOT NULL,
    created_at INTEGER NOT NULL,
    UNIQUE(kind, target_id)
);

CREATE INDEX IF NOT EXISTS idx_pending_purges_due
    ON pending_purges(next_attempt_at);
