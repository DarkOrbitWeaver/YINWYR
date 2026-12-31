using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;

namespace Yinwyr.Core.Identity;

public enum PasswordStrength { Weak = 0, Good = 1, Strong = 2 }

public sealed record AccountPasswordCheck(bool IsValid, string? ErrorMessage);

public readonly record struct Argon2idSettings(int MemoryKiB, int Iterations, int Parallelism)
{
    public static Argon2idSettings DefaultForPlatform() =>
        OperatingSystem.IsAndroid()
            ? new Argon2idSettings(MemoryKiB: 65_536, Iterations: 4, Parallelism: 2)
            : new Argon2idSettings(MemoryKiB: 131_072, Iterations: 3, Parallelism: 2);

    public bool IsSupported =>
        MemoryKiB is >= 16_384 and <= 524_288 &&
        Iterations is >= 1 and <= 20 &&
        Parallelism is >= 1 and <= 8;
}

// Account password rules follow the ordinary long-password policy: eight to
// 128 normalized characters, spaces allowed, no composition checklist.
// Service login and local vault wrapping derive independent domain-separated keys.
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

    // Simple offline strength indicator for signup guidance. Never rejects a valid password.
    public static PasswordStrength EstimateStrength(string? password)
    {
        if (string.IsNullOrEmpty(password)) return PasswordStrength.Weak;
        string normalized = password.Normalize(NormalizationForm.FormC);
        int length = 0;
        var distinct = new HashSet<int>();
        bool hasLower = false, hasUpper = false, hasDigit = false, hasOther = false;
        foreach (Rune rune in normalized.EnumerateRunes())
        {
            length++;
            distinct.Add(rune.Value);
            if (Rune.IsLower(rune)) hasLower = true;
            else if (Rune.IsUpper(rune)) hasUpper = true;
            else if (Rune.IsDigit(rune)) hasDigit = true;
            else hasOther = true;
        }
        if (length < 10 || distinct.Count < 5) return PasswordStrength.Weak;
        int classes = (hasLower ? 1 : 0) + (hasUpper ? 1 : 0) + (hasDigit ? 1 : 0) + (hasOther ? 1 : 0);
        if (length >= 16 || (length >= 12 && classes >= 3 && distinct.Count >= 8))
            return PasswordStrength.Strong;
        return classes >= 2 || length >= 12 ? PasswordStrength.Good : PasswordStrength.Weak;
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

    // Memory-hard Argon2id derivation with explicit domain separation so the server login key
    // and local vault key are cryptographically independent even for the same password.
    public static void DeriveArgon2id(string password, ReadOnlySpan<byte> salt, ReadOnlySpan<byte> domain,
        Argon2idSettings settings, Span<byte> output)
    {
        AccountPasswordCheck check = Validate(password);
        if (!check.IsValid) throw new ArgumentException(check.ErrorMessage, nameof(password));
        if (salt.Length < 16) throw new ArgumentException("Salt must be at least 16 bytes.", nameof(salt));
        if (output.Length != KeyLength) throw new ArgumentException("Output must be 32 bytes.", nameof(output));
        if (!settings.IsSupported) throw new ArgumentException("Unsupported Argon2id settings.", nameof(settings));

        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(password.Normalize(NormalizationForm.FormC));
        byte[] saltCopy = salt.ToArray();
        byte[] secret = [];
        byte[] derived = new byte[output.Length];
        try
        {
            var parameters = new Argon2Parameters.Builder(Argon2Parameters.Argon2id)
                .WithVersion(Argon2Parameters.Version13)
                .WithSalt(saltCopy)
                .WithMemoryAsKB(settings.MemoryKiB)
                .WithIterations(settings.Iterations)
                .WithParallelism(settings.Parallelism);
            if (!domain.IsEmpty)
            {
                // WithAdditional binds the domain tag into Argon2's AD field.
                // Do not switch to WithSecret: that changes every existing YVP2 key.
                secret = domain.ToArray();
                parameters.WithAdditional(secret);
            }
            var generator = new Argon2BytesGenerator();
            generator.Init(parameters.Build());
            generator.GenerateBytes(utf8, derived);
            derived.CopyTo(output);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8);
            CryptographicOperations.ZeroMemory(saltCopy);
            CryptographicOperations.ZeroMemory(derived);
            if (secret.Length > 0) CryptographicOperations.ZeroMemory(secret);
        }
    }
}