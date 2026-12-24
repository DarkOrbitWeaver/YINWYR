-- Short-lived (max 5-minute) end-to-end encrypted device-linking drop boxes.
-- Stores only opaque drop IDs, auth-token SHA-256 hashes, account/device scope for
-- authorization & retirement purge, and E2EE ciphertexts. Never stores pairing secrets
-- or plaintext link keys.
CREATE TABLE IF NOT EXISTS link_drops (
    box_id TEXT PRIMARY KEY NOT NULL CHECK(length(box_id) = 32),
    mode TEXT NOT NULL CHECK(mode IN ('offer', 'join')),
    auth_hash TEXT NOT NULL CHECK(length(auth_hash) = 64),
    account_id TEXT NULL CHECK(account_id IS NULL OR length(account_id) = 64),
    approving_device_id TEXT NULL CHECK(approving_device_id IS NULL OR length(approving_device_id) = 32),
    init_envelope BLOB NULL,
    request_envelope BLOB NULL,
    reply_envelope BLOB NULL,
    created_at INTEGER NOT NULL,
    expires_at INTEGER NOT NULL,
    failed_attempts INTEGER NOT NULL DEFAULT 0 CHECK(failed_attempts >= 0 AND failed_attempts <= 5),
    CONSTRAINT link_drops_ttl CHECK(expires_at > created_at AND expires_at - created_at <= 300)
);
CREATE INDEX IF NOT EXISTS idx_link_drops_expires ON link_drops(expires_at);
CREATE INDEX IF NOT EXISTS idx_link_drops_account ON link_drops(account_id);
CREATE INDEX IF NOT EXISTS idx_link_drops_approving_device ON link_drops(approving_device_id);
