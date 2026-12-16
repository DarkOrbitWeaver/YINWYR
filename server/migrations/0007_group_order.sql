-- Per-parent, exporter-derived opaque ordering slots. Do not store sender identity.
CREATE TABLE IF NOT EXISTS group_order_slots (
    slot_id TEXT PRIMARY KEY NOT NULL CHECK(length(slot_id)=64),
    capability_hash TEXT NOT NULL CHECK(length(capability_hash)=64),
    parent_digest TEXT NOT NULL CHECK(length(parent_digest)=96),
    request_id TEXT NOT NULL CHECK(length(request_id)=32),
    transition_digest TEXT NOT NULL CHECK(length(transition_digest)=96),
    payload BLOB NOT NULL,
    created_at INTEGER NOT NULL,
    expires_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS group_order_expiry ON group_order_slots(expires_at);
