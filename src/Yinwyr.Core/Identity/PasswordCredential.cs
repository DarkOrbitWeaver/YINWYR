using System.Security.Cryptography;
using System.Text;

namespace Yinwyr.Core.Identity;

public sealed record AccountPasswordCheck(bool IsValid, string? ErrorMessage);

// Account password rules follow the ordinary long-password policy: eight to
// 128 normalized characters, spaces allowed, no composition checklist. The
// password only authenticates service access; it never unlocks the local vault.
public static class AccountPassword
{
    public const int MinLength = 8;
    public const int MaxLength = 128;
    public const int KdfIterations = 600_000;
    public const int SaltLength = 16;
    public const int KeyLength = 32;

    public static AccountPasswordCheck Validate(string? password)
    {
        if (string.IsNullOrEmpty(password))
            return new AccountPasswordCheck(false, "Use at least 8 characters.");

        string normalized = password.Normalize(NormalizationForm.FormC);
        if (string.IsNullOrWhiteSpace(normalized))
            return new AccountPasswordCheck(false, "Use at least 8 characters.");

        int count = 0;
        foreach (Rune _ in normalized.EnumerateRunes())
        {
            count++;
            if (count > MaxLength)
                return new AccountPasswordCheck(false, "Use 128 characters or fewer.");
        }
        return count < MinLength
            ? new AccountPasswordCheck(false, "Use at least 8 characters.")
            : new AccountPasswordCheck(true, null);
    }

    public static byte[] DeriveKey(string password, ReadOnlySpan<byte> salt)
    {
        AccountPasswordCheck check = Validate(password);
        if (!check.IsValid) throw new ArgumentException(check.ErrorMessage, nameof(password));
        if (salt.Length != SaltLength) throw new ArgumentException("Invalid password salt.", nameof(salt));

        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC));
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(utf8, salt, KdfIterations, HashAlgorithmName.SHA256, KeyLength);
        }
        finally { CryptographicOperations.ZeroMemory(utf8); }
    }
}