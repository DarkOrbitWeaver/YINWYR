CREATE TABLE IF NOT EXISTS key_package_claim_limits (
    claimer_hash TEXT NOT NULL,
    target_device_id TEXT NOT NULL,
    day_utc TEXT NOT NULL,
    claim_count INTEGER NOT NULL,
    PRIMARY KEY (claimer_hash, target_device_id, day_utc)
);
