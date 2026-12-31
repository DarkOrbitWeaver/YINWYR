using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Yinwyr.Core.Storage;

// Single-writer SQLite3 Multiple Ciphers (SQLCipher v4) local encrypted vault.
// Fails closed on missing/wrong key or codec error; never opens a plaintext fallback.
public sealed partial class EncryptedVault : IDisposable
{
    // 6 = add encrypted, device-local profile overrides.
    // 5 = first messages wait in pending_text_sends, outgoing_introductions
    // replaces introduction_outbox and pending contact links are gone.
    // 4 = message-first introductions (contacts.is_new_person, uploaded
    // KeyPackage material). Older vaults run the full EnsureSchema migration
    // once on open.
    internal const int CurrentSchemaVersion = 17;

    // The oldest vault schema a supported release wrote: v0.1.0-beta.1. EnsureSchema must keep every step a
    // vault of this version needs, and OldestSupportedVaultTests opens one directly on the current version.
    // Raise this only when that release leaves the supported upgrade window, and replace the test fixture in
    // the same change. Steps needed only below it may be removed then. Older vaults are still upgraded today.
    internal const int OldestSupportedSchemaVersion = 11;
    private static readonly Lazy<bool> SqliteReady = new(() =>
    {
        SQLitePCL.Batteries_V2.Init();
        return true;
    });

    private readonly string dbPath;
    private readonly FileStream writerLock;
    private readonly byte[] keyFingerprint;
    private readonly SemaphoreSlim mutex = new(1, 1);
    private SqliteConnection? connection;
    private bool disposed;
    private long mutationStamp;

    // An odd stamp means a write is in progress. Cached reads may be reused only
    // when the same even stamp still applies to this open vault.
    public long MutationStamp => Volatile.Read(ref disposed) ? -1 : Interlocked.Read(ref mutationStamp);

    private EncryptedVault(string dbPath, FileStream writerLock, SqliteConnection connection, ReadOnlySpan<byte> key)
    {
        this.dbPath = dbPath;
        this.writerLock = writerLock;
        this.connection = connection;
        keyFingerprint = SHA256.HashData(key);
    }

    public static string GenerateRandomVaultFileName() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant() + ".vault";

    public static EncryptedVault OpenOrCreate(string dbPath, ReadOnlySpan<byte> raw256BitKey) =>
        OpenCore(dbPath, raw256BitKey, create: true);

    public static EncryptedVault OpenExisting(string dbPath, ReadOnlySpan<byte> raw256BitKey) =>
        OpenCore(dbPath, raw256BitKey, create: false);

    private static EncryptedVault OpenCore(string dbPath, ReadOnlySpan<byte> raw256BitKey, bool create)
    {
        if (raw256BitKey.Length != 32)
            throw new ArgumentException("Vault requires a 32-byte (256-bit) random key.", nameof(raw256BitKey));

        _ = SqliteReady.Value;

        string fullPath = Path.GetFullPath(dbPath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        // Enforce single-writer across processes before opening SQLite.
        string lockPath = fullPath + ".lock";
        FileStream lockStream;
        try
        {
            lockStream = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        }
        catch (IOException ex)
        {
            throw new InvalidOperationException("Another YINWYR writer already owns this encrypted vault.", ex);
        }

        Span<byte> keyLiteral = stackalloc byte[67];
        SqliteConnection? conn = null;
        try
        {
            if (!create && (!File.Exists(fullPath) || new FileInfo(fullPath).Length == 0))
                throw new InvalidDataException("The encrypted vault is missing or empty.");
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = fullPath,
                Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
                Pooling = false
            };

            conn = new SqliteConnection(csb.ConnectionString);
            conn.Open();

            try
            {
                Exec(conn, "PRAGMA cipher = 'sqlcipher';");
                Exec(conn, "PRAGMA legacy = 4;");
                RequireSetting(conn, "PRAGMA cipher;", "sqlcipher");
                RequireSetting(conn, "PRAGMA legacy;", "4");
                RequireSetting(conn, "PRAGMA hmac_use;", "1");

                // Keep SQLite3MC's raw-key syntax out of managed strings and SQL traces.
                "x'"u8.CopyTo(keyLiteral);
                if (!Convert.TryToHexString(raw256BitKey, keyLiteral[2..66], out int written) || written != 64)
                    throw new CryptographicException("Cannot encode vault key.");
                keyLiteral[66] = (byte)'\'';
                if (SQLitePCL.raw.sqlite3_key(conn.Handle!, keyLiteral) != SQLitePCL.raw.SQLITE_OK)
                    throw new CryptographicException("SQLite3MC rejected the vault key.");
                Exec(conn, "PRAGMA temp_store = MEMORY;");
                Exec(conn, "PRAGMA synchronous = FULL;");
                Exec(conn, "PRAGMA journal_mode = DELETE;");
                Exec(conn, "PRAGMA secure_delete = ON;");
                Exec(conn, "PRAGMA foreign_keys = ON;");

                // Force actual page read/decrypt verification immediately (fail closed on wrong key).
                using var check = conn.CreateCommand();
                check.CommandText = "SELECT count(*) FROM sqlite_master;";
                _ = check.ExecuteScalar();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(keyLiteral);
            }

            int schemaVersion = ReadSchemaVersion(conn);
            if (schemaVersion > CurrentSchemaVersion)
                throw new InvalidDataException("This vault was written by a newer YINWYR version.");
            if (schemaVersion == CurrentSchemaVersion) RunOpenMaintenance(conn);
            else EnsureSchema(conn, schemaVersion);
            return new EncryptedVault(fullPath, lockStream, conn, raw256BitKey);
        }
        catch
        {
            conn?.Dispose();
            lockStream.Dispose();
            throw;
        }
    }

    internal bool MatchesKey(ReadOnlySpan<byte> key)
    {
        if (key.Length != 32) return false;
        Span<byte> fingerprint = stackalloc byte[32];
        try
        {
            SHA256.HashData(key, fingerprint);
            mutex.Wait();
            try { return !disposed && CryptographicOperations.FixedTimeEquals(keyFingerprint, fingerprint); }
            finally { mutex.Release(); }
        }
        finally { CryptographicOperations.ZeroMemory(fingerprint); }
    }

    public T RunWriteTransaction<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
#if YINWYR_PERFORMANCE_TRACE
        long waiting = PerformanceTrace.Timestamp();
#endif
        mutex.Wait();
        Interlocked.Increment(ref mutationStamp);
#if YINWYR_PERFORMANCE_TRACE
        long acquired = PerformanceTrace.Timestamp();
#endif
        try
        {
            var conn = connection ?? throw new ObjectDisposedException(nameof(EncryptedVault));
            using var tx = conn.BeginTransaction(System.Data.IsolationLevel.Serializable);
            try
            {
                T result = action(conn, tx);
                tx.Commit();
                return result;
            }
            catch
            {
                try { tx.Rollback(); } catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { }
                throw;
            }
        }
        finally
        {
            Interlocked.Increment(ref mutationStamp);
            mutex.Release();
#if YINWYR_PERFORMANCE_TRACE
            long released = PerformanceTrace.Timestamp();
            PerformanceTrace.Record("vault-write-wait-hold-us",
                PerformanceTrace.Microseconds(waiting, acquired), PerformanceTrace.Microseconds(acquired, released));
#endif
        }
    }

    public void RunWriteTransaction(Action<SqliteConnection, SqliteTransaction> action)
    {
        RunWriteTransaction((c, tx) =>
        {
            action(c, tx);
            return true;
        });
    }

    public T RunRead<T>(Func<SqliteConnection, T> action)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
#if YINWYR_PERFORMANCE_TRACE
        long waiting = PerformanceTrace.Timestamp();
#endif
        mutex.Wait();
#if YINWYR_PERFORMANCE_TRACE
        long acquired = PerformanceTrace.Timestamp();
#endif
        try
        {
            var conn = connection ?? throw new ObjectDisposedException(nameof(EncryptedVault));
            return action(conn);
        }
        finally
        {
            mutex.Release();
#if YINWYR_PERFORMANCE_TRACE
            long released = PerformanceTrace.Timestamp();
            PerformanceTrace.Record("vault-read-wait-hold-us",
                PerformanceTrace.Microseconds(waiting, acquired), PerformanceTrace.Microseconds(acquired, released));
#endif
        }
    }

    public string VerifyIntegrity()
    {
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA integrity_check;";
            return Convert.ToString(cmd.ExecuteScalar()) ?? "unknown";
        });
    }

    private static void RequireSetting(SqliteConnection conn, string pragma, string expected)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = pragma;
        if (!string.Equals(Convert.ToString(cmd.ExecuteScalar()), expected, StringComparison.OrdinalIgnoreCase))
            throw new CryptographicException($"Required SQLite3MC setting unavailable ({pragma}).");
    }

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void EnsureSchema(SqliteConnection conn, int schemaVersion)
    {
        Exec(conn, """
            CREATE TABLE IF NOT EXISTS local_appearance (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                text_percent INTEGER NOT NULL CHECK (text_percent IN (100, 115, 130)),
                enter_to_send INTEGER NOT NULL CHECK (enter_to_send IN (0, 1)),
                reduce_motion INTEGER NOT NULL CHECK (reduce_motion IN (0, 1)),
                theme TEXT NOT NULL DEFAULT 'dark' CHECK (theme IN ('dark', 'snow'))
            );
            CREATE TABLE IF NOT EXISTS local_chat_wallpaper (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                kind INTEGER NOT NULL CHECK (kind BETWEEN 0 AND 5),
                image BLOB NULL,
                CHECK ((kind = 5 AND image IS NOT NULL AND length(image) BETWEEN 4 AND 2097152)
                    OR (kind <> 5 AND image IS NULL))
            );

            CREATE TABLE IF NOT EXISTS call_media_key_contexts (
                call_id BLOB NOT NULL,
                group_id BLOB NOT NULL,
                epoch INTEGER NOT NULL,
                track INTEGER NOT NULL,
                sender_device_id BLOB NOT NULL,
                claimed_at INTEGER NOT NULL,
                PRIMARY KEY(call_id, group_id, epoch, track, sender_device_id)
            );

            CREATE TABLE IF NOT EXISTS local_notifications (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                enabled INTEGER NOT NULL,
                sound INTEGER NOT NULL,
                show_previews INTEGER NOT NULL DEFAULT 0 CHECK (show_previews IN (0, 1))
            );

            CREATE TABLE IF NOT EXISTS local_profile (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                display_name_override TEXT NULL,
                avatar_image BLOB NULL CHECK (avatar_image IS NULL OR length(avatar_image) <= 1048576),
                profile_visibility INTEGER NOT NULL DEFAULT 0 CHECK (profile_visibility IN (0, 1, 2))
            );

            CREATE TABLE IF NOT EXISTS local_privacy (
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
            );

            CREATE TABLE IF NOT EXISTS account_meta (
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

            CREATE TABLE IF NOT EXISTS account_enrollment (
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

            CREATE TABLE IF NOT EXISTS pending_approvals (
                request_hash BLOB PRIMARY KEY NOT NULL,
                signed_record BLOB NOT NULL,
                approval_return BLOB NOT NULL
            );

            CREATE TABLE IF NOT EXISTS pending_revocations (
                device_id BLOB PRIMARY KEY NOT NULL,
                signed_record BLOB NOT NULL
            );

            CREATE TABLE IF NOT EXISTS pending_link (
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


            CREATE TABLE IF NOT EXISTS linked_enrollment (
                id INTEGER PRIMARY KEY CHECK (id=1),
                admission_digest BLOB NOT NULL,
                package_bytes BLOB NOT NULL,
                package_init_private BLOB NOT NULL,
                package_leaf_private BLOB NOT NULL,
                FOREIGN KEY (id) REFERENCES account_enrollment(id) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS owner_group_bootstrap (
                group_id_hex TEXT PRIMARY KEY NOT NULL,
                admission_digest BLOB NOT NULL,
                signed_welcome BLOB NOT NULL
            );

            CREATE TABLE IF NOT EXISTS ordered_group_welcomes (
                group_id_hex TEXT NOT NULL,
                authorization_digest BLOB NOT NULL,
                request_id BLOB NOT NULL,
                transition_digest BLOB NOT NULL,
                signed_welcome BLOB NOT NULL,
                is_committed INTEGER NOT NULL CHECK(is_committed IN(0,1)),
                PRIMARY KEY(group_id_hex,authorization_digest)
            );

            CREATE TABLE IF NOT EXISTS control_log (
                recovery_gen INTEGER NOT NULL,
                sequence INTEGER NOT NULL,
                digest BLOB NOT NULL,
                cose_bytes BLOB NOT NULL,
                PRIMARY KEY (recovery_gen, sequence)
            );

            CREATE TABLE IF NOT EXISTS devices (
                device_id BLOB PRIMARY KEY,
                label TEXT NOT NULL,
                service_pub BLOB NOT NULL,
                mls_pub BLOB NOT NULL,
                archive_pub BLOB NOT NULL,
                added_at INTEGER NOT NULL,
                is_approving INTEGER NOT NULL,
                pending_removal INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS contacts (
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

            CREATE TABLE IF NOT EXISTS uploaded_key_packages (
                ref_hex TEXT PRIMARY KEY NOT NULL,
                init_private BLOB NOT NULL,
                leaf_private BLOB NOT NULL,
                created_at INTEGER NOT NULL,
                checked_at INTEGER NOT NULL DEFAULT 0,
                pending_upload BLOB NULL
            );

            CREATE TABLE IF NOT EXISTS outgoing_introductions (
                peer_account_id BLOB PRIMARY KEY NOT NULL REFERENCES contacts(account_id) ON DELETE CASCADE,
                delivery_id BLOB NOT NULL,
                record BLOB NULL,
                retry_at INTEGER NOT NULL,
                grant_only INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS contact_aliases (
                account_id BLOB PRIMARY KEY NOT NULL REFERENCES contacts(account_id) ON DELETE CASCADE,
                alias TEXT NOT NULL CHECK(length(alias) BETWEEN 1 AND 64)
            );

            CREATE TABLE IF NOT EXISTS peer_authority (
                account_id BLOB PRIMARY KEY NOT NULL REFERENCES contacts(account_id) ON DELETE CASCADE,
                head_digest BLOB NOT NULL,
                recovery_generation INTEGER NOT NULL,
                sequence INTEGER NOT NULL,
                deletion_floor INTEGER NOT NULL,
                witness_timestamp INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS peer_control_log (
                account_id BLOB NOT NULL REFERENCES peer_authority(account_id) ON DELETE CASCADE,
                position INTEGER NOT NULL,
                record BLOB NOT NULL,
                PRIMARY KEY(account_id,position)
            );

            CREATE TABLE IF NOT EXISTS issued_mailbox_capabilities (
                peer_account_id BLOB PRIMARY KEY NOT NULL REFERENCES contacts(account_id) ON DELETE CASCADE,
                capability_id BLOB NOT NULL UNIQUE,
                generation INTEGER NOT NULL,
                capability BLOB NOT NULL,
                is_active INTEGER NOT NULL CHECK(is_active IN(0,1)),
                is_confirmed INTEGER NOT NULL CHECK(is_confirmed IN(0,1))
            );

            CREATE TABLE IF NOT EXISTS issued_mailbox_peer_generations (
                peer_account_id BLOB PRIMARY KEY NOT NULL REFERENCES issued_mailbox_capabilities(peer_account_id) ON DELETE CASCADE,
                peer_generation INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS received_mailbox_capabilities (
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

            CREATE TABLE IF NOT EXISTS issued_sibling_capabilities (
                source_device_id BLOB PRIMARY KEY NOT NULL,
                recovery_generation INTEGER NOT NULL,
                capability_id BLOB NOT NULL UNIQUE,
                generation INTEGER NOT NULL,
                capability BLOB NOT NULL,
                is_confirmed INTEGER NOT NULL CHECK(is_confirmed IN(0,1))
            );

            CREATE TABLE IF NOT EXISTS owner_grant_outbox (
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

            CREATE TABLE IF NOT EXISTS owner_sync_outbox (
                event_id TEXT NOT NULL,
                target_device_id BLOB NOT NULL,
                kind INTEGER NOT NULL,
                body_text TEXT NOT NULL,
                target_event_id TEXT,
                logical_sequence INTEGER NOT NULL,
                created_at INTEGER NOT NULL,
                binary_payload BLOB,
                delivery_id BLOB,
                sealed_bytes BLOB,
                payload_digest BLOB,
                expires_at INTEGER,
                next_retry_at INTEGER NOT NULL DEFAULT 0,
                accepted INTEGER NOT NULL DEFAULT 0 CHECK(accepted IN(0,1)),
                PRIMARY KEY(event_id, target_device_id)
            );

            CREATE TABLE IF NOT EXISTS owner_conversation_preferences (
                chat_id TEXT NOT NULL,
                field INTEGER NOT NULL CHECK(field IN (0,1)),
                value INTEGER NOT NULL,
                revision INTEGER NOT NULL,
                event_id TEXT NOT NULL,
                PRIMARY KEY(chat_id,field)
            );

            CREATE TABLE IF NOT EXISTS owner_read_markers (
                chat_id TEXT NOT NULL,
                event_id TEXT NOT NULL,
                expires_at INTEGER NOT NULL,
                PRIMARY KEY(chat_id,event_id)
            );

            CREATE INDEX IF NOT EXISTS owner_read_expiry ON owner_read_markers(expires_at);

            CREATE TABLE IF NOT EXISTS received_sibling_capabilities (
                target_device_id BLOB PRIMARY KEY NOT NULL,
                recovery_generation INTEGER NOT NULL,
                capability_id BLOB NOT NULL,
                generation INTEGER NOT NULL,
                capability BLOB NOT NULL UNIQUE
            );

            CREATE TABLE IF NOT EXISTS direct_setup (
                peer_account_id BLOB PRIMARY KEY NOT NULL,
                request_bytes BLOB NOT NULL,
                package_init_private BLOB,
                package_leaf_private BLOB,
                response_bytes BLOB,
                completed INTEGER NOT NULL CHECK(completed IN (0,1)),
                FOREIGN KEY(peer_account_id) REFERENCES contacts(account_id)
            );

            CREATE TABLE IF NOT EXISTS consumed_key_packages (
                ref_hex TEXT PRIMARY KEY,
                consumed_at INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS mls_groups (
                group_id_hex TEXT PRIMARY KEY,
                epoch INTEGER NOT NULL,
                state_blob BLOB NOT NULL,
                sent_since_update INTEGER NOT NULL DEFAULT 0,
                last_update_at INTEGER NOT NULL,
                updated_at INTEGER NOT NULL,
                saved_key_count INTEGER NOT NULL DEFAULT 0 CHECK (saved_key_count >= 0 AND saved_key_count <= 512)
            );

            CREATE TABLE IF NOT EXISTS mls_previous_epochs (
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

            CREATE TABLE IF NOT EXISTS receive_gaps (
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

            CREATE TABLE IF NOT EXISTS unsupported_events (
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

            CREATE INDEX IF NOT EXISTS idx_unsupported_events_group ON unsupported_events(group_id_hex, received_at, delivery_id_hex);

            CREATE TABLE IF NOT EXISTS pending_group_advances (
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

            CREATE TABLE IF NOT EXISTS group_order_checkpoints (
                group_id_hex TEXT NOT NULL,
                parent_epoch INTEGER NOT NULL,
                parent_digest BLOB NOT NULL,
                transition_digest BLOB NOT NULL,
                request_id BLOB NOT NULL,
                PRIMARY KEY(group_id_hex,parent_epoch)
            );

            CREATE TABLE IF NOT EXISTS conversations (
                chat_id TEXT PRIMARY KEY,
                peer_account_id BLOB NOT NULL,
                group_id_hex TEXT NOT NULL,
                is_pinned INTEGER NOT NULL DEFAULT 0,
                is_muted INTEGER NOT NULL DEFAULT 0,
                is_archived INTEGER NOT NULL DEFAULT 0,
                last_activity INTEGER NOT NULL,
                conversation_kind INTEGER NOT NULL DEFAULT 0 CHECK(conversation_kind IN(0,1,2))
            );

            CREATE TABLE IF NOT EXISTS chat_wallpaper_overrides (
                chat_id TEXT PRIMARY KEY REFERENCES conversations(chat_id) ON DELETE CASCADE,
                kind INTEGER NOT NULL CHECK (kind BETWEEN 0 AND 5),
                image BLOB NULL,
                CHECK ((kind = 5 AND image IS NOT NULL AND length(image) BETWEEN 4 AND 2097152)
                    OR (kind <> 5 AND image IS NULL))
            );

            CREATE TABLE IF NOT EXISTS events (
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
            );

            DROP INDEX IF EXISTS idx_events_chat_time;
            CREATE INDEX IF NOT EXISTS idx_events_chat_cursor ON events(chat_id, created_at, logical_seq, event_id);
            CREATE INDEX IF NOT EXISTS idx_events_receipts ON events(chat_id) WHERE event_type = 'receipt';

            CREATE TABLE IF NOT EXISTS outbox_attempts (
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
            );

            CREATE INDEX IF NOT EXISTS idx_outbox_attempts_event ON outbox_attempts(event_id);

            CREATE TABLE IF NOT EXISTS pending_text_sends (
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
            CREATE INDEX IF NOT EXISTS idx_pending_text_chat ON pending_text_sends(chat_id, created_at, logical_seq, event_id);

            CREATE TABLE IF NOT EXISTS pending_attachment_sends (
                event_id TEXT PRIMARY KEY,
                chat_id TEXT NOT NULL,
                peer_account_id BLOB NOT NULL,
                attachment_id BLOB NOT NULL UNIQUE REFERENCES staged_attachments(id) ON DELETE CASCADE,
                created_at INTEGER NOT NULL,
                logical_seq INTEGER NOT NULL,
                delivery_state INTEGER NOT NULL,
                reason TEXT NULL
            );
            CREATE INDEX IF NOT EXISTS idx_pending_attachment_chat
                ON pending_attachment_sends(chat_id, created_at, logical_seq, event_id);

            CREATE TABLE IF NOT EXISTS delivery_dedup (
                delivery_id_hex TEXT PRIMARY KEY,
                group_id_hex TEXT NOT NULL,
                received_at INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS sync_state (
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

            CREATE TABLE IF NOT EXISTS pending_retirement (
                account_id BLOB PRIMARY KEY,
                floor INTEGER NOT NULL,
                signed_control BLOB NOT NULL
            );

            CREATE TABLE IF NOT EXISTS drafts (
                chat_id TEXT PRIMARY KEY,
                draft_text TEXT NOT NULL,
                updated_at INTEGER NOT NULL,
                revision INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS staged_attachments (
                id BLOB PRIMARY KEY NOT NULL CHECK(length(id) = 16),
                group_id BLOB NOT NULL CHECK(length(group_id) = 32),
                byte_count INTEGER NOT NULL CHECK(byte_count BETWEEN 1 AND 8388608),
                file_name TEXT NULL,
                file_kind INTEGER NULL,
                caption TEXT NULL,
                is_pasted_text INTEGER NOT NULL DEFAULT 0 CHECK(is_pasted_text IN (0,1)),
                is_forward INTEGER NOT NULL DEFAULT 0 CHECK(is_forward IN (0,1))
            );

            CREATE TABLE IF NOT EXISTS staged_attachment_chunks (
                attachment_id BLOB NOT NULL REFERENCES staged_attachments(id) ON DELETE CASCADE,
                chunk_index INTEGER NOT NULL CHECK(chunk_index BETWEEN 0 AND 31),
                key BLOB NOT NULL CHECK(length(key) = 32),
                nonce BLOB NOT NULL CHECK(length(nonce) = 12),
                digest BLOB NOT NULL CHECK(length(digest) = 48),
                ciphertext BLOB NOT NULL CHECK(length(ciphertext) BETWEEN 17 AND 262160),
                PRIMARY KEY (attachment_id, chunk_index)
            );

            CREATE TABLE IF NOT EXISTS draft_attachments (
                chat_id TEXT NOT NULL REFERENCES conversations(chat_id) ON DELETE CASCADE,
                attachment_id BLOB NOT NULL UNIQUE REFERENCES staged_attachments(id) ON DELETE CASCADE,
                PRIMARY KEY(chat_id,attachment_id)
            );

            CREATE TABLE IF NOT EXISTS local_stickers (
                id BLOB PRIMARY KEY NOT NULL CHECK(length(id) = 16),
                name TEXT NOT NULL,
                png BLOB NOT NULL CHECK(length(png) BETWEEN 45 AND 524288),
                favorite INTEGER NOT NULL DEFAULT 0 CHECK(favorite IN (0,1)),
                last_used INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS pending_document_task (
                slot INTEGER PRIMARY KEY CHECK(slot = 1),
                id BLOB NOT NULL CHECK(length(id) = 16),
                kind INTEGER NOT NULL CHECK(kind BETWEEN 0 AND 2),
                chat_id TEXT NULL,
                event_id TEXT NULL,
                expires_at INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS message_attachments (
                event_id TEXT PRIMARY KEY REFERENCES events(event_id) ON DELETE CASCADE,
                group_id BLOB NOT NULL CHECK(length(group_id) = 32),
                manifest BLOB NOT NULL,
                file_name TEXT NOT NULL,
                file_kind INTEGER NOT NULL,
                byte_count INTEGER NOT NULL,
                caption TEXT NULL,
                upload_deleted INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS message_attachment_chunks (
                event_id TEXT NOT NULL REFERENCES message_attachments(event_id) ON DELETE CASCADE,
                chunk_index INTEGER NOT NULL CHECK(chunk_index BETWEEN 0 AND 31),
                ciphertext BLOB NOT NULL CHECK(length(ciphertext) BETWEEN 17 AND 262160),
                PRIMARY KEY (event_id, chunk_index)
            );

            CREATE TRIGGER IF NOT EXISTS remove_owner_attachment_sync
            AFTER DELETE ON message_attachments
            BEGIN
                DELETE FROM owner_sync_outbox WHERE event_id=OLD.event_id;
            END;

            CREATE TABLE IF NOT EXISTS download_cache_state (
                id INTEGER PRIMARY KEY CHECK(id=1),
                epoch INTEGER NOT NULL CHECK(epoch>=0),
                revision INTEGER NOT NULL CHECK(revision>=0)
            );
            INSERT OR IGNORE INTO download_cache_state(id,epoch,revision) VALUES(1,0,0);
            CREATE TRIGGER IF NOT EXISTS track_download_cache_removal AFTER DELETE ON message_attachment_chunks
            BEGIN
                UPDATE download_cache_state SET revision=revision+1 WHERE id=1;
            END;

            CREATE TABLE IF NOT EXISTS inbox_state (
                device_id BLOB PRIMARY KEY,
                last_acked_seq INTEGER NOT NULL DEFAULT 0
            );

            CREATE TABLE IF NOT EXISTS event_reactions (
                event_id TEXT NOT NULL,
                author_account_id BLOB NOT NULL,
                reaction_text TEXT NOT NULL,
                updated_at INTEGER NOT NULL,
                mutation_id TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (event_id, author_account_id)
            );

            CREATE TABLE IF NOT EXISTS pending_message_controls (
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

            CREATE TABLE IF NOT EXISTS message_edit_drafts (
                event_id TEXT PRIMARY KEY REFERENCES events(event_id) ON DELETE CASCADE,
                chat_id TEXT NOT NULL,
                body_text TEXT NOT NULL,
                revision_order INTEGER NOT NULL,
                revision_id TEXT NOT NULL
            );

            CREATE TRIGGER IF NOT EXISTS remove_unavailable_edit_draft
                AFTER UPDATE OF is_withdrawn,is_deleted_local ON events
                WHEN NEW.is_withdrawn<>0 OR NEW.is_deleted_local<>0
                BEGIN DELETE FROM message_edit_drafts WHERE event_id=NEW.event_id; END;

            CREATE TABLE IF NOT EXISTS deleted_suppression (
                event_id TEXT PRIMARY KEY,
                chat_id TEXT NOT NULL,
                suppressed_at INTEGER NOT NULL
            );
            """);
        // The rebuilds below drop and recreate parent tables. With foreign
        // keys on, dropping a parent cascade-deletes rows in referencing
        // tables (draft_attachments links staged attachments), losing them
        // silently. Keep foreign keys off for the rebuild transaction and
        // verify them explicitly before commit instead.
        Exec(conn, "PRAGMA foreign_keys = OFF;");
        using var tx = conn.BeginTransaction(System.Data.IsolationLevel.Serializable);
        try
        {
            EnsureColumn(conn, tx, "account_enrollment", "password_salt", "BLOB NULL");
            EnsureColumn(conn, tx, "account_enrollment", "password_iterations", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(conn, tx, "local_privacy", "screen_protection",
                "INTEGER NOT NULL DEFAULT 0 CHECK (screen_protection IN (0, 1))");
            EnsureColumn(conn, tx, "local_privacy", "verify_downloads",
                "INTEGER NOT NULL DEFAULT 0 CHECK (verify_downloads IN (0, 1))");
            EnsureColumn(conn, tx, "local_privacy", "clean_media_metadata",
                "INTEGER NOT NULL DEFAULT 1 CHECK (clean_media_metadata IN (0, 1))");
            EnsureColumn(conn, tx, "local_privacy", "pin_failures", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(conn, tx, "local_privacy", "show_account_name_on_lock_screen",
                "INTEGER NOT NULL DEFAULT 0 CHECK (show_account_name_on_lock_screen IN (0, 1))");
            EnsureColumn(conn, tx, "local_notifications", "show_previews",
                "INTEGER NOT NULL DEFAULT 1 CHECK (show_previews IN (0, 1))");
            EnsureColumn(conn, tx, "local_appearance", "theme", "TEXT NOT NULL DEFAULT 'dark'");
            EnsureColumn(conn, tx, "local_privacy", "online_status_visibility",
                "INTEGER NOT NULL DEFAULT 0 CHECK (online_status_visibility IN (0, 1, 2))");
            EnsureColumn(conn, tx, "local_privacy", "show_typing_indicators",
                "INTEGER NOT NULL DEFAULT 1 CHECK (show_typing_indicators IN (0, 1))");
            EnsureColumn(conn, tx, "local_privacy", "show_group_typing_indicators",
                "INTEGER NOT NULL DEFAULT 0 CHECK (show_group_typing_indicators IN (0, 1))");
            EnsureColumn(conn, tx, "local_profile", "profile_visibility", "INTEGER NOT NULL DEFAULT 0 CHECK (profile_visibility IN (0, 1, 2))");
            EnsureColumn(conn, tx, "local_profile", "profile_revision", "INTEGER NOT NULL DEFAULT 0");
            using (var extra = conn.CreateCommand())
            {
                extra.Transaction = tx;
                extra.CommandText = """
                    CREATE TABLE IF NOT EXISTS peer_profiles (
                        account_id BLOB PRIMARY KEY,
                        revision INTEGER NOT NULL DEFAULT 0,
                        display_name TEXT NULL,
                        avatar_bytes BLOB NULL,
                        avatar_sha256 BLOB NULL,
                        visibility INTEGER NOT NULL DEFAULT 0 CHECK (visibility IN (0, 1, 2)),
                        updated_at INTEGER NOT NULL DEFAULT 0
                    );
                    CREATE TABLE IF NOT EXISTS group_meta (
                        chat_id TEXT PRIMARY KEY,
                        title TEXT NOT NULL,
                        created_by BLOB NOT NULL,
                        revision INTEGER NOT NULL DEFAULT 1,
                        created_at INTEGER NOT NULL,
                        updated_at INTEGER NOT NULL
                    );
                    CREATE TABLE IF NOT EXISTS group_members (
                        chat_id TEXT NOT NULL,
                        account_id BLOB NOT NULL,
                        display_name TEXT NOT NULL,
                        handle TEXT NOT NULL,
                        role INTEGER NOT NULL DEFAULT 0,
                        joined_at INTEGER NOT NULL,
                        PRIMARY KEY(chat_id, account_id)
                    );
                    CREATE INDEX IF NOT EXISTS idx_group_members_chat ON group_members(chat_id);
                    CREATE TABLE IF NOT EXISTS group_leave_tombstones (
                        chat_id TEXT NOT NULL,
                        account_id BLOB NOT NULL CHECK(length(account_id)=32),
                        revision INTEGER NOT NULL,
                        PRIMARY KEY(chat_id, account_id)
                    );
                    CREATE TABLE IF NOT EXISTS pending_group_sends (
                        queue_id TEXT PRIMARY KEY,
                        chat_id TEXT NOT NULL,
                        target_account_id BLOB NOT NULL,
                        event_kind INTEGER NOT NULL,
                        payload BLOB NOT NULL,
                        created_at INTEGER NOT NULL,
                        attempts INTEGER NOT NULL DEFAULT 0,
                        next_retry_at INTEGER NOT NULL
                    );
                    CREATE INDEX IF NOT EXISTS idx_pending_group_sends_due ON pending_group_sends(next_retry_at);
                    """;
                extra.ExecuteNonQuery();
            }
            ClearHiddenPeerProfilesInTx(conn, tx);
            using (var dropLegacyTables = conn.CreateCommand())
            {
                dropLegacyTables.Transaction = tx;
                dropLegacyTables.CommandText = """
                    DROP TABLE IF EXISTS enrollment_creation;
                    DROP TABLE IF EXISTS pending_link_creation;
                    DROP TABLE IF EXISTS introduction_outbox;
                    DROP TABLE IF EXISTS pending_contact_links;
                    """;
                dropLegacyTables.ExecuteNonQuery();
            }
            EnsureColumn(conn, tx, "delivery_dedup", "digest", "BLOB NULL");
            EnsureColumn(conn, tx, "delivery_dedup", "status", "TEXT NOT NULL DEFAULT 'processed'");
            EnsureColumn(conn, tx, "delivery_dedup", "sequence", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(conn, tx, "outbox_attempts", "is_sibling", "INTEGER NOT NULL DEFAULT 0 CHECK(is_sibling IN(0,1))");
            EnsureColumn(conn, tx, "drafts", "revision", "INTEGER NOT NULL DEFAULT 0");
            using (var draftRevisions = conn.CreateCommand())
            {
                draftRevisions.Transaction = tx;
                // Old rows and raw inserts start at revision 0; give each a durable
                // revision above any existing value before any send can clear it.
                draftRevisions.CommandText = "UPDATE drafts SET revision = (SELECT COALESCE(MAX(revision), 0) FROM drafts) + rowid WHERE revision = 0;";
                draftRevisions.ExecuteNonQuery();
            }
            EnsureColumn(conn, tx, "events", "edited_at", "INTEGER NULL");
            if (EnsureColumn(conn, tx, "events", "edit_order", "INTEGER NULL"))
            {
                using var migrate = conn.CreateCommand();
                migrate.Transaction = tx;
                migrate.CommandText = "UPDATE events SET edit_order=edited_at WHERE edited_at IS NOT NULL;";
                migrate.ExecuteNonQuery();
            }
            EnsureColumn(conn, tx, "events", "edit_mutation_id", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(conn, tx, "event_reactions", "mutation_id", "TEXT NOT NULL DEFAULT ''");
            EnsureColumn(conn, tx, "events", "is_withdrawn", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(conn, tx, "contacts", "is_new_person", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(conn, tx, "uploaded_key_packages", "checked_at", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(conn, tx, "uploaded_key_packages", "pending_upload", "BLOB NULL");
            EnsureColumn(conn, tx, "conversations", "is_hidden_local", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(conn, tx, "conversations", "conversation_kind",
                "INTEGER NOT NULL DEFAULT 0 CHECK(conversation_kind IN(0,1,2))");
            if (EnsureColumn(conn, tx, "staged_attachments", "file_name", "TEXT NULL"))
                MigrateStagedAttachments(conn, tx);
            EnsureColumn(conn, tx, "staged_attachments", "is_forward", "INTEGER NOT NULL DEFAULT 0 CHECK(is_forward IN (0,1))");
            EnsureColumn(conn, tx, "staged_attachments", "is_pasted_text", "INTEGER NOT NULL DEFAULT 0 CHECK(is_pasted_text IN (0,1))");
            MigrateDraftAttachments(conn, tx);
            using (var abandoned = conn.CreateCommand())
            {
                abandoned.Transaction = tx;
                // The vault writer lock proves no forward from the previous process is still running.
                abandoned.CommandText = """
                    DELETE FROM staged_attachment_chunks WHERE attachment_id IN (SELECT id FROM staged_attachments WHERE is_forward=1);
                    DELETE FROM draft_attachments WHERE attachment_id IN (SELECT id FROM staged_attachments WHERE is_forward=1);
                    DELETE FROM pending_attachment_sends WHERE attachment_id IN (SELECT id FROM staged_attachments WHERE is_forward=1);
                    DELETE FROM staged_attachments WHERE is_forward=1;
                    """;
                abandoned.ExecuteNonQuery();
            }
            if (EnsureColumn(conn, tx, "message_attachments", "file_name", "TEXT NULL"))
            {
                EnsureColumn(conn, tx, "message_attachments", "file_kind", "INTEGER NULL");
                EnsureColumn(conn, tx, "message_attachments", "byte_count", "INTEGER NULL");
                MigrateMessageAttachmentInfo(conn, tx);
            }
            EnsureColumn(conn, tx, "staged_attachments", "caption", "TEXT NULL");
            if (EnsureColumn(conn, tx, "message_attachments", "caption", "TEXT NULL"))
                MigrateMessageAttachmentCaptions(conn, tx);
            EnsureColumn(conn, tx, "message_attachments", "upload_deleted", "INTEGER NOT NULL DEFAULT 0");
            foreach (string table in new[] { "staged_attachments", "message_attachments" })
            {
                EnsureColumn(conn, tx, table, "album_id", "BLOB NULL");
                EnsureColumn(conn, tx, table, "album_index", "INTEGER NULL");
                EnsureColumn(conn, tx, table, "album_count", "INTEGER NULL");
            }
            using (var albumIndex = conn.CreateCommand())
            {
                albumIndex.Transaction = tx;
                albumIndex.CommandText = "CREATE INDEX IF NOT EXISTS idx_message_attachment_album ON message_attachments(album_id) WHERE album_id IS NOT NULL;";
                albumIndex.ExecuteNonQuery();
            }
            using (var trigger = conn.CreateCommand())
            {
                trigger.Transaction = tx;
                trigger.CommandText = """
                    CREATE TRIGGER IF NOT EXISTS remove_deleted_attachment
                    AFTER UPDATE OF is_withdrawn, is_deleted_local ON events
                    WHEN NEW.is_withdrawn <> 0 OR NEW.is_deleted_local <> 0
                    BEGIN
                        DELETE FROM message_attachments WHERE event_id = NEW.event_id;
                    END;
                    """;
                trigger.ExecuteNonQuery();
            }
            if (EnsureColumn(conn, tx, "mls_groups", "saved_key_count",
                    "INTEGER NOT NULL DEFAULT 0 CHECK (saved_key_count >= 0 AND saved_key_count <= 512)"))
            {
                BackfillMlsSavedKeyCounts(conn, tx);
            }
            using (var prune = conn.CreateCommand())
            {
                prune.Transaction = tx;
                // Only the immediately previous epoch can still have a receiver.
                prune.CommandText = """
                    DELETE FROM group_order_checkpoints AS checkpoint
                    WHERE NOT EXISTS (SELECT 1 FROM mls_groups g WHERE g.group_id_hex = checkpoint.group_id_hex)
                       OR EXISTS (
                           SELECT 1 FROM group_order_checkpoints newer
                           WHERE newer.group_id_hex = checkpoint.group_id_hex
                             AND newer.parent_epoch > checkpoint.parent_epoch
                       );
                    """;
                prune.ExecuteNonQuery();
            }
            PruneDeliveryDedupInTx(conn, tx);
            SanitizePreviousReceiveStatesOnOpen(conn, tx);
            EnsureColumn(conn, tx, "owner_sync_outbox", "binary_payload", "BLOB NULL");
            EnsureColumn(conn, tx, "owner_sync_outbox", "next_retry_at", "INTEGER NOT NULL DEFAULT 0");
            EnsureColumn(conn, tx, "local_profile", "profile_retry_at", "INTEGER NULL");
            EnsureColumn(conn, tx, "local_profile", "sync_avatar", "BLOB NULL");
            using (var syncTriggers = conn.CreateCommand())
            {
                syncTriggers.Transaction = tx;
                syncTriggers.CommandText = """
                    CREATE TRIGGER IF NOT EXISTS apply_owner_conversation_preferences
                    AFTER INSERT ON conversations WHEN NEW.conversation_kind IN (0,2) AND NEW.is_hidden_local=0
                    BEGIN
                        UPDATE conversations SET
                            is_pinned=COALESCE((SELECT value=1 FROM owner_conversation_preferences
                                                WHERE chat_id=NEW.chat_id AND field=0),is_pinned),
                            is_archived=COALESCE((SELECT value=2 FROM owner_conversation_preferences
                                                   WHERE chat_id=NEW.chat_id AND field=0),is_archived),
                            is_muted=COALESCE((SELECT value FROM owner_conversation_preferences
                                                 WHERE chat_id=NEW.chat_id AND field=1),is_muted)
                        WHERE chat_id=NEW.chat_id;
                    END;

                    CREATE TRIGGER IF NOT EXISTS apply_owner_read_marker
                    AFTER INSERT ON events
                    WHEN EXISTS(SELECT 1 FROM owner_read_markers WHERE chat_id=NEW.chat_id AND event_id=NEW.event_id)
                    BEGIN
                        UPDATE events SET is_unread=0
                        WHERE event_id=NEW.event_id AND expires_at IS NULL AND event_type IN ('text','attachment')
                            AND EXISTS(SELECT 1 FROM owner_read_markers WHERE chat_id=NEW.chat_id AND event_id=NEW.event_id
                                       AND expires_at>unixepoch());
                        DELETE FROM owner_read_markers WHERE chat_id=NEW.chat_id AND event_id=NEW.event_id;
                    END;
                    """;
                syncTriggers.ExecuteNonQuery();
            }
            using (var oldOutbox = conn.CreateCommand())
            {
                oldOutbox.Transaction = tx;
                oldOutbox.CommandText = "SELECT 1 FROM sqlite_schema WHERE type='table' AND name='saved_sync_outbox';";
                if (oldOutbox.ExecuteScalar() is not null)
                {
                    oldOutbox.CommandText = """
                        INSERT INTO owner_sync_outbox(event_id,target_device_id,kind,body_text,target_event_id,
                            logical_sequence,created_at,delivery_id,sealed_bytes,payload_digest,expires_at,accepted)
                        SELECT event_id,target_device_id,kind,CASE WHEN accepted=0 THEN body_text ELSE '' END,
                            target_event_id,logical_sequence,created_at,delivery_id,
                            CASE WHEN accepted=0 THEN sealed_bytes END,payload_digest,expires_at,accepted
                        FROM saved_sync_outbox;
                        DROP TABLE saved_sync_outbox;
                        """;
                    oldOutbox.ExecuteNonQuery();
                }
            }
            using (var fkCheck = conn.CreateCommand())
            {
                fkCheck.Transaction = tx;
                fkCheck.CommandText = "PRAGMA foreign_key_check;";
                if (fkCheck.ExecuteScalar() is not null)
                    throw new InvalidDataException("Foreign key violations after schema migration.");
            }
            CreateHistoryRevisions(conn, tx);
            using (var privacy = conn.CreateCommand())
            {
                privacy.Transaction = tx;
                privacy.CommandText = """
                    INSERT OR IGNORE INTO local_privacy(id, lock_mode, screen_protection) VALUES(1, 0, $protect);
                    """;
                privacy.Parameters.AddWithValue("$protect", schemaVersion == 0 ? 1 : 0);
                privacy.ExecuteNonQuery();
            }
            using (var version = conn.CreateCommand())
            {
                version.Transaction = tx;
                version.CommandText = "CREATE INDEX IF NOT EXISTS idx_events_chat_seq ON events(chat_id, logical_seq);";
                version.ExecuteNonQuery();
                version.CommandText = $"PRAGMA user_version = {CurrentSchemaVersion};";
                version.ExecuteNonQuery();
            }
            tx.Commit();
        }
        catch
        {
            try { tx.Rollback(); } catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { }
            throw;
        }
        finally
        {
            Exec(conn, "PRAGMA foreign_keys = ON;");
        }
    }

    // A vault already at the current schema only needs the per-open hygiene that
    // EnsureSchema also performs; skipping the DDL keeps a warm open quick.
    private static void RunOpenMaintenance(SqliteConnection conn)
    {
        // Keep foreign keys off for table rebuilds so DROP TABLE conversations does
        // not cascade-delete draft_attachments; verify before commit.
        Exec(conn, "PRAGMA foreign_keys = OFF;");
        using var tx = conn.BeginTransaction(System.Data.IsolationLevel.Serializable);
        try
        {
            using (var groupLeaves = conn.CreateCommand())
            {
                groupLeaves.Transaction = tx;
                groupLeaves.CommandText = """
                    CREATE TABLE IF NOT EXISTS group_leave_tombstones (
                        chat_id TEXT NOT NULL,
                        account_id BLOB NOT NULL CHECK(length(account_id)=32),
                        revision INTEGER NOT NULL,
                        PRIMARY KEY(chat_id, account_id)
                    );
                    """;
                groupLeaves.ExecuteNonQuery();
            }
            using (var abandoned = conn.CreateCommand())
            {
                abandoned.Transaction = tx;
                // The writer lock proves no forward from the previous process is still running.
                abandoned.CommandText = """
                    DELETE FROM staged_attachment_chunks WHERE attachment_id IN (SELECT id FROM staged_attachments WHERE is_forward=1);
                    DELETE FROM draft_attachments WHERE attachment_id IN (SELECT id FROM staged_attachments WHERE is_forward=1);
                    DELETE FROM pending_attachment_sends WHERE attachment_id IN (SELECT id FROM staged_attachments WHERE is_forward=1);
                    DELETE FROM staged_attachments WHERE is_forward=1;
                    """;
                abandoned.ExecuteNonQuery();
            }
            using (var prune = conn.CreateCommand())
            {
                prune.Transaction = tx;
                prune.CommandText = """
                    DELETE FROM group_order_checkpoints AS checkpoint
                    WHERE NOT EXISTS (SELECT 1 FROM mls_groups g WHERE g.group_id_hex = checkpoint.group_id_hex)
                       OR EXISTS (
                           SELECT 1 FROM group_order_checkpoints newer
                           WHERE newer.group_id_hex = checkpoint.group_id_hex
                             AND newer.parent_epoch > checkpoint.parent_epoch
                       );
                    """;
                prune.ExecuteNonQuery();
            }
            using (var draftRevisions = conn.CreateCommand())
            {
                draftRevisions.Transaction = tx;
                // Raw inserts and old rows start at revision 0; give them a durable revision.
                draftRevisions.CommandText = "UPDATE drafts SET revision = (SELECT COALESCE(MAX(revision), 0) FROM drafts) + rowid WHERE revision = 0;";
                draftRevisions.ExecuteNonQuery();
            }
            EnsureColumn(conn, tx, "local_privacy", "show_account_name_on_lock_screen",
                "INTEGER NOT NULL DEFAULT 0 CHECK (show_account_name_on_lock_screen IN (0, 1))");
            EnsureColumn(conn, tx, "local_privacy", "online_status_visibility",
                "INTEGER NOT NULL DEFAULT 0 CHECK (online_status_visibility IN (0, 1, 2))");
            EnsureColumn(conn, tx, "local_privacy", "show_typing_indicators",
                "INTEGER NOT NULL DEFAULT 1 CHECK (show_typing_indicators IN (0, 1))");
            EnsureColumn(conn, tx, "local_privacy", "show_group_typing_indicators",
                "INTEGER NOT NULL DEFAULT 0 CHECK (show_group_typing_indicators IN (0, 1))");
            EnsureColumn(conn, tx, "local_profile", "profile_revision", "INTEGER NOT NULL DEFAULT 0");
            using (var checkSql = conn.CreateCommand())
            {
                checkSql.Transaction = tx;
                checkSql.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name='conversations';";
                if (checkSql.ExecuteScalar() is string ddl && ddl.Contains("IN(0,1)", StringComparison.OrdinalIgnoreCase))
                {
                    using var rebuild = conn.CreateCommand();
                    rebuild.Transaction = tx;
                    rebuild.CommandText = """
                        CREATE TABLE conversations_v7 (
                            chat_id TEXT PRIMARY KEY,
                            peer_account_id BLOB NOT NULL,
                            group_id_hex TEXT NOT NULL,
                            is_pinned INTEGER NOT NULL DEFAULT 0,
                            is_muted INTEGER NOT NULL DEFAULT 0,
                            is_archived INTEGER NOT NULL DEFAULT 0,
                            last_activity INTEGER NOT NULL,
                            is_hidden_local INTEGER NOT NULL DEFAULT 0,
                            conversation_kind INTEGER NOT NULL DEFAULT 0 CHECK(conversation_kind IN(0,1,2))
                        );
                        INSERT INTO conversations_v7(chat_id, peer_account_id, group_id_hex, is_pinned, is_muted, is_archived, last_activity, is_hidden_local, conversation_kind)
                            SELECT chat_id, peer_account_id, group_id_hex, is_pinned, is_muted, is_archived, last_activity, is_hidden_local, conversation_kind FROM conversations;
                        DROP TABLE conversations;
                        ALTER TABLE conversations_v7 RENAME TO conversations;
                        """;
                    rebuild.ExecuteNonQuery();
                }
            }
            PruneDeliveryDedupInTx(conn, tx);
            SanitizePreviousReceiveStatesOnOpen(conn, tx);
            using (var fkCheck = conn.CreateCommand())
            {
                fkCheck.Transaction = tx;
                fkCheck.CommandText = "PRAGMA foreign_key_check;";
                if (fkCheck.ExecuteScalar() is not null)
                    throw new InvalidDataException("Foreign key violations during open maintenance.");
            }
            tx.Commit();
        }
        catch
        {
            try { tx.Rollback(); } catch (Exception ex) when (ex is SqliteException or InvalidOperationException) { }
            throw;
        }
        finally
        {
            Exec(conn, "PRAGMA foreign_keys = ON;");
        }
    }
    private static int ReadSchemaVersion(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private static bool EnsureColumn(SqliteConnection conn, SqliteTransaction tx, string table, string column, string definition)
    {
        using var check = conn.CreateCommand();
        check.Transaction = tx;
        check.CommandText = $"SELECT count(*) FROM pragma_table_info('{table}') WHERE name='{column}';";
        if (Convert.ToInt32(check.ExecuteScalar()) != 0)
            return false;
        using var alter = conn.CreateCommand();
        alter.Transaction = tx;
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
        return true;
    }

    private static void MigrateStagedAttachments(SqliteConnection conn, SqliteTransaction tx)
    {
        // The old table only accepted oversized text. Copy both tables together so
        // interrupted migration cannot lose a staged draft or break its foreign key.
        // EnsureSchema runs with foreign keys off (checked before commit):
        // dropping the old parent would otherwise cascade-delete the draft
        // links in draft_attachments.
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE staged_attachments_next (
                id BLOB PRIMARY KEY NOT NULL CHECK(length(id)=16),
                group_id BLOB NOT NULL CHECK(length(group_id)=32),
                byte_count INTEGER NOT NULL CHECK(byte_count BETWEEN 1 AND 8388608),
                file_name TEXT NULL, file_kind INTEGER NULL
            );
            CREATE TABLE staged_attachment_chunks_next (
                attachment_id BLOB NOT NULL REFERENCES staged_attachments(id) ON DELETE CASCADE,
                chunk_index INTEGER NOT NULL CHECK(chunk_index BETWEEN 0 AND 31),
                key BLOB NOT NULL CHECK(length(key)=32),
                nonce BLOB NOT NULL CHECK(length(nonce)=12),
                digest BLOB NOT NULL CHECK(length(digest)=48),
                ciphertext BLOB NOT NULL CHECK(length(ciphertext) BETWEEN 17 AND 262160),
                PRIMARY KEY(attachment_id,chunk_index)
            );
            INSERT INTO staged_attachments_next(id,group_id,byte_count)
                SELECT id,group_id,byte_count FROM staged_attachments;
            INSERT INTO staged_attachment_chunks_next SELECT * FROM staged_attachment_chunks;
            DROP TABLE staged_attachment_chunks;
            DROP TABLE staged_attachments;
            ALTER TABLE staged_attachments_next RENAME TO staged_attachments;
            ALTER TABLE staged_attachment_chunks_next RENAME TO staged_attachment_chunks;
            """;
        cmd.ExecuteNonQuery();
    }

    private static void MigrateDraftAttachments(SqliteConnection conn, SqliteTransaction tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT pk FROM pragma_table_info('draft_attachments') WHERE name='attachment_id';";
        if (Convert.ToInt32(cmd.ExecuteScalar()) == 2) return;
        cmd.CommandText = """
            CREATE TABLE draft_attachments_next (
                chat_id TEXT NOT NULL REFERENCES conversations(chat_id) ON DELETE CASCADE,
                attachment_id BLOB NOT NULL UNIQUE REFERENCES staged_attachments(id) ON DELETE CASCADE,
                PRIMARY KEY(chat_id,attachment_id)
            );
            INSERT INTO draft_attachments_next SELECT chat_id,attachment_id FROM draft_attachments;
            DROP TABLE draft_attachments;
            ALTER TABLE draft_attachments_next RENAME TO draft_attachments;
            """;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        mutex.Wait();
        try
        {
            if (connection is not null)
            {
                try { Exec(connection, "PRAGMA shrink_memory;"); } catch (SqliteException) { }
                connection.Close();
                connection.Dispose();
                connection = null;
            }
            writerLock.Dispose();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(keyFingerprint);
            mutex.Release();
            mutex.Dispose();
        }
    }
}
