namespace Yinwyr.Core.Tests;

// A vault exactly as release v0.1.0-beta.1 creates it: schema 11, the oldest version a released build wrote.
// SchemaSql is that release's sqlite_master, produced by running its EncryptedVault.OpenOrCreate on a new file.
// DataSql holds sample rows that were inserted into that vault, so every statement is valid for that schema.
// Regenerate both from the release that defines EncryptedVault.OldestSupportedSchemaVersion when it moves.
internal static class OldestSupportedVaultFixture
{
    internal const string Release = "v0.1.0-beta.1";
    internal const int SchemaVersion = 11;

    // A disposable test key. It protects nothing.
    internal const string KeyHex = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";

    internal const string SchemaSql = """
CREATE TABLE account_enrollment (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    service_origin TEXT NOT NULL,
    -- Kept for vault upgrades from older builds. New rows use an empty value.
    credential_id BLOB NOT NULL DEFAULT X'',
    password_salt BLOB NULL,
    password_iterations INTEGER NOT NULL DEFAULT 0,
    inbox_write_capability BLOB NOT NULL,
    is_confirmed INTEGER NOT NULL CHECK (is_confirmed IN (0, 1)),
    stay_signed_in INTEGER NOT NULL CHECK (stay_signed_in IN (0, 1))
);

CREATE TABLE account_meta (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    account_id BLOB NOT NULL,
    handle TEXT NOT NULL,
    display_name TEXT NOT NULL,
    own_device_id BLOB NOT NULL,
    is_approving_device INTEGER NOT NULL,
    service_p256_priv BLOB NOT NULL,
    service_p256_pub BLOB NOT NULL,
    mls_sig_priv BLOB NOT NULL,
    mls_sig_pub BLOB NOT NULL,
    archive_writer_priv BLOB NOT NULL,
    archive_writer_pub BLOB NOT NULL,
    wrapped_admin_priv BLOB NULL,
    head_digest BLOB NOT NULL,
    hw_recovery_gen INTEGER NOT NULL,
    hw_sequence INTEGER NOT NULL,
    hw_deletion_floor INTEGER NOT NULL,
    hw_witness_ts INTEGER NOT NULL,
    is_retired INTEGER NOT NULL,
    is_frozen INTEGER NOT NULL
);

CREATE TABLE call_media_key_contexts (
    call_id BLOB NOT NULL,
    group_id BLOB NOT NULL,
    epoch INTEGER NOT NULL,
    track INTEGER NOT NULL,
    sender_device_id BLOB NOT NULL,
    claimed_at INTEGER NOT NULL,
    PRIMARY KEY(call_id, group_id, epoch, track, sender_device_id)
);

CREATE TABLE chat_wallpaper_overrides (
    chat_id TEXT PRIMARY KEY REFERENCES conversations(chat_id) ON DELETE CASCADE,
    kind INTEGER NOT NULL CHECK (kind BETWEEN 0 AND 5),
    image BLOB NULL,
    CHECK ((kind = 5 AND image IS NOT NULL AND length(image) BETWEEN 4 AND 2097152)
        OR (kind <> 5 AND image IS NULL))
);

CREATE TABLE consumed_key_packages (
    ref_hex TEXT PRIMARY KEY,
    consumed_at INTEGER NOT NULL
);

CREATE TABLE contact_aliases (
    account_id BLOB PRIMARY KEY NOT NULL REFERENCES contacts(account_id) ON DELETE CASCADE,
    alias TEXT NOT NULL CHECK(length(alias) BETWEEN 1 AND 64)
);

CREATE TABLE contacts (
    account_id BLOB PRIMARY KEY,
    recovery_pub BLOB NOT NULL,
    handle TEXT NOT NULL,
    display_name TEXT NOT NULL,
    trust_state INTEGER NOT NULL,
    inbox_write_cap BLOB NULL,
    inbox_read_cap BLOB NULL,
    fingerprint TEXT NOT NULL,
    added_note TEXT NULL,
    is_friend INTEGER NOT NULL DEFAULT 1,
    is_new_person INTEGER NOT NULL DEFAULT 0,
    updated_at INTEGER NOT NULL
);

CREATE TABLE control_log (
    recovery_gen INTEGER NOT NULL,
    sequence INTEGER NOT NULL,
    digest BLOB NOT NULL,
    cose_bytes BLOB NOT NULL,
    PRIMARY KEY (recovery_gen, sequence)
);

CREATE TABLE conversations (
    chat_id TEXT PRIMARY KEY,
    peer_account_id BLOB NOT NULL,
    group_id_hex TEXT NOT NULL,
    is_pinned INTEGER NOT NULL DEFAULT 0,
    is_muted INTEGER NOT NULL DEFAULT 0,
    is_archived INTEGER NOT NULL DEFAULT 0,
    last_activity INTEGER NOT NULL,
    conversation_kind INTEGER NOT NULL DEFAULT 0 CHECK(conversation_kind IN(0,1,2))
, is_hidden_local INTEGER NOT NULL DEFAULT 0);

CREATE TABLE deleted_suppression (
    event_id TEXT PRIMARY KEY,
    chat_id TEXT NOT NULL,
    suppressed_at INTEGER NOT NULL
);

CREATE TABLE delivery_dedup (
    delivery_id_hex TEXT PRIMARY KEY,
    group_id_hex TEXT NOT NULL,
    received_at INTEGER NOT NULL
, digest BLOB NULL, status TEXT NOT NULL DEFAULT 'processed', sequence INTEGER NOT NULL DEFAULT 0);

CREATE TABLE devices (
    device_id BLOB PRIMARY KEY,
    label TEXT NOT NULL,
    service_pub BLOB NOT NULL,
    mls_pub BLOB NOT NULL,
    archive_pub BLOB NOT NULL,
    added_at INTEGER NOT NULL,
    is_approving INTEGER NOT NULL,
    pending_removal INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE direct_setup (
    peer_account_id BLOB PRIMARY KEY NOT NULL,
    request_bytes BLOB NOT NULL,
    package_init_private BLOB,
    package_leaf_private BLOB,
    response_bytes BLOB,
    completed INTEGER NOT NULL CHECK(completed IN (0,1)),
    FOREIGN KEY(peer_account_id) REFERENCES contacts(account_id)
);

CREATE TABLE download_cache_state (
    id INTEGER PRIMARY KEY CHECK(id=1),
    epoch INTEGER NOT NULL CHECK(epoch>=0),
    revision INTEGER NOT NULL CHECK(revision>=0)
);

CREATE TABLE draft_attachments (
    chat_id TEXT NOT NULL REFERENCES conversations(chat_id) ON DELETE CASCADE,
    attachment_id BLOB NOT NULL UNIQUE REFERENCES staged_attachments(id) ON DELETE CASCADE,
    PRIMARY KEY(chat_id,attachment_id)
);

CREATE TABLE drafts (
    chat_id TEXT PRIMARY KEY,
    draft_text TEXT NOT NULL,
    updated_at INTEGER NOT NULL,
    revision INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE event_reactions (
    event_id TEXT NOT NULL,
    author_account_id BLOB NOT NULL,
    reaction_text TEXT NOT NULL,
    updated_at INTEGER NOT NULL,
    mutation_id TEXT NOT NULL DEFAULT '',
    PRIMARY KEY (event_id, author_account_id)
);

CREATE TABLE events (
    event_id TEXT PRIMARY KEY,
    chat_id TEXT NOT NULL,
    author_account_id BLOB NOT NULL,
    author_device_id BLOB NOT NULL,
    logical_seq INTEGER NOT NULL,
    event_type TEXT NOT NULL,
    body_text TEXT NOT NULL,
    reply_to_id TEXT NULL,
    delivery_state INTEGER NOT NULL,
    created_at INTEGER NOT NULL,
    expires_at INTEGER NULL,
    is_unread INTEGER NOT NULL DEFAULT 0,
    is_deleted_local INTEGER NOT NULL DEFAULT 0
, edited_at INTEGER NULL, edit_order INTEGER NULL, edit_mutation_id TEXT NOT NULL DEFAULT '', is_withdrawn INTEGER NOT NULL DEFAULT 0);

CREATE TABLE group_leave_tombstones (
    chat_id TEXT NOT NULL,
    account_id BLOB NOT NULL CHECK(length(account_id)=32),
    revision INTEGER NOT NULL,
    PRIMARY KEY(chat_id, account_id)
);

CREATE TABLE group_members (
    chat_id TEXT NOT NULL,
    account_id BLOB NOT NULL,
    display_name TEXT NOT NULL,
    handle TEXT NOT NULL,
    role INTEGER NOT NULL DEFAULT 0,
    joined_at INTEGER NOT NULL,
    PRIMARY KEY(chat_id, account_id)
);

CREATE TABLE group_meta (
    chat_id TEXT PRIMARY KEY,
    title TEXT NOT NULL,
    created_by BLOB NOT NULL,
    revision INTEGER NOT NULL DEFAULT 1,
    created_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL
);

CREATE TABLE group_order_checkpoints (
    group_id_hex TEXT NOT NULL,
    parent_epoch INTEGER NOT NULL,
    parent_digest BLOB NOT NULL,
    transition_digest BLOB NOT NULL,
    request_id BLOB NOT NULL,
    PRIMARY KEY(group_id_hex,parent_epoch)
);

CREATE TABLE inbox_state (
    device_id BLOB PRIMARY KEY,
    last_acked_seq INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE issued_mailbox_capabilities (
    peer_account_id BLOB PRIMARY KEY NOT NULL REFERENCES contacts(account_id) ON DELETE CASCADE,
    capability_id BLOB NOT NULL UNIQUE,
    generation INTEGER NOT NULL,
    capability BLOB NOT NULL,
    is_active INTEGER NOT NULL CHECK(is_active IN(0,1)),
    is_confirmed INTEGER NOT NULL CHECK(is_confirmed IN(0,1))
);

CREATE TABLE issued_mailbox_peer_generations (
    peer_account_id BLOB PRIMARY KEY NOT NULL REFERENCES issued_mailbox_capabilities(peer_account_id) ON DELETE CASCADE,
    peer_generation INTEGER NOT NULL
);

CREATE TABLE issued_sibling_capabilities (
    source_device_id BLOB PRIMARY KEY NOT NULL,
    recovery_generation INTEGER NOT NULL,
    capability_id BLOB NOT NULL UNIQUE,
    generation INTEGER NOT NULL,
    capability BLOB NOT NULL,
    is_confirmed INTEGER NOT NULL CHECK(is_confirmed IN(0,1))
);

CREATE TABLE linked_enrollment (
    id INTEGER PRIMARY KEY CHECK (id=1),
    admission_digest BLOB NOT NULL,
    package_bytes BLOB NOT NULL,
    package_init_private BLOB NOT NULL,
    package_leaf_private BLOB NOT NULL,
    FOREIGN KEY (id) REFERENCES account_enrollment(id) ON DELETE CASCADE
);

CREATE TABLE local_appearance (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    text_percent INTEGER NOT NULL CHECK (text_percent IN (100, 115, 130)),
    enter_to_send INTEGER NOT NULL CHECK (enter_to_send IN (0, 1)),
    reduce_motion INTEGER NOT NULL CHECK (reduce_motion IN (0, 1)),
    theme TEXT NOT NULL DEFAULT 'dark' CHECK (theme IN ('dark', 'snow'))
);

CREATE TABLE local_chat_wallpaper (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    kind INTEGER NOT NULL CHECK (kind BETWEEN 0 AND 5),
    image BLOB NULL,
    CHECK ((kind = 5 AND image IS NOT NULL AND length(image) BETWEEN 4 AND 2097152)
        OR (kind <> 5 AND image IS NULL))
);

CREATE TABLE local_notifications (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    enabled INTEGER NOT NULL,
    sound INTEGER NOT NULL,
    show_previews INTEGER NOT NULL DEFAULT 1 CHECK (show_previews IN (0, 1))
);

CREATE TABLE local_privacy (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    lock_mode INTEGER NOT NULL CHECK (lock_mode IN (0, 1, 2)),
    pin_hash BLOB NULL,
    pin_salt BLOB NULL,
    pin_iterations INTEGER NOT NULL DEFAULT 0,
    screen_protection INTEGER NOT NULL DEFAULT 0 CHECK (screen_protection IN (0, 1)),
    verify_downloads INTEGER NOT NULL DEFAULT 0 CHECK (verify_downloads IN (0, 1)),
    clean_media_metadata INTEGER NOT NULL DEFAULT 1 CHECK (clean_media_metadata IN (0, 1)),
    pin_failures INTEGER NOT NULL DEFAULT 0,
    show_account_name_on_lock_screen INTEGER NOT NULL DEFAULT 0 CHECK (show_account_name_on_lock_screen IN (0, 1))
, online_status_visibility INTEGER NOT NULL DEFAULT 0 CHECK (online_status_visibility IN (0, 1, 2)), show_typing_indicators INTEGER NOT NULL DEFAULT 1 CHECK (show_typing_indicators IN (0, 1)), show_group_typing_indicators INTEGER NOT NULL DEFAULT 0 CHECK (show_group_typing_indicators IN (0, 1)));

CREATE TABLE local_profile (
    id INTEGER PRIMARY KEY CHECK (id = 1),
    display_name_override TEXT NULL,
    avatar_image BLOB NULL CHECK (avatar_image IS NULL OR length(avatar_image) <= 1048576),
    profile_visibility INTEGER NOT NULL DEFAULT 0 CHECK (profile_visibility IN (0, 1, 2))
, profile_revision INTEGER NOT NULL DEFAULT 0);

CREATE TABLE local_stickers (
    id BLOB PRIMARY KEY NOT NULL CHECK(length(id) = 16),
    name TEXT NOT NULL,
    png BLOB NOT NULL CHECK(length(png) BETWEEN 45 AND 524288),
    favorite INTEGER NOT NULL DEFAULT 0 CHECK(favorite IN (0,1)),
    last_used INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE message_attachment_chunks (
    event_id TEXT NOT NULL REFERENCES message_attachments(event_id) ON DELETE CASCADE,
    chunk_index INTEGER NOT NULL CHECK(chunk_index BETWEEN 0 AND 31),
    ciphertext BLOB NOT NULL CHECK(length(ciphertext) BETWEEN 17 AND 262160),
    PRIMARY KEY (event_id, chunk_index)
);

CREATE TABLE message_attachments (
    event_id TEXT PRIMARY KEY REFERENCES events(event_id) ON DELETE CASCADE,
    group_id BLOB NOT NULL CHECK(length(group_id) = 32),
    manifest BLOB NOT NULL,
    file_name TEXT NOT NULL,
    file_kind INTEGER NOT NULL,
    byte_count INTEGER NOT NULL,
    caption TEXT NULL,
    upload_deleted INTEGER NOT NULL DEFAULT 0
, album_id BLOB NULL, album_index INTEGER NULL, album_count INTEGER NULL);

CREATE TABLE message_edit_drafts (
    event_id TEXT PRIMARY KEY REFERENCES events(event_id) ON DELETE CASCADE,
    chat_id TEXT NOT NULL,
    body_text TEXT NOT NULL,
    revision_order INTEGER NOT NULL,
    revision_id TEXT NOT NULL
);

CREATE TABLE mls_groups (
    group_id_hex TEXT PRIMARY KEY,
    epoch INTEGER NOT NULL,
    state_blob BLOB NOT NULL,
    sent_since_update INTEGER NOT NULL DEFAULT 0,
    last_update_at INTEGER NOT NULL,
    updated_at INTEGER NOT NULL,
    saved_key_count INTEGER NOT NULL DEFAULT 0 CHECK (saved_key_count >= 0 AND saved_key_count <= 512)
);

CREATE TABLE mls_previous_epochs (
    group_id_hex TEXT PRIMARY KEY NOT NULL REFERENCES mls_groups(group_id_hex) ON DELETE CASCADE,
    epoch INTEGER NOT NULL CHECK (epoch >= 0),
    cipher_suite INTEGER NOT NULL,
    parent_digest BLOB NOT NULL CHECK (length(parent_digest) = 48),
    successor_digest BLOB NOT NULL CHECK (length(successor_digest) = 48),
    retained_at INTEGER NOT NULL CHECK (retained_at >= 0),
    expires_at INTEGER NOT NULL CHECK (expires_at > retained_at AND expires_at - retained_at <= 86400),
    last_seen_at INTEGER NOT NULL CHECK (last_seen_at >= retained_at),
    saved_key_count INTEGER NOT NULL CHECK (saved_key_count >= 0 AND saved_key_count <= 512),
    state_blob BLOB NOT NULL CHECK (length(state_blob) > 0 AND length(state_blob) <= 262144)
);

CREATE TABLE ordered_group_welcomes (
    group_id_hex TEXT NOT NULL,
    authorization_digest BLOB NOT NULL,
    request_id BLOB NOT NULL,
    transition_digest BLOB NOT NULL,
    signed_welcome BLOB NOT NULL,
    is_committed INTEGER NOT NULL CHECK(is_committed IN(0,1)),
    PRIMARY KEY(group_id_hex,authorization_digest)
);

CREATE TABLE outbox_attempts (
    attempt_id TEXT PRIMARY KEY,
    event_id TEXT NOT NULL,
    group_id BLOB NOT NULL,
    target_device_id BLOB NOT NULL,
    delivery_id BLOB NOT NULL,
    sealed_bytes BLOB NOT NULL,
    payload_digest BLOB NOT NULL,
    attempt_count INTEGER NOT NULL,
    next_retry_at INTEGER NOT NULL,
    status TEXT NOT NULL
, is_sibling INTEGER NOT NULL DEFAULT 0 CHECK(is_sibling IN(0,1)));

CREATE TABLE outgoing_introductions (
    peer_account_id BLOB PRIMARY KEY NOT NULL REFERENCES contacts(account_id) ON DELETE CASCADE,
    delivery_id BLOB NOT NULL,
    record BLOB NULL,
    retry_at INTEGER NOT NULL,
    grant_only INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE owner_grant_outbox (
    target_device_id BLOB PRIMARY KEY NOT NULL,
    group_id BLOB NOT NULL,
    epoch INTEGER NOT NULL,
    capability_id BLOB NOT NULL,
    capability_generation INTEGER NOT NULL,
    delivery_id BLOB NOT NULL,
    ciphertext BLOB NOT NULL,
    digest BLOB NOT NULL,
    expires_at INTEGER NOT NULL,
    accepted INTEGER NOT NULL CHECK(accepted IN(0,1))
);

CREATE TABLE owner_group_bootstrap (
    group_id_hex TEXT PRIMARY KEY NOT NULL,
    admission_digest BLOB NOT NULL,
    signed_welcome BLOB NOT NULL
);

CREATE TABLE peer_authority (
    account_id BLOB PRIMARY KEY NOT NULL REFERENCES contacts(account_id) ON DELETE CASCADE,
    head_digest BLOB NOT NULL,
    recovery_generation INTEGER NOT NULL,
    sequence INTEGER NOT NULL,
    deletion_floor INTEGER NOT NULL,
    witness_timestamp INTEGER NOT NULL
);

CREATE TABLE peer_control_log (
    account_id BLOB NOT NULL REFERENCES peer_authority(account_id) ON DELETE CASCADE,
    position INTEGER NOT NULL,
    record BLOB NOT NULL,
    PRIMARY KEY(account_id,position)
);

CREATE TABLE peer_profiles (
    account_id BLOB PRIMARY KEY,
    revision INTEGER NOT NULL DEFAULT 0,
    display_name TEXT NULL,
    avatar_bytes BLOB NULL,
    avatar_sha256 BLOB NULL,
    visibility INTEGER NOT NULL DEFAULT 0 CHECK (visibility IN (0, 1, 2)),
    updated_at INTEGER NOT NULL DEFAULT 0
);

CREATE TABLE pending_approvals (
    request_hash BLOB PRIMARY KEY NOT NULL,
    signed_record BLOB NOT NULL,
    approval_return BLOB NOT NULL
);

CREATE TABLE pending_attachment_sends (
    event_id TEXT PRIMARY KEY,
    chat_id TEXT NOT NULL,
    peer_account_id BLOB NOT NULL,
    attachment_id BLOB NOT NULL UNIQUE REFERENCES staged_attachments(id) ON DELETE CASCADE,
    created_at INTEGER NOT NULL,
    logical_seq INTEGER NOT NULL,
    delivery_state INTEGER NOT NULL,
    reason TEXT NULL
);

CREATE TABLE pending_document_task (
    slot INTEGER PRIMARY KEY CHECK(slot = 1),
    id BLOB NOT NULL CHECK(length(id) = 16),
    kind INTEGER NOT NULL CHECK(kind BETWEEN 0 AND 2),
    chat_id TEXT NULL,
    event_id TEXT NULL,
    expires_at INTEGER NOT NULL
);

CREATE TABLE pending_group_advances (
    group_id_hex TEXT PRIMARY KEY NOT NULL,
    parent_epoch INTEGER NOT NULL,
    parent_digest BLOB NOT NULL,
    own_head BLOB NOT NULL,
    peer_head BLOB,
    request_id BLOB NOT NULL,
    transition_digest BLOB NOT NULL,
    commit_bytes BLOB NOT NULL,
    next_snapshot BLOB NOT NULL
);

CREATE TABLE pending_group_sends (
    queue_id TEXT PRIMARY KEY,
    chat_id TEXT NOT NULL,
    target_account_id BLOB NOT NULL,
    event_kind INTEGER NOT NULL,
    payload BLOB NOT NULL,
    created_at INTEGER NOT NULL,
    attempts INTEGER NOT NULL DEFAULT 0,
    next_retry_at INTEGER NOT NULL
);

CREATE TABLE pending_link (
    id INTEGER PRIMARY KEY CHECK (id=1),
    service_origin TEXT NOT NULL,
    request_bytes BLOB NOT NULL,
    service_private BLOB NOT NULL,
    mls_private BLOB NOT NULL,
    archive_private BLOB NOT NULL,
    mailbox_capability BLOB NOT NULL,
    package_init_private BLOB NOT NULL,
    package_leaf_private BLOB NOT NULL,
    approval_return BLOB NULL
);

CREATE TABLE pending_message_controls (
    chat_id TEXT NOT NULL,
    target_id TEXT NOT NULL,
    author_id BLOB NOT NULL CHECK(length(author_id)=32),
    kind INTEGER NOT NULL CHECK(kind IN (2,3,4)),
    body_text TEXT NOT NULL,
    control_order INTEGER NOT NULL,
    mutation_id TEXT NOT NULL,
    created_at INTEGER NOT NULL,
    PRIMARY KEY(chat_id,target_id,author_id,kind)
);

CREATE TABLE pending_retirement (
    account_id BLOB PRIMARY KEY,
    floor INTEGER NOT NULL,
    signed_control BLOB NOT NULL
);

CREATE TABLE pending_revocations (
    device_id BLOB PRIMARY KEY NOT NULL,
    signed_record BLOB NOT NULL
);

CREATE TABLE pending_text_sends (
    event_id TEXT PRIMARY KEY,
    chat_id TEXT NOT NULL,
    peer_account_id BLOB NOT NULL,
    body_text TEXT NOT NULL,
    reply_to_id TEXT NULL,
    created_at INTEGER NOT NULL,
    logical_seq INTEGER NOT NULL,
    delivery_state INTEGER NOT NULL,
    reason TEXT NULL
);

CREATE TABLE receive_gaps (
    gap_id INTEGER PRIMARY KEY AUTOINCREMENT,
    group_id_hex TEXT NOT NULL,
    epoch INTEGER NOT NULL CHECK (epoch >= 0),
    sender_leaf INTEGER NOT NULL DEFAULT -1,
    kind TEXT NOT NULL,
    from_generation INTEGER NULL,
    to_generation INTEGER NULL,
    missing_count INTEGER NOT NULL CHECK (missing_count >= 0),
    requires_rejoin INTEGER NOT NULL DEFAULT 0 CHECK (requires_rejoin IN (0, 1)),
    is_authenticated INTEGER NOT NULL DEFAULT 0 CHECK (is_authenticated IN (0, 1)),
    is_resolved INTEGER NOT NULL DEFAULT 0 CHECK (is_resolved IN (0, 1)),
    first_seen_at INTEGER NOT NULL,
    last_seen_at INTEGER NOT NULL,
    UNIQUE (group_id_hex, epoch, sender_leaf, kind)
);

CREATE TABLE received_mailbox_capabilities (
    peer_account_id BLOB NOT NULL REFERENCES contacts(account_id) ON DELETE CASCADE,
    peer_device_id BLOB NOT NULL,
    capability_id BLOB NOT NULL,
    generation INTEGER NOT NULL,
    recovery_generation INTEGER NOT NULL,
    capability BLOB NOT NULL,
    grant_digest BLOB NOT NULL,
    PRIMARY KEY(peer_account_id,peer_device_id),
    UNIQUE(capability)
);

CREATE TABLE received_sibling_capabilities (
    target_device_id BLOB PRIMARY KEY NOT NULL,
    recovery_generation INTEGER NOT NULL,
    capability_id BLOB NOT NULL,
    generation INTEGER NOT NULL,
    capability BLOB NOT NULL UNIQUE
);

CREATE TABLE staged_attachment_chunks (
    attachment_id BLOB NOT NULL REFERENCES staged_attachments(id) ON DELETE CASCADE,
    chunk_index INTEGER NOT NULL CHECK(chunk_index BETWEEN 0 AND 31),
    key BLOB NOT NULL CHECK(length(key) = 32),
    nonce BLOB NOT NULL CHECK(length(nonce) = 12),
    digest BLOB NOT NULL CHECK(length(digest) = 48),
    ciphertext BLOB NOT NULL CHECK(length(ciphertext) BETWEEN 17 AND 262160),
    PRIMARY KEY (attachment_id, chunk_index)
);

CREATE TABLE staged_attachments (
    id BLOB PRIMARY KEY NOT NULL CHECK(length(id) = 16),
    group_id BLOB NOT NULL CHECK(length(group_id) = 32),
    byte_count INTEGER NOT NULL CHECK(byte_count BETWEEN 1 AND 8388608),
    file_name TEXT NULL,
    file_kind INTEGER NULL,
    caption TEXT NULL,
    is_pasted_text INTEGER NOT NULL DEFAULT 0 CHECK(is_pasted_text IN (0,1)),
    is_forward INTEGER NOT NULL DEFAULT 0 CHECK(is_forward IN (0,1))
, album_id BLOB NULL, album_index INTEGER NULL, album_count INTEGER NULL);

CREATE TABLE sync_state (
    account_id BLOB PRIMARY KEY,
    enabled INTEGER NOT NULL,
    current_generation INTEGER NOT NULL,
    deletion_floor INTEGER NOT NULL,
    writer_sequence INTEGER NOT NULL,
    head_digest BLOB NULL,
    history_key BLOB NULL,
    last_checkpoint_at INTEGER NOT NULL,
    bytes_used INTEGER NOT NULL
);

CREATE TABLE unsupported_events (
    delivery_id_hex TEXT PRIMARY KEY NOT NULL,
    group_id_hex TEXT NOT NULL,
    chat_id TEXT NOT NULL,
    epoch INTEGER NOT NULL CHECK (epoch >= 0),
    sender_device_id BLOB NOT NULL CHECK (length(sender_device_id) = 16),
    event_id TEXT NULL,
    event_kind INTEGER NULL,
    reason TEXT NOT NULL,
    received_at INTEGER NOT NULL
);

CREATE TABLE uploaded_key_packages (
    ref_hex TEXT PRIMARY KEY NOT NULL,
    init_private BLOB NOT NULL,
    leaf_private BLOB NOT NULL,
    created_at INTEGER NOT NULL,
    checked_at INTEGER NOT NULL DEFAULT 0
);

CREATE INDEX idx_events_chat_cursor ON events(chat_id, created_at, logical_seq, event_id);

CREATE INDEX idx_events_receipts ON events(chat_id) WHERE event_type = 'receipt';

CREATE INDEX idx_group_members_chat ON group_members(chat_id);

CREATE INDEX idx_message_attachment_album ON message_attachments(album_id) WHERE album_id IS NOT NULL;

CREATE INDEX idx_outbox_attempts_event ON outbox_attempts(event_id);

CREATE INDEX idx_pending_attachment_chat
    ON pending_attachment_sends(chat_id, created_at, logical_seq, event_id);

CREATE INDEX idx_pending_group_sends_due ON pending_group_sends(next_retry_at);

CREATE INDEX idx_pending_text_chat ON pending_text_sends(chat_id, created_at, logical_seq, event_id);

CREATE INDEX idx_unsupported_events_group ON unsupported_events(group_id_hex, received_at, delivery_id_hex);

CREATE TRIGGER remove_deleted_attachment
AFTER UPDATE OF is_withdrawn, is_deleted_local ON events
WHEN NEW.is_withdrawn <> 0 OR NEW.is_deleted_local <> 0
BEGIN
    DELETE FROM message_attachments WHERE event_id = NEW.event_id;
END;

CREATE TRIGGER remove_unavailable_edit_draft
    AFTER UPDATE OF is_withdrawn,is_deleted_local ON events
    WHEN NEW.is_withdrawn<>0 OR NEW.is_deleted_local<>0
    BEGIN DELETE FROM message_edit_drafts WHERE event_id=NEW.event_id; END;

CREATE TRIGGER track_download_cache_removal AFTER DELETE ON message_attachment_chunks
BEGIN
    UPDATE download_cache_state SET revision=revision+1 WHERE id=1;
END;
""";

    internal const string DataSql = """
INSERT INTO account_meta(id, account_id, handle, display_name, own_device_id, is_approving_device,
    service_p256_priv, service_p256_pub, mls_sig_priv, mls_sig_pub, archive_writer_priv, archive_writer_pub,
    wrapped_admin_priv, head_digest, hw_recovery_gen, hw_sequence, hw_deletion_floor, hw_witness_ts, is_retired, is_frozen)
VALUES(1, unhex(replace(hex(zeroblob(32)),'00','A1')), 'fixture.owner', 'Fixture Owner', unhex(replace(hex(zeroblob(16)),'00','D1')), 1,
    unhex(replace(hex(zeroblob(32)),'00','11')), unhex(replace(hex(zeroblob(65)),'00','12')), unhex(replace(hex(zeroblob(32)),'00','13')), unhex(replace(hex(zeroblob(1312)),'00','14')), unhex(replace(hex(zeroblob(32)),'00','15')), unhex(replace(hex(zeroblob(1312)),'00','16')),
    unhex(replace(hex(zeroblob(64)),'00','17')), unhex(replace(hex(zeroblob(48)),'00','18')), 1, 4, 0, 1766000000, 0, 0);
INSERT INTO devices(device_id, label, service_pub, mls_pub, archive_pub, added_at, is_approving, pending_removal) VALUES
    (unhex(replace(hex(zeroblob(16)),'00','D1')), 'Fixture desktop', unhex(replace(hex(zeroblob(65)),'00','12')), unhex(replace(hex(zeroblob(1312)),'00','14')), unhex(replace(hex(zeroblob(1312)),'00','16')), 1766000000, 1, 0),
    (unhex(replace(hex(zeroblob(16)),'00','D2')), 'Fixture phone', unhex(replace(hex(zeroblob(65)),'00','22')), unhex(replace(hex(zeroblob(1312)),'00','24')), unhex(replace(hex(zeroblob(1312)),'00','26')), 1766000100, 0, 0);
INSERT INTO contacts(account_id, recovery_pub, handle, display_name, trust_state, inbox_write_cap, inbox_read_cap,
    fingerprint, added_note, is_friend, is_new_person, updated_at)
VALUES(unhex(replace(hex(zeroblob(32)),'00','B2')), unhex(replace(hex(zeroblob(1312)),'00','31')), 'fixture.peer', 'Fixture Peer', 1, NULL, NULL,
    'fixture-fingerprint', 'met at the fixture', 1, 0, 1766000200);
INSERT INTO conversations(chat_id, peer_account_id, group_id_hex, is_pinned, is_muted, is_archived, last_activity)
VALUES('C0FFEE5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A', unhex(replace(hex(zeroblob(32)),'00','B2')), 'C0FFEE5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A', 1, 0, 0, 1766000300);
INSERT INTO events(event_id, chat_id, author_account_id, author_device_id, logical_seq, event_type, body_text,
    reply_to_id, delivery_state, created_at, expires_at, is_unread, is_deleted_local) VALUES
    ('fixture-e1', 'C0FFEE5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A', unhex(replace(hex(zeroblob(32)),'00','B2')), unhex(replace(hex(zeroblob(16)),'00','D9')), 1, 'text', 'hello from the oldest supported version', NULL, 2, 1766000301, NULL, 1, 0),
    ('fixture-e2', 'C0FFEE5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A', unhex(replace(hex(zeroblob(32)),'00','A1')), unhex(replace(hex(zeroblob(16)),'00','D1')), 2, 'text', 'reply written before the upgrade', 'fixture-e1', 2, 1766000302, NULL, 0, 0),
    ('fixture-e3', 'C0FFEE5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A', unhex(replace(hex(zeroblob(32)),'00','A1')), unhex(replace(hex(zeroblob(16)),'00','D1')), 3, 'text', '', NULL, 2, 1766000303, NULL, 0, 0);
INSERT INTO message_attachments(event_id, group_id, manifest, file_name, file_kind, byte_count, caption)
VALUES('fixture-e3', unhex(replace(hex(zeroblob(32)),'00','C3')), unhex(replace(hex(zeroblob(96)),'00','41')), 'fixture.pdf', 1, 4096, 'a caption that must survive');
INSERT INTO drafts(chat_id, draft_text, updated_at, revision)
VALUES('C0FFEE5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A', 'an unsent draft that must survive', 1766000400, 7);
INSERT INTO pending_text_sends(event_id, chat_id, peer_account_id, body_text, reply_to_id, created_at, logical_seq, delivery_state, reason)
VALUES('fixture-p1', 'C0FFEE5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A', unhex(replace(hex(zeroblob(32)),'00','B2')), 'queued while offline', NULL, 1766000500, 4, 0, NULL);
INSERT OR REPLACE INTO local_appearance(id, text_percent, enter_to_send, reduce_motion, theme) VALUES(1, 115, 0, 1, 'snow');
INSERT OR REPLACE INTO local_notifications(id, enabled, sound, show_previews) VALUES(1, 1, 0, 0);
INSERT OR REPLACE INTO local_privacy(id, lock_mode, pin_hash, pin_salt, pin_iterations, screen_protection,
    verify_downloads, clean_media_metadata, pin_failures, show_account_name_on_lock_screen)
VALUES(1, 1, unhex(replace(hex(zeroblob(32)),'00','51')), unhex(replace(hex(zeroblob(16)),'00','52')), 600000, 1, 1, 1, 2, 1);
INSERT OR REPLACE INTO local_profile(id, display_name_override, profile_visibility) VALUES(1, 'Fixture display name', 1);
INSERT INTO mls_groups(group_id_hex, epoch, state_blob, sent_since_update, last_update_at, updated_at)
VALUES('C0FFEE5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A5A', 5, unhex(replace(hex(zeroblob(512)),'00','61')), 3, 1766000250, 1766000300);
INSERT INTO sync_state(account_id, enabled, current_generation, deletion_floor, writer_sequence, head_digest, history_key, last_checkpoint_at, bytes_used)
VALUES(unhex(replace(hex(zeroblob(32)),'00','A1')), 1, 2, 1, 3, unhex(replace(hex(zeroblob(48)),'00','71')), unhex(replace(hex(zeroblob(32)),'00','72')), 1766000600, 4096);
""";
}
