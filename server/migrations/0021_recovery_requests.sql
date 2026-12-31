CREATE TABLE recovery_requests (
  account_id TEXT PRIMARY KEY NOT NULL REFERENCES accounts(account_id) ON DELETE CASCADE,
  request_id TEXT NOT NULL UNIQUE,
  predecessor TEXT NOT NULL,
  binding BLOB NOT NULL,
  ready_at INTEGER NOT NULL CHECK (ready_at >= 0),
  rejected_at INTEGER CHECK (rejected_at >= 0)
);
