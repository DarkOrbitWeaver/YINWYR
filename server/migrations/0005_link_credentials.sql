-- One credential enrollment for each approved new device identity.
CREATE TABLE linked_credentials (
    device_id TEXT PRIMARY KEY NOT NULL REFERENCES devices(device_id),
    account_id TEXT NOT NULL REFERENCES accounts(account_id),
    credential_hash TEXT NOT NULL UNIQUE CHECK(length(credential_hash)=64),
    control_digest TEXT NOT NULL CHECK(length(control_digest)=96),
    created_at INTEGER NOT NULL
);
