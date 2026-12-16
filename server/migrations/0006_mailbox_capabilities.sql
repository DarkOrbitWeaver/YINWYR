-- Opaque recipient-owned relationship slots. No peer identity is stored.
CREATE TABLE mailbox_capabilities (
    device_id TEXT NOT NULL REFERENCES devices(device_id),
    capability_id TEXT NOT NULL CHECK(length(capability_id)=32),
    generation INTEGER NOT NULL CHECK(generation>=1),
    capability_hash TEXT NOT NULL UNIQUE CHECK(length(capability_hash)=64),
    is_active INTEGER NOT NULL CHECK(is_active IN(0,1)),
    PRIMARY KEY(device_id,capability_id)
);
CREATE INDEX mailbox_capabilities_device ON mailbox_capabilities(device_id,is_active);
