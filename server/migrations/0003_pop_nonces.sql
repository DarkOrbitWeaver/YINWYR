CREATE TABLE IF NOT EXISTS pop_nonces (
    nonce_hash TEXT PRIMARY KEY CHECK (length(nonce_hash) = 64),
    expires_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_pop_nonces_expiry ON pop_nonces(expires_at);