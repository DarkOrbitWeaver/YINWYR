-- Short-lived call rendezvous and SFU session binding. The Worker never sees
-- media keys or frames; SFU secrets remain server-side.
CREATE TABLE IF NOT EXISTS call_sessions (
    call_id TEXT PRIMARY KEY NOT NULL CHECK(length(call_id) = 64),
    context_hash TEXT NOT NULL CHECK(length(context_hash) = 64),
    initiator_account_id TEXT NOT NULL,
    initiator_device_id TEXT NOT NULL,
    state TEXT NOT NULL CHECK(state IN ('ringing','active','ended')),
    created_at INTEGER NOT NULL,
    expires_at INTEGER NOT NULL,
    ended_at INTEGER NULL
);

CREATE INDEX IF NOT EXISTS idx_call_sessions_expiry ON call_sessions(state, expires_at);

CREATE TABLE IF NOT EXISTS call_members (
    call_id TEXT NOT NULL REFERENCES call_sessions(call_id) ON DELETE CASCADE,
    account_id TEXT NOT NULL,
    role TEXT NOT NULL CHECK(role IN ('initiator','invitee')),
    state TEXT NOT NULL CHECK(state IN ('invited','joined','declined','left')),
    device_id TEXT NULL,
    sfu_session_id TEXT NULL,
    sfu_receive_session_id TEXT NULL,
    joined_at INTEGER NULL,
    updated_at INTEGER NOT NULL,
    PRIMARY KEY(call_id, account_id)
);

CREATE INDEX IF NOT EXISTS idx_call_members_account ON call_members(account_id, state);

CREATE TABLE IF NOT EXISTS call_tracks (
    call_id TEXT NOT NULL,
    device_id TEXT NOT NULL,
    track_kind INTEGER NOT NULL CHECK(track_kind IN (1,2,3)),
    track_name TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    PRIMARY KEY(call_id, device_id, track_kind)
);
