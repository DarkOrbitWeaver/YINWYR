-- Per-kind SFU session pairs for camera and screen tracks. Audio keeps using
-- call_members. A stopped track clears publish_session_id while the receive
-- session stays usable for the other participant's media.
CREATE TABLE IF NOT EXISTS call_track_sessions (
    call_id TEXT NOT NULL,
    account_id TEXT NOT NULL,
    device_id TEXT NOT NULL,
    track_kind INTEGER NOT NULL CHECK(track_kind IN (2, 3)),
    publish_session_id TEXT NULL,
    receive_session_id TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL,
    PRIMARY KEY(call_id, device_id, track_kind)
);

CREATE INDEX IF NOT EXISTS idx_call_track_sessions_member
    ON call_track_sessions(call_id, account_id, device_id);