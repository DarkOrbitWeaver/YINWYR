using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Storage;

// Single-writer SQLite3 Multiple Ciphers (SQLCipher v4) local encrypted vault.
// Fails closed on missing/wrong key or codec error; never opens a plaintext fallback.
public sealed partial class EncryptedVault : IDisposable
{
    private static readonly Lazy<bool> SqliteReady = new(() =>
    {
        SQLitePCL.Batteries_V2.Init();
        return true;
    });

    private readonly string dbPath;
    private readonly FileStream writerLock;
    private readonly SemaphoreSlim mutex = new(1, 1);
    private SqliteConnection? connection;
    private bool disposed;

    private EncryptedVault(string dbPath, FileStream writerLock, SqliteConnection connection)
    {
        this.dbPath = dbPath;
        this.writerLock = writerLock;
        this.connection = connection;
    }

    public static string GenerateRandomVaultFileName() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant() + ".vault";

    public static EncryptedVault OpenOrCreate(string dbPath, ReadOnlySpan<byte> raw256BitKey)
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
            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = fullPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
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

            EnsureSchema(conn);
            return new EncryptedVault(fullPath, lockStream, conn);
        }
        catch
        {
            conn?.Dispose();
            lockStream.Dispose();
            throw;
        }
    }

    public T RunWriteTransaction<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        mutex.Wait();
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
                try { tx.Rollback(); } catch (SqliteException) { }
                throw;
            }
        }
        finally
        {
            mutex.Release();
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
        mutex.Wait();
        try
        {
            var conn = connection ?? throw new ObjectDisposedException(nameof(EncryptedVault));
            return action(conn);
        }
        finally
        {
            mutex.Release();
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

    private static void EnsureSchema(SqliteConnection conn)
    {
        Exec(conn, """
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
                updated_at INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS invitations (
                invite_id BLOB PRIMARY KEY,
                account_id BLOB NOT NULL,
                display_name TEXT NOT NULL,
                handle TEXT NOT NULL,
                is_incoming INTEGER NOT NULL,
                status_text TEXT NOT NULL,
                payload_blob BLOB NOT NULL,
                expires_at INTEGER NOT NULL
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
                updated_at INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS conversations (
                chat_id TEXT PRIMARY KEY,
                peer_account_id BLOB NOT NULL,
                group_id_hex TEXT NOT NULL,
                is_pinned INTEGER NOT NULL DEFAULT 0,
                is_muted INTEGER NOT NULL DEFAULT 0,
                is_archived INTEGER NOT NULL DEFAULT 0,
                last_activity INTEGER NOT NULL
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

            CREATE INDEX IF NOT EXISTS idx_events_chat_time ON events(chat_id, created_at, logical_seq);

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

            CREATE TABLE IF NOT EXISTS sync_staging (
                object_id TEXT PRIMARY KEY,
                generation INTEGER NOT NULL,
                chunk_index INTEGER NOT NULL,
                total_chunks INTEGER NOT NULL,
                wrapped_data_key BLOB NOT NULL,
                nonce BLOB NOT NULL,
                ciphertext BLOB NOT NULL,
                digest BLOB NOT NULL,
                uploaded INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS drafts (
                chat_id TEXT PRIMARY KEY,
                draft_text TEXT NOT NULL,
                updated_at INTEGER NOT NULL
            );
            """);
        using var schema = conn.CreateCommand();
        schema.CommandText = "SELECT count(*) FROM pragma_table_info('delivery_dedup') WHERE name='digest'";
        if (Convert.ToInt32(schema.ExecuteScalar()) == 0)
            Exec(conn, "ALTER TABLE delivery_dedup ADD COLUMN digest BLOB NULL;");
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
            mutex.Release();
            mutex.Dispose();
        }
    }
}
