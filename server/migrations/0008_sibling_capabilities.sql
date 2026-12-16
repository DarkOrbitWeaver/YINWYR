-- Only same-account device relationships are visible in this scope.
ALTER TABLE mailbox_capabilities ADD COLUMN source_device_id TEXT NULL REFERENCES devices(device_id);
CREATE INDEX mailbox_capabilities_source ON mailbox_capabilities(source_device_id);
