using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

// The upgrade window. The oldest released vault opens directly on this version, skipping every
// version in between, and an upgrade that stops part-way leaves the old vault intact for a retry.
public sealed class OldestSupportedVaultTests
{
    // Every column the oldest release wrote for the data a person would notice losing:
    // account and keys, devices, contacts, conversations, messages, attachments, drafts, queued sends, settings.
    private static readonly (string Table, string Columns)[] Preserved =
    [
        ("account_meta", "id, account_id, handle, display_name, own_device_id, is_approving_device, service_p256_priv, service_p256_pub, mls_sig_priv, mls_sig_pub, archive_writer_priv, archive_writer_pub, wrapped_admin_priv, head_digest, hw_recovery_gen, hw_sequence, hw_deletion_floor, hw_witness_ts, is_retired, is_frozen"),
        ("devices", "device_id, label, service_pub, mls_pub, archive_pub, added_at, is_approving, pending_removal"),
        ("contacts", "account_id, recovery_pub, handle, display_name, trust_state, inbox_write_cap, inbox_read_cap, fingerprint, added_note, is_friend, is_new_person, updated_at"),
        ("conversations", "chat_id, peer_account_id, group_id_hex, is_pinned, is_muted, is_archived, last_activity"),
        ("events", "event_id, chat_id, author_account_id, author_device_id, logical_seq, event_type, body_text, reply_to_id, delivery_state, created_at, expires_at, is_unread, is_deleted_local"),
        ("message_attachments", "event_id, group_id, manifest, file_name, file_kind, byte_count, caption"),
        ("drafts", "chat_id, draft_text, updated_at, revision"),
        ("pending_text_sends", "event_id, chat_id, peer_account_id, body_text, reply_to_id, created_at, logical_seq, delivery_state, reason"),
        ("local_appearance", "id, text_percent, enter_to_send, reduce_motion, theme"),
        ("local_notifications", "id, enabled, sound, show_previews"),
        ("local_privacy", "id, lock_mode, pin_hash, pin_salt, pin_iterations, screen_protection, verify_downloads, clean_media_metadata, pin_failures, show_account_name_on_lock_screen"),
        ("local_profile", "id, display_name_override, profile_visibility"),
        ("mls_groups", "group_id_hex, epoch, state_blob, sent_since_update, last_update_at, updated_at"),
        ("sync_state", "account_id, enabled, current_generation, deletion_floor, writer_sequence, head_digest, history_key, last_checkpoint_at, bytes_used"),
    ];

    [Fact]
    public void OldestSupportedVaultOpensDirectlyOnThisVersionWithItsDataIntact()
    {
        // The fixture is the version the window starts at. Moving the window means replacing the fixture.
        Assert.Equal(EncryptedVault.OldestSupportedSchemaVersion, OldestSupportedVaultFixture.SchemaVersion);
        Assert.True(EncryptedVault.OldestSupportedSchemaVersion < EncryptedVault.CurrentSchemaVersion);

        var directory = Directory.CreateTempSubdirectory("yinwyr-oldest-vault-");
        byte[] key = Convert.FromHexString(OldestSupportedVaultFixture.KeyHex);
        string path = Path.Combine(directory.FullName, "vault.db");
        try
        {
            CreateOldestVault(path);
            Dictionary<string, string> before;
            using (var raw = OpenRaw(path, create: false))
            {
                Assert.Equal(OldestSupportedVaultFixture.SchemaVersion, UserVersion(raw));
                before = Snapshot(raw);
            }

            // A vault file written by the release itself, with the same rows, can stand in for the rebuilt one.
            if (Environment.GetEnvironmentVariable("YINWYR_OLDEST_VAULT_FILE") is { Length: > 0 } released)
                File.Copy(released, path, overwrite: true);

            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                var (version, after, integrity, foreignKeys) = vault.RunRead(conn =>
                    (UserVersion(conn), Snapshot(conn), Scalar(conn, "PRAGMA integrity_check;"), Scalar(conn, "PRAGMA foreign_key_check;")));
                Assert.Equal(EncryptedVault.CurrentSchemaVersion, version);
                Assert.Equal(before, after);
                Assert.Equal("ok", integrity);
                Assert.Null(foreignKeys);

                // The product reads what the old version wrote, not only the raw rows.
                var account = vault.LoadAccountState();
                Assert.NotNull(account);
                Assert.Equal(Enumerable.Repeat((byte)0xA1, 32), account.AccountId);
                Assert.Equal(Enumerable.Repeat((byte)0xD1, 16), account.OwnDeviceId);
                Assert.Equal(Enumerable.Repeat((byte)0x15, 32), account.ArchiveWriterPrivateSeed);
                Assert.Single(vault.BuildWorkspaceSnapshot(false, false, summariesOnly: true).Conversations);
            }

            // A second open takes the path for a current vault and changes nothing either.
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
                Assert.Equal(before, vault.RunRead(Snapshot));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public void InterruptedUpgradeLeavesTheOldVaultIntactAndTheRetryCompletes()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-interrupted-upgrade-");
        byte[] key = Convert.FromHexString(OldestSupportedVaultFixture.KeyHex);
        string path = Path.Combine(directory.FullName, "vault.db");
        try
        {
            CreateOldestVault(path);
            Dictionary<string, string> before;
            string[] columnsBefore;
            using (var raw = OpenRaw(path, create: false))
            {
                // Stops the upgrade inside its transaction, on one of its last statements,
                // after it has already added columns and rebuilt tables.
                Exec(raw, "CREATE TRIGGER fixture_interrupt BEFORE INSERT ON local_privacy BEGIN SELECT RAISE(ABORT, 'interrupted'); END;");
                before = Snapshot(raw);
                columnsBefore = Columns(raw);
            }
            var oldTables = columnsBefore.Select(TableOf).ToHashSet(StringComparer.Ordinal);

            // Retrying while the fault persists is as safe as the first attempt.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                Assert.ThrowsAny<SqliteException>(() => EncryptedVault.OpenOrCreate(path, key).Dispose());

                using var raw = OpenRaw(path, create: false);
                Assert.Equal(OldestSupportedVaultFixture.SchemaVersion, UserVersion(raw));
                Assert.Equal(before, Snapshot(raw));
                Assert.Equal("ok", Scalar(raw, "PRAGMA integrity_check;"));

                // New, empty tables may already exist. Nothing the old version owns has changed shape,
                // so the old version could still open this vault too.
                string[] columnsNow = Columns(raw);
                Assert.Equal(columnsBefore, columnsNow.Where(c => oldTables.Contains(TableOf(c))));
                Assert.True(columnsNow.Length > columnsBefore.Length, "The upgrade stopped before doing any work.");
            }

            using (var raw = OpenRaw(path, create: false))
                Exec(raw, "DROP TRIGGER fixture_interrupt;");

            using var vault = EncryptedVault.OpenOrCreate(path, key);
            var (version, after) = vault.RunRead(conn => (UserVersion(conn), Snapshot(conn)));
            Assert.Equal(EncryptedVault.CurrentSchemaVersion, version);
            Assert.Equal(before, after);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    private static void CreateOldestVault(string path)
    {
        using var conn = OpenRaw(path, create: true);
        Exec(conn, OldestSupportedVaultFixture.SchemaSql);
        Exec(conn, "BEGIN;\n" + OldestSupportedVaultFixture.DataSql + "\nCOMMIT;");
        Exec(conn, $"PRAGMA user_version = {OldestSupportedVaultFixture.SchemaVersion};");
    }

    // Opens the file the way the vault does, without running the vault's schema upgrade.
    private static SqliteConnection OpenRaw(string path, bool create)
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Pooling = false,
        }.ConnectionString);
        conn.Open();
        Exec(conn, "PRAGMA cipher = 'sqlcipher';");
        Exec(conn, "PRAGMA legacy = 4;");
        Exec(conn, $"PRAGMA key = \"x'{OldestSupportedVaultFixture.KeyHex}'\";");
        _ = Scalar(conn, "SELECT count(*) FROM sqlite_master;");
        return conn;
    }

    private static Dictionary<string, string> Snapshot(SqliteConnection conn)
    {
        var tables = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (table, columns) in Preserved)
        {
            string row = string.Join(" || '|' || ", columns.Split(", ").Select(c => $"quote({c})"));
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"SELECT {row} FROM {table} ORDER BY 1;";
            using var reader = cmd.ExecuteReader();
            var rows = new List<string>();
            while (reader.Read()) rows.Add(reader.GetString(0));
            Assert.NotEmpty(rows);
            byte[] digest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", rows)));
            tables[table] = $"{rows.Count} rows {Convert.ToHexString(digest)}";
        }
        return tables;
    }

    private static string[] Columns(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.name || '.' || p.name FROM sqlite_master m JOIN pragma_table_info(m.name) p
            WHERE m.type = 'table' AND m.name NOT LIKE 'sqlite_%' ORDER BY 1;
            """;
        using var reader = cmd.ExecuteReader();
        var columns = new List<string>();
        while (reader.Read()) columns.Add(reader.GetString(0));
        return [.. columns];
    }

    private static string TableOf(string column) => column[..column.IndexOf('.')];

    private static int UserVersion(SqliteConnection conn) => Convert.ToInt32(Scalar(conn, "PRAGMA user_version;"));

    private static object? Scalar(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    private static void Exec(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
}
