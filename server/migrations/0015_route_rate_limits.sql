CREATE TABLE IF NOT EXISTS route_rate_limits (
    bucket_hash TEXT PRIMARY KEY NOT NULL,
    window_start INTEGER NOT NULL,
    attempt_count INTEGER NOT NULL CHECK(attempt_count >= 1)
);
