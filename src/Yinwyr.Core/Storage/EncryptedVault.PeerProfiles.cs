using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Storage;

public sealed record PeerProfileRecord(
    byte[] AccountId,
    long Revision,
    string? DisplayName,
    byte[]? AvatarBytes,
    byte[]? AvatarSha256,
    ProfileVisibility Visibility,
    long UpdatedAtUnixSeconds);

public sealed partial class EncryptedVault
{
    public const int MaxSyncedAvatarBytes = 24_576;

    // Stores a contact's profile update only when its revision is strictly newer.
    public bool UpsertPeerProfile(
        byte[] accountId,
        long revision,
        string? displayName,
        byte[]? avatarBytes,
        byte[]? avatarSha256,
        ProfileVisibility visibility,
        long updatedAtUnixSeconds)
    {
        if (accountId.Length != 32) throw new ArgumentException("Account ID must be 32 bytes.", nameof(accountId));
        if (revision <= 0) return false;
        if (!Enum.IsDefined(visibility)) return false;

        string? normalizedName = null;
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            string trimmed = displayName.Trim();
            if (trimmed.Length > 64) return false;
            try { normalizedName = HandleRules.ValidateDisplayName(trimmed, 64); }
            catch (Exception ex) when (ex is ReservedNameException or ArgumentException) { return false; }
        }

        if (avatarBytes is { Length: > MaxSyncedAvatarBytes }) return false;
        byte[]? hashToStore = null;
        if (avatarBytes is { Length: > 0 })
        {
            byte[] computed = SHA256.HashData(avatarBytes);
            if (avatarSha256 is { Length: 32 } && !CryptographicOperations.FixedTimeEquals(computed, avatarSha256))
                return false;
            hashToStore = computed;
        }
        else if (avatarSha256 is not null && avatarSha256.Length != 0)
        {
            return false;
        }

        return RunWriteTransaction((conn, tx) =>
            UpsertPeerProfileInTx(conn, tx, accountId, revision, normalizedName, avatarBytes, hashToStore, visibility, updatedAtUnixSeconds));
    }

    internal static bool UpsertPeerProfileInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        byte[] accountId,
        long revision,
        string? normalizedName,
        byte[]? avatarBytes,
        byte[]? hashToStore,
        ProfileVisibility visibility,
        long updatedAtUnixSeconds)
    {
        using (var check = conn.CreateCommand())
        {
            check.Transaction = tx;
            check.CommandText = "SELECT revision FROM peer_profiles WHERE account_id = $aid;";
            check.Parameters.AddWithValue("$aid", accountId);
            object? existing = check.ExecuteScalar();
            if (existing is not null && existing is not DBNull && Convert.ToInt64(existing) >= revision)
                return false;
        }

        bool hidden = visibility == ProfileVisibility.Nobody;
        if (hidden)
        {
            normalizedName = null;
            avatarBytes = null;
            hashToStore = null;
        }

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO peer_profiles(account_id, revision, display_name, avatar_bytes, avatar_sha256, visibility, updated_at)
            VALUES($aid, $rev, $name, $avatar, $hash, $vis, $ts)
            ON CONFLICT(account_id) DO UPDATE SET
                revision = excluded.revision,
                display_name = excluded.display_name,
                avatar_bytes = excluded.avatar_bytes,
                avatar_sha256 = excluded.avatar_sha256,
                visibility = excluded.visibility,
                updated_at = excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$aid", accountId);
        cmd.Parameters.AddWithValue("$rev", revision);
        cmd.Parameters.AddWithValue("$name", (object?)normalizedName ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$avatar", (object?)avatarBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$hash", (object?)hashToStore ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$vis", (int)visibility);
        cmd.Parameters.AddWithValue("$ts", updatedAtUnixSeconds);
        cmd.ExecuteNonQuery();

        if (hidden)
        {
            ClearHiddenPeerProfilesInTx(conn, tx, accountId);
        }
        else if (normalizedName is not null)
        {
            using var contact = conn.CreateCommand();
            contact.Transaction = tx;
            contact.CommandText = "UPDATE contacts SET display_name = $name WHERE account_id = $aid;";
            contact.Parameters.AddWithValue("$name", normalizedName);
            contact.Parameters.AddWithValue("$aid", accountId);
            contact.ExecuteNonQuery();
        }
        return true;
    }

    private static void ClearHiddenPeerProfilesInTx(SqliteConnection conn, SqliteTransaction tx, byte[]? accountId = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        string affectedAccounts = accountId is null
            ? "SELECT account_id FROM peer_profiles WHERE visibility = $hidden"
            : "SELECT $account";
        cmd.CommandText = $"""
            UPDATE peer_profiles SET display_name = NULL, avatar_bytes = NULL, avatar_sha256 = NULL
            WHERE account_id IN ({affectedAccounts})
              AND (display_name IS NOT NULL OR avatar_bytes IS NOT NULL OR avatar_sha256 IS NOT NULL);
            UPDATE contacts SET display_name = handle
            WHERE account_id IN ({affectedAccounts}) AND display_name <> handle;
            UPDATE group_members SET display_name = COALESCE(
                (SELECT contacts.handle FROM contacts WHERE contacts.account_id = group_members.account_id), handle)
            WHERE account_id IN ({affectedAccounts});
            """;
        if (accountId is null) cmd.Parameters.AddWithValue("$hidden", (int)ProfileVisibility.Nobody);
        else cmd.Parameters.AddWithValue("$account", accountId);
        cmd.ExecuteNonQuery();
    }

    internal bool TryUpsertPeerProfileInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        byte[] accountId,
        long revision,
        string? displayName,
        byte[]? avatarBytes,
        byte[]? avatarSha256,
        ProfileVisibility visibility,
        long updatedAtUnixSeconds)
    {
        if (accountId.Length != 32 || revision <= 0 || !Enum.IsDefined(visibility)) return false;
        string? normalizedName = null;
        if (!string.IsNullOrWhiteSpace(displayName))
        {
            string trimmed = displayName.Trim();
            if (trimmed.Length > 64) return false;
            try { normalizedName = HandleRules.ValidateDisplayName(trimmed, 64); }
            catch (Exception ex) when (ex is ReservedNameException or ArgumentException) { return false; }
        }
        if (avatarBytes is { Length: > MaxSyncedAvatarBytes }) return false;
        byte[]? hashToStore = null;
        if (avatarBytes is { Length: > 0 })
        {
            byte[] computed = SHA256.HashData(avatarBytes);
            if (avatarSha256 is { Length: 32 } && !CryptographicOperations.FixedTimeEquals(computed, avatarSha256))
                return false;
            hashToStore = computed;
        }
        else if (avatarSha256 is not null && avatarSha256.Length != 0)
        {
            return false;
        }
        return UpsertPeerProfileInTx(conn, tx, accountId, revision, normalizedName, avatarBytes, hashToStore, visibility, updatedAtUnixSeconds);
    }

    public PeerProfileRecord? ReadPeerProfile(byte[] accountId)
    {
        if (accountId.Length != 32) return null;
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT account_id, revision, display_name, avatar_bytes, avatar_sha256, visibility, updated_at
                FROM peer_profiles WHERE account_id = $aid;
                """;
            cmd.Parameters.AddWithValue("$aid", accountId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return new PeerProfileRecord(
                r.GetFieldValue<byte[]>(0),
                r.GetInt64(1),
                r.IsDBNull(2) ? null : r.GetString(2),
                r.IsDBNull(3) ? null : r.GetFieldValue<byte[]>(3),
                r.IsDBNull(4) ? null : r.GetFieldValue<byte[]>(4),
                (ProfileVisibility)r.GetInt64(5),
                r.GetInt64(6));
        });
    }

    public long ReadPeerProfileRevision(byte[] accountId)
    {
        if (accountId.Length != 32) return 0;
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT revision FROM peer_profiles WHERE account_id = $aid;";
            cmd.Parameters.AddWithValue("$aid", accountId);
            object? value = cmd.ExecuteScalar();
            return value is null || value is DBNull ? 0L : Convert.ToInt64(value);
        });
    }

    public (byte[] AvatarBytes, long Revision)? ReadPeerAvatar(byte[] accountId)
    {
        if (accountId.Length != 32) return null;
        return RunRead<(byte[], long)?>(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT avatar_bytes, revision FROM peer_profiles WHERE account_id = $aid AND avatar_bytes IS NOT NULL;";
            cmd.Parameters.AddWithValue("$aid", accountId);
            using var r = cmd.ExecuteReader();
            if (!r.Read() || r.IsDBNull(0)) return null;
            return (r.GetFieldValue<byte[]>(0), r.GetInt64(1));
        });
    }
}
