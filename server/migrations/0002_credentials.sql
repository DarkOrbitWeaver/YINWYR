-- Only a verified registration ceremony may populate this table.
CREATE TABLE passkeys (
    credential_hash TEXT PRIMARY KEY CHECK (length(credential_hash) = 64),
    account_id TEXT NOT NULL REFERENCES accounts(account_id),
    public_key BLOB NOT NULL CHECK (length(public_key) = 65),
    revoked INTEGER NOT NULL DEFAULT 0 CHECK (revoked IN (0, 1))
);
CREATE INDEX passkeys_by_account ON passkeys(account_id);
DELETE FROM sessions;
DELETE FROM challenges;
