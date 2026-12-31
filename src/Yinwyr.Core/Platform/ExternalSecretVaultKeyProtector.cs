using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Platform;

// The source transfers ownership of a fresh 32-byte, independently generated
// secret on each request. It must not read from persistent storage on this device.
public sealed class ExternalSecretVaultKeyProtector(
    Func<CancellationToken, Task<byte[]>> requestSecret,
    IVaultKeyProtector? hardwareProtector = null,
    Func<ReadOnlyMemory<byte>, CancellationToken, Task<byte[]>>? confirmNewSecret = null) : IVaultKeyProtector
{
    private const int KeyLength = 32;
    private const int SaltLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int HeaderLength = 5 + SaltLength + NonceLength;
    private const int MaxInnerLength = 4096;

    public Task DestroyAsync(CancellationToken ct = default) =>
        hardwareProtector?.DestroyAsync(ct) ?? Task.CompletedTask;

    private byte Mode => hardwareProtector is null ? (byte)1 : (byte)2;

    public static byte[] GenerateUnlockSecret() => RandomNumberGenerator.GetBytes(KeyLength);

    // The host presents the generated secret for independent custody, then asks
    // for a separate re-entry. No password-derived or user-chosen enrollment.
    public static async Task<byte[]> GenerateConfirmedUnlockSecretAsync(
        Func<ReadOnlyMemory<byte>, CancellationToken, Task<byte[]>> confirm, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        byte[] generated = GenerateUnlockSecret();
        byte[]? entered = null;
        bool success = false;
        try
        {
            entered = await confirm(generated, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (ReferenceEquals(generated, entered) || entered.Length != KeyLength ||
                !CryptographicOperations.FixedTimeEquals(generated, entered))
                throw new CryptographicException("The independent unlock secret was not confirmed.");
            success = true;
            return generated;
        }
        finally
        {
            if (entered is not null) CryptographicOperations.ZeroMemory(entered);
            if (!success) CryptographicOperations.ZeroMemory(generated);
        }
    }

    public PlatformQualificationReport ProbeQualification() => new(
        hardwareProtector is null ? KeyProtectionKind.ExternalSecret : KeyProtectionKind.ExternalSecretAndHardware,
        false, false, "External-secret protection requires independent review and host workflow qualification.");

    public async Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (secretKey.Length != KeyLength || purposeContext.Length is < 1 or > 256)
            throw new ArgumentException("Invalid protected key or purpose.");

        if (confirmNewSecret is null)
            throw new CryptographicException("New key protection requires confirmed secret generation.");

        byte[]? external = null;
        byte[]? inner = null;
        try
        {
            inner = hardwareProtector is null
                ? secretKey.ToArray()
                : await hardwareProtector.WrapAsync(secretKey, purposeContext, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (inner.Length is < 1 or > MaxInnerLength)
                throw new CryptographicException("Invalid inner key envelope.");
            external = await GenerateConfirmedUnlockSecretAsync(confirmNewSecret, ct).ConfigureAwait(false);

            byte[] envelope = new byte[HeaderLength + inner.Length + TagLength];
            "YVE1"u8.CopyTo(envelope);
            envelope[4] = Mode;
            RandomNumberGenerator.Fill(envelope.AsSpan(5, SaltLength + NonceLength));
            Seal(external, inner, purposeContext, envelope);
            return envelope;
        }
        finally
        {
            if (external is not null) CryptographicOperations.ZeroMemory(external);
            if (inner is not null) CryptographicOperations.ZeroMemory(inner);
        }
    }

    public async Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (purposeContext.Length is < 1 or > 256 ||
            wrappedBlob.Length is <= HeaderLength + TagLength or > HeaderLength + MaxInnerLength + TagLength ||
            !wrappedBlob.AsSpan(0, 4).SequenceEqual("YVE1"u8) || wrappedBlob[4] != Mode ||
            (hardwareProtector is null && wrappedBlob.Length != HeaderLength + KeyLength + TagLength))
            throw new CryptographicException("Invalid or incompatible key envelope.");

        byte[]? external = null;
        byte[]? inner = null;
        byte[]? opened = null;
        try
        {
            external = await requestSecret(ct).ConfigureAwait(false);
            RequireSecret(external, ct);
            inner = new byte[wrappedBlob.Length - HeaderLength - TagLength];
            Open(external, wrappedBlob, purposeContext, inner);
            CryptographicOperations.ZeroMemory(external);
            ct.ThrowIfCancellationRequested();

            opened = hardwareProtector is null
                ? inner.ToArray()
                : await hardwareProtector.UnwrapAsync(inner, purposeContext, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (opened.Length != KeyLength)
                throw new CryptographicException("Invalid unwrapped key length.");
            byte[] result = opened;
            opened = null;
            return result;
        }
        finally
        {
            if (external is not null) CryptographicOperations.ZeroMemory(external);
            if (inner is not null) CryptographicOperations.ZeroMemory(inner);
            if (opened is not null) CryptographicOperations.ZeroMemory(opened);
        }
    }

    private static void RequireSecret(byte[] secret, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (secret.Length != KeyLength)
            throw new CryptographicException("A generated 256-bit unlock secret is required.");
    }

    private static void Seal(byte[] secret, byte[] plaintext, byte[] context, byte[] envelope)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        try
        {
            DeriveKey(secret, context, envelope, key);
            using var aes = new AesGcm(key, TagLength);
            aes.Encrypt(envelope.AsSpan(5 + SaltLength, NonceLength), plaintext,
                envelope.AsSpan(HeaderLength, plaintext.Length), envelope.AsSpan(^TagLength),
                AssociatedData(envelope, context));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void Open(byte[] secret, byte[] envelope, byte[] context, byte[] plaintext)
    {
        Span<byte> key = stackalloc byte[KeyLength];
        try
        {
            DeriveKey(secret, context, envelope, key);
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(envelope.AsSpan(5 + SaltLength, NonceLength),
                envelope.AsSpan(HeaderLength, plaintext.Length), envelope.AsSpan(^TagLength),
                plaintext, AssociatedData(envelope, context));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void DeriveKey(byte[] secret, byte[] context, byte[] envelope, Span<byte> key)
    {
        byte[] info = [.. "yinwyr-external-key-wrap-v1"u8, envelope[4], .. context];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, key, envelope.AsSpan(5, SaltLength), info);
    }

    private static byte[] AssociatedData(byte[] envelope, byte[] context) =>
        [.. envelope.AsSpan(0, HeaderLength), .. context];
}

// High risk vault and internal administrator key protector using one user-chosen
// passphrase. Never calls OS keystore, DPAPI or biometric unlock.
public sealed class PassphraseVaultKeyProtector(
    Func<CancellationToken, Task<string>> requestPassphrase,
    Func<CancellationToken, Task<string>>? confirmNewPassphrase = null) : IVaultKeyProtector
{
    private const int KeyLength = 32;
    private const int SaltLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int HeaderLength = 4 + 1 + 4 + SaltLength + NonceLength;
    private const int MaxInnerLength = 4096;
    private const int MinIterations = AccountPassword.KdfIterations;
    private const int MaxIterations = 5_000_000;
    private const byte FormatVersion = 1;

    public PlatformQualificationReport ProbeQualification() => new(
        KeyProtectionKind.Passphrase,
        false,
        false,
        "User-chosen vault passphrase (PBKDF2-HMAC-SHA256 + AES-256-GCM).",
        IsPassphraseProtectionQualified: true);

    public async Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (secretKey.Length is < 1 or > MaxInnerLength || purposeContext.Length is < 1 or > 256)
            throw new ArgumentException("Invalid protected key or purpose.");
        if (confirmNewPassphrase is null)
            throw new CryptographicException("New vault protection requires choosing a passphrase.");

        string passphrase = await confirmNewPassphrase(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        AccountPasswordCheck check = AccountPassword.Validate(passphrase);
        if (!check.IsValid)
            throw new CryptographicException(check.ErrorMessage ?? "Choose a longer passphrase.");

        byte[] envelope = new byte[HeaderLength + secretKey.Length + TagLength];
        byte[] derived = new byte[KeyLength];
        bool ok = false;
        try
        {
            "YVP1"u8.CopyTo(envelope);
            envelope[4] = FormatVersion;
            BinaryPrimitives.WriteUInt32BigEndian(envelope.AsSpan(5, 4), MinIterations);
            RandomNumberGenerator.Fill(envelope.AsSpan(9, SaltLength + NonceLength));
            DeriveKey(passphrase, envelope.AsSpan(9, SaltLength), MinIterations, derived);
            using var aes = new AesGcm(derived, TagLength);
            aes.Encrypt(envelope.AsSpan(9 + SaltLength, NonceLength), secretKey,
                envelope.AsSpan(HeaderLength, secretKey.Length), envelope.AsSpan(^TagLength),
                AssociatedData(envelope, purposeContext));
            ok = true;
            return envelope;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
            if (!ok) CryptographicOperations.ZeroMemory(envelope);
        }
    }

    public async Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (purposeContext.Length is < 1 or > 256 ||
            wrappedBlob.Length is <= HeaderLength + TagLength or > HeaderLength + MaxInnerLength + TagLength ||
            !wrappedBlob.AsSpan(0, 4).SequenceEqual("YVP1"u8) || wrappedBlob[4] != FormatVersion)
            throw new CryptographicException("Invalid or incompatible vault envelope.");

        uint iterations = BinaryPrimitives.ReadUInt32BigEndian(wrappedBlob.AsSpan(5, 4));
        if (iterations is < MinIterations or > MaxIterations)
            throw new CryptographicException("Unsupported vault key settings.");

        string passphrase = await requestPassphrase(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!AccountPassword.Validate(passphrase).IsValid)
            throw new CryptographicException("Incorrect vault passphrase.");

        byte[] derived = new byte[KeyLength];
        byte[] plaintext = new byte[wrappedBlob.Length - HeaderLength - TagLength];
        bool ok = false;
        try
        {
            DeriveKey(passphrase, wrappedBlob.AsSpan(9, SaltLength), (int)iterations, derived);
            using var aes = new AesGcm(derived, TagLength);
            aes.Decrypt(wrappedBlob.AsSpan(9 + SaltLength, NonceLength),
                wrappedBlob.AsSpan(HeaderLength, plaintext.Length), wrappedBlob.AsSpan(^TagLength),
                plaintext, AssociatedData(wrappedBlob, purposeContext));
            ct.ThrowIfCancellationRequested();
            ok = true;
            return plaintext;
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new CryptographicException("Incorrect vault passphrase.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
            if (!ok) CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static void DeriveKey(string passphrase, ReadOnlySpan<byte> salt, int iterations, Span<byte> output)
    {
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC));
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(utf8, salt, output, iterations, HashAlgorithmName.SHA256);
        }
        finally { CryptographicOperations.ZeroMemory(utf8); }
    }

    private static byte[] AssociatedData(byte[] envelope, byte[] context) =>
        [.. envelope.AsSpan(0, HeaderLength), .. context];
}
