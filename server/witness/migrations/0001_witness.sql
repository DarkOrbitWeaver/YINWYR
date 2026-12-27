CREATE TABLE IF NOT EXISTS witness_heads (
  account_id TEXT PRIMARY KEY,
  recovery_generation INTEGER NOT NULL,
  sequence INTEGER NOT NULL,
  head_digest TEXT NOT NULL,
  deletion_floor INTEGER NOT NULL,
  is_retired INTEGER NOT NULL DEFAULT 0,
  updated_at INTEGER NOT NULL
);
