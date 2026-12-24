using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Media;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Storage;

public sealed class LocalProfileException(string message) : Exception(message);

public sealed partial class EncryptedVault
{
    public const int MaxLocalProfileAvatarBytes = 1024 * 1024;

    public LocalProfile ReadLocalProfile() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT display_name_override, avatar_image, profile_visibility FROM local_profile WHERE id=1;";
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return new LocalProfile(null, null, ProfileVisibility.Everyone);

        string? displayName = row.IsDBNull(0) ? null : row.GetString(0);
        if (displayName is not null)
        {
            try
            {
                if (displayName.Length == 0 || HandleRules.ValidateDisplayName(displayName, 64) != displayName)
                    throw new InvalidDataException("The local profile name is malformed.");
            }
            catch (Exception ex) when (ex is ReservedNameException or ArgumentException)
            {
                throw new InvalidDataException("The local profile name is malformed.");
            }
        }
        byte[]? avatar = row.IsDBNull(1) ? null : row.GetFieldValue<byte[]>(1);
        if (avatar is { Length: > MaxLocalProfileAvatarBytes })
            throw new InvalidDataException("The local profile image is too large.");
        long visRaw = row.GetInt64(2);
        if (visRaw is < 0 or > 2)
            throw new InvalidDataException("The local profile visibility is malformed.");
        return new LocalProfile(displayName, avatar, (ProfileVisibility)visRaw);
    });

    private static string? NormalizeDisplayNameInput(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName)) return null;
        string trimmed = displayName.Trim();
        if (trimmed.Length is < 1 or > 64)
            throw new LocalProfileException("Choose a display name with 1 to 64 characters.");
        string normalized;
        try
        {
            normalized = HandleRules.ValidateDisplayName(trimmed, 64);
        }
        catch (ReservedNameException ex)
        {
            throw new LocalProfileException(ex.Message);
        }
        if (normalized.Length == 0)
            throw new LocalProfileException("Choose a display name with 1 to 64 printable characters.");
        return normalized;
    }

    private static void SyncAccountMetaDisplayName(Microsoft.Data.Sqlite.SqliteConnection conn, Microsoft.Data.Sqlite.SqliteTransaction tx, string? displayNameOverride)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = displayNameOverride is null
            ? "UPDATE account_meta SET display_name = handle WHERE id = 1;"
            : "UPDATE account_meta SET display_name = $name WHERE id = 1;";
        if (displayNameOverride is not null)
            cmd.Parameters.AddWithValue("$name", displayNameOverride);
        cmd.ExecuteNonQuery();
    }

    public void SetLocalProfileDisplayName(string? displayName)
    {
        string? normalized = NormalizeDisplayNameInput(displayName);
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_profile(id, display_name_override, profile_revision)
                VALUES(1, $name, 1)
                ON CONFLICT(id) DO UPDATE SET display_name_override=excluded.display_name_override,
                    profile_revision=local_profile.profile_revision + 1;
                """;
            cmd.Parameters.AddWithValue("$name", (object?)normalized ?? DBNull.Value);
            cmd.ExecuteNonQuery();
            SyncAccountMetaDisplayName(conn, tx, normalized);
        });
    }

    public void SetLocalProfileVisibility(ProfileVisibility visibility)
    {
        if (!Enum.IsDefined(visibility))
            throw new ArgumentOutOfRangeException(nameof(visibility));
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_profile(id, profile_visibility, profile_revision)
                VALUES(1, $vis, 1)
                ON CONFLICT(id) DO UPDATE SET profile_visibility=excluded.profile_visibility,
                    profile_revision=local_profile.profile_revision + 1;
                """;
            cmd.Parameters.AddWithValue("$vis", (int)visibility);
            cmd.ExecuteNonQuery();
        });
    }

    public void SetLocalProfileAvatar(string? fileName, byte[]? encoded)
    {
        byte[]? cleaned = PrepareAvatarImage(fileName, encoded);
        try
        {
            RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO local_profile(id, avatar_image, profile_revision)
                    VALUES(1, $avatar, 1)
                    ON CONFLICT(id) DO UPDATE SET avatar_image=excluded.avatar_image,
                        profile_revision=local_profile.profile_revision + 1;
                    """;
                cmd.Parameters.AddWithValue("$avatar", (object?)cleaned ?? DBNull.Value);
                cmd.ExecuteNonQuery();
            });
        }
        finally
        {
            if (cleaned is not null) CryptographicOperations.ZeroMemory(cleaned);
        }
    }

    // Saves display name, optional photo change (set/remove/keep) and visibility in one atomic transaction.
    public void SetLocalProfileBatch(
        string? displayName,
        bool updateAvatar,
        string? avatarFileName,
        byte[]? avatarEncoded,
        ProfileVisibility visibility)
    {
        if (!Enum.IsDefined(visibility))
            throw new ArgumentOutOfRangeException(nameof(visibility));
        string? normalizedName = NormalizeDisplayNameInput(displayName);
        byte[]? cleanedAvatar = updateAvatar ? PrepareAvatarImage(avatarFileName, avatarEncoded) : null;
        try
        {
            RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                if (updateAvatar)
                {
                    cmd.CommandText = """
                        INSERT INTO local_profile(id, display_name_override, avatar_image, profile_visibility, profile_revision)
                        VALUES(1, $name, $avatar, $vis, 1)
                        ON CONFLICT(id) DO UPDATE SET
                            display_name_override=excluded.display_name_override,
                            avatar_image=excluded.avatar_image,
                            profile_visibility=excluded.profile_visibility,
                            profile_revision=local_profile.profile_revision + 1;
                        """;
                    cmd.Parameters.AddWithValue("$avatar", (object?)cleanedAvatar ?? DBNull.Value);
                }
                else
                {
                    cmd.CommandText = """
                        INSERT INTO local_profile(id, display_name_override, profile_visibility, profile_revision)
                        VALUES(1, $name, $vis, 1)
                        ON CONFLICT(id) DO UPDATE SET
                            display_name_override=excluded.display_name_override,
                            profile_visibility=excluded.profile_visibility,
                            profile_revision=local_profile.profile_revision + 1;
                        """;
                }
                cmd.Parameters.AddWithValue("$name", (object?)normalizedName ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$vis", (int)visibility);
                cmd.ExecuteNonQuery();
                SyncAccountMetaDisplayName(conn, tx, normalizedName);
            });
        }
        finally
        {
            if (cleanedAvatar is not null) CryptographicOperations.ZeroMemory(cleanedAvatar);
        }
    }

    public long ReadLocalProfileRevision() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT profile_revision FROM local_profile WHERE id=1;";
        object? value = cmd.ExecuteScalar();
        return value is null || value is DBNull ? 0L : Convert.ToInt64(value);
    });

    private static byte[]? PrepareAvatarImage(string? fileName, byte[]? encoded)
    {
        if (fileName is null && encoded is not null)
            throw new ArgumentException("A file name is required for a profile photo.", nameof(fileName));
        if (fileName is null) return null;
        if (string.IsNullOrWhiteSpace(fileName))
            throw new ArgumentException("A valid file name is required for a profile photo.", nameof(fileName));
        if (encoded is null)
            throw new ArgumentNullException(nameof(encoded));
        if (encoded.Length == 0)
            throw new LocalProfileException("The profile photo is empty.");
        if (encoded.Length > AttachmentDraft.MaxFileBytes)
            throw new LocalProfileException("The profile photo is over 8 MB.");
        byte[] cleaned;
        try
        {
            cleaned = AttachmentMetadataCleaner.Clean(fileName, encoded);
        }
        catch (InvalidDataException)
        {
            throw new LocalProfileException("That profile photo could not be read. Choose a valid JPEG, PNG or WebP photo.");
        }
        if (cleaned.Length > MaxLocalProfileAvatarBytes)
        {
            CryptographicOperations.ZeroMemory(cleaned);
            throw new LocalProfileException("The cleaned profile photo must be no larger than 1 MB.");
        }
        return cleaned;
    }
}
