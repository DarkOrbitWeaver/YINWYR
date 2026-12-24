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
        cmd.CommandText = "SELECT display_name_override, avatar_image FROM local_profile WHERE id=1;";
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return new LocalProfile(null, null);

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
        return new LocalProfile(displayName, avatar);
    });

    public void SetLocalProfileDisplayName(string? displayName)
    {
        string? normalized;
        if (string.IsNullOrWhiteSpace(displayName))
        {
            normalized = null;
        }
        else
        {
            string trimmed = displayName.Trim();
            if (trimmed.Length is < 1 or > 64)
                throw new LocalProfileException("Choose a display name with 1 to 64 characters.");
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
        }
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_profile(id, display_name_override)
                VALUES(1, $name)
                ON CONFLICT(id) DO UPDATE SET display_name_override=excluded.display_name_override;
                """;
            cmd.Parameters.AddWithValue("$name", (object?)normalized ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        });
    }

    public void SetLocalProfileAvatar(string? fileName, byte[]? encoded)
    {
        if (fileName is null && encoded is not null)
            throw new ArgumentException("A file name is required for a profile photo.", nameof(fileName));
        byte[]? cleaned = null;
        if (fileName is not null)
        {
            if (string.IsNullOrWhiteSpace(fileName))
                throw new ArgumentException("A valid file name is required for a profile photo.", nameof(fileName));
            if (encoded is null)
                throw new ArgumentNullException(nameof(encoded));
            if (encoded.Length == 0)
                throw new LocalProfileException("The profile photo is empty.");
            if (encoded.Length > AttachmentDraft.MaxFileBytes)
                throw new LocalProfileException("The profile photo is over 8 MB.");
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
        }
        try
        {
            RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO local_profile(id, avatar_image)
                    VALUES(1, $avatar)
                    ON CONFLICT(id) DO UPDATE SET avatar_image=excluded.avatar_image;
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
}
