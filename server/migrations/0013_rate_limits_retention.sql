-- Durable auth-start rate limits and stale-row retention (audit H2 and M3).
-- network_start_limits is keyed by a SHA-256 hash of the client bucket.
-- Raw client addresses are not stored; hashes remain pseudonymous/correlatable.
CREATE TABLE IF NOT EXISTS network_start_limits (
    bucket_hash TEXT PRIMARY KEY CHECK(length(bucket_hash) = 64),
    window_start INTEGER NOT NULL,
    attempt_count INTEGER NOT NULL CHECK(attempt_count BETWEEN 1 AND 30)
);
CREATE INDEX IF NOT EXISTS idx_network_start_limits_window ON network_start_limits(window_start);

CREATE TABLE IF NOT EXISTS retention_state (
    id INTEGER PRIMARY KEY CHECK(id = 1),
    last_sweep_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_challenges_expiry ON challenges(expires_at);
CREATE INDEX IF NOT EXISTS idx_key_packages_expiry ON key_packages(expires_at);
CREATE INDEX IF NOT EXISTS idx_password_limits_stale ON password_limits(locked_until, window_start);
