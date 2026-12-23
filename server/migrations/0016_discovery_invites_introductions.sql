-- Discovery privacy (signed control record op 10 mirrors this column),
-- released-handle cooldown, invite IDs (hash only), and per-sender daily
-- new-recipient introduction counting (hashed ids only).
ALTER TABLE accounts ADD COLUMN discovery_mode INTEGER NOT NULL DEFAULT 0;

CREATE TABLE IF NOT EXISTS released_handles (
    handle TEXT PRIMARY KEY NOT NULL,
    released_at INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS invite_codes (
    invite_hash TEXT PRIMARY KEY NOT NULL CHECK(length(invite_hash) = 64),
    account_id TEXT NOT NULL,
    expires_at INTEGER NOT NULL,
    max_uses INTEGER NOT NULL CHECK(max_uses >= 1),
    uses INTEGER NOT NULL DEFAULT 0,
    created_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_invite_codes_expiry ON invite_codes(expires_at);

CREATE TABLE IF NOT EXISTS intro_recipients (
    sender_hash TEXT NOT NULL,
    recipient_hash TEXT NOT NULL,
    contacted_on TEXT NOT NULL,
    PRIMARY KEY (sender_hash, recipient_hash, contacted_on)
);
