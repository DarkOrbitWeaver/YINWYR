-- Service password credentials. Clients stretch the password locally and send a
-- 256-bit key; the Worker stores only a verifier for that key.
CREATE TABLE password_credentials (
    account_id TEXT PRIMARY KEY NOT NULL REFERENCES accounts(account_id),
    salt BLOB NOT NULL CHECK(length(salt) = 16),
    iterations INTEGER NOT NULL CHECK(iterations = 600000),
    verifier BLOB NOT NULL CHECK(length(verifier) = 32),
    updated_at INTEGER NOT NULL
);

CREATE TABLE linked_devices (
    device_id TEXT PRIMARY KEY NOT NULL REFERENCES devices(device_id),
    account_id TEXT NOT NULL REFERENCES accounts(account_id),
    control_digest TEXT NOT NULL CHECK(length(control_digest) = 96),
    created_at INTEGER NOT NULL
);

DROP TABLE passkeys;
DROP TABLE linked_credentials;
ALTER TABLE auth_failures RENAME TO password_limits;
ALTER TABLE password_limits RENAME COLUMN credential_id TO account_id;