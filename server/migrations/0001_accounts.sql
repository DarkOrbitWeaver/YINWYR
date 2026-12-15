-- YINWYR D1 Directory & Admission Schema (yinwyr-accounts)
-- Stores opaque public keys, signed control logs, short-lived challenges/sessions, and KeyPackage claims.
-- Never stores message plaintext, history keys, or private packages.

CREATE TABLE IF NOT EXISTS accounts (
    account_id TEXT PRIMARY KEY,
    handle TEXT NOT NULL UNIQUE,
    recovery_pub BLOB NOT NULL,
    admin_pub BLOB NOT NULL,
    recovery_generation INTEGER NOT NULL,
    sequence INTEGER NOT NULL,
    head_digest TEXT NOT NULL,
    deletion_floor INTEGER NOT NULL DEFAULT 0,
    sync_generation INTEGER NOT NULL DEFAULT 0,
    sync_enabled INTEGER NOT NULL DEFAULT 0,
    is_retired INTEGER NOT NULL DEFAULT 0,
    updated_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS control_log (
    account_id TEXT NOT NULL,
    recovery_generation INTEGER NOT NULL,
    sequence INTEGER NOT NULL,
    digest TEXT NOT NULL,
    cose_bytes BLOB NOT NULL,
    created_at INTEGER NOT NULL,
    PRIMARY KEY (account_id, recovery_generation, sequence)
);

CREATE TABLE IF NOT EXISTS devices (
    device_id TEXT PRIMARY KEY,
    account_id TEXT NOT NULL,
    service_p256_pub BLOB NOT NULL,
    mls_pub BLOB NOT NULL,
    archive_pub BLOB NOT NULL,
    write_cap_hash TEXT NOT NULL,
    is_revoked INTEGER NOT NULL DEFAULT 0,
    added_at INTEGER NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_devices_account ON devices(account_id, is_revoked);

CREATE TABLE IF NOT EXISTS key_packages (
    package_ref TEXT PRIMARY KEY,
    device_id TEXT NOT NULL,
    account_id TEXT NOT NULL,
    package_bytes BLOB NOT NULL,
    expires_at INTEGER NOT NULL,
    claimed_by_request TEXT NULL,
    claimed_at INTEGER NULL
);

CREATE INDEX IF NOT EXISTS idx_kp_device_avail ON key_packages(device_id, claimed_at, expires_at);

CREATE TABLE IF NOT EXISTS challenges (
    challenge_id TEXT PRIMARY KEY,
    ceremony TEXT NOT NULL,
    account_id TEXT NULL,
    nonce BLOB NOT NULL,
    expires_at INTEGER NOT NULL,
    used INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS auth_failures (
    credential_id TEXT PRIMARY KEY,
    failure_count INTEGER NOT NULL,
    window_start INTEGER NOT NULL,
    locked_until INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS sessions (
    token_hash TEXT PRIMARY KEY,
    account_id TEXT NOT NULL,
    device_id TEXT NOT NULL,
    scope TEXT NOT NULL,
    expires_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS group_commits (
    group_id TEXT NOT NULL,
    parent_commitment TEXT NOT NULL,
    transition_digest TEXT NOT NULL,
    epoch INTEGER NOT NULL,
    payload BLOB NOT NULL,
    created_at INTEGER NOT NULL,
    PRIMARY KEY (group_id, parent_commitment)
);

CREATE TABLE IF NOT EXISTS daily_quotas (
    day_utc TEXT PRIMARY KEY,
    request_count INTEGER NOT NULL DEFAULT 0,
    write_count INTEGER NOT NULL DEFAULT 0
);
