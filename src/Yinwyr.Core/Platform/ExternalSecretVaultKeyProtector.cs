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
// password with memory-hard Argon2id (YVP2). When hardwareProtector is supplied,
// it adds a non-exportable device-bound inner wrap to block offline GPU cloning
// without ever allowing OS unlock or fingerprints to open the vault alone.
// Still opens legacy YVP1 (PBKDF2) envelopes for existing local vaults.
public sealed class PassphraseVaultKeyProtector(
    Func<CancellationToken, Task<string>> requestPassphrase,
    Func<CancellationToken, Task<string>>? confirmNewPassphrase = null,
    IVaultKeyProtector? hardwareProtector = null,
    Argon2idSettings? settings = null) : IVaultKeyProtector
{
    private const int KeyLength = 32;
    private const int SaltLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private const int V1HeaderLength = 4 + 1 + 4 + SaltLength + NonceLength;
    private const int V2HeaderLength = 4 + 1 + 1 + 4 + 1 + 1 + SaltLength + NonceLength;
    private const int MaxInnerLength = 4096;
    private const int MinV1Iterations = AccountPassword.KdfIterations;
    private const int MaxV1Iterations = 5_000_000;
    private const byte ModePasswordOnly = 1;
    private const byte ModePasswordAndHardware = 2;
    private static ReadOnlySpan<byte> VaultDomain => "yinwyr-vault-v2"u8;

    public PlatformQualificationReport ProbeQualification() => new(
        KeyProtectionKind.Passphrase,
        hardwareProtector is not null,
        false,
        hardwareProtector is null
            ? "User password with Argon2id + AES-256-GCM."
            : "User password with Argon2id + non-exportable device anti-cluster key.",
        IsPassphraseProtectionQualified: true);

    public Task DestroyAsync(CancellationToken ct = default) =>
        hardwareProtector?.DestroyAsync(ct) ?? Task.CompletedTask;

    public async Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (secretKey.Length is < 1 or > MaxInnerLength || purposeContext.Length is < 1 or > 256)
            throw new ArgumentException("Invalid protected key or purpose.");
        if (confirmNewPassphrase is null)
            throw new CryptographicException("New vault protection requires a password.");

        Argon2idSettings chosen = settings ?? Argon2idSettings.DefaultForPlatform();
        if (!chosen.IsSupported)
            throw new CryptographicException("Unsupported Argon2id settings.");

        string passphrase = await confirmNewPassphrase(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        AccountPasswordCheck check = AccountPassword.Validate(passphrase);
        if (!check.IsValid)
            throw new CryptographicException(check.ErrorMessage ?? "Use at least 8 characters.");

        byte mode = hardwareProtector is null ? ModePasswordOnly : ModePasswordAndHardware;
        byte[]? inner = null;
        byte[] derived = new byte[KeyLength];
        byte[]? envelope = null;
        bool ok = false;
        try
        {
            inner = hardwareProtector is null
                ? secretKey.ToArray()
                : await hardwareProtector.WrapAsync(secretKey, purposeContext, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (inner.Length is < 1 or > MaxInnerLength)
                throw new CryptographicException("Invalid inner vault envelope.");

            envelope = new byte[V2HeaderLength + inner.Length + TagLength];
            "YVP2"u8.CopyTo(envelope);
            envelope[4] = 2;
            envelope[5] = mode;
            BinaryPrimitives.WriteUInt32BigEndian(envelope.AsSpan(6, 4), (uint)chosen.MemoryKiB);
            envelope[10] = (byte)chosen.Iterations;
            envelope[11] = (byte)chosen.Parallelism;
            RandomNumberGenerator.Fill(envelope.AsSpan(12, SaltLength + NonceLength));

            byte[] domain = [.. VaultDomain, mode, .. purposeContext];
            await Task.Run(() => AccountPassword.DeriveArgon2id(
                passphrase, envelope.AsSpan(12, SaltLength), domain, chosen, derived), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            using var aes = new AesGcm(derived, TagLength);
            aes.Encrypt(envelope.AsSpan(12 + SaltLength, NonceLength), inner,
                envelope.AsSpan(V2HeaderLength, inner.Length), envelope.AsSpan(^TagLength),
                AssociatedData(envelope, V2HeaderLength, purposeContext));
            ok = true;
            return envelope;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
            if (inner is not null) CryptographicOperations.ZeroMemory(inner);
            if (!ok && envelope is not null) CryptographicOperations.ZeroMemory(envelope);
        }
    }

    public async Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (purposeContext.Length is < 1 or > 256 || wrappedBlob.Length < 10)
            throw new CryptographicException("Invalid or incompatible vault envelope.");

        if (wrappedBlob.AsSpan(0, 4).SequenceEqual("YVP2"u8))
            return await UnwrapV2Async(wrappedBlob, purposeContext, ct).ConfigureAwait(false);
        if (wrappedBlob.AsSpan(0, 4).SequenceEqual("YVP1"u8))
            return await UnwrapV1Async(wrappedBlob, purposeContext, ct).ConfigureAwait(false);

        throw new CryptographicException("Invalid or incompatible vault envelope.");
    }

    private async Task<byte[]> UnwrapV2Async(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
    {
        if (wrappedBlob.Length is <= V2HeaderLength + TagLength or > V2HeaderLength + MaxInnerLength + TagLength ||
            wrappedBlob[4] != 2)
            throw new CryptographicException("Invalid or incompatible vault envelope.");

        byte mode = wrappedBlob[5];
        if (mode is not (ModePasswordOnly or ModePasswordAndHardware))
            throw new CryptographicException("Unsupported vault envelope mode.");
        if (mode == ModePasswordAndHardware && hardwareProtector is null)
            throw new CryptographicException("This vault requires its original device hardware key.");
        if (mode == ModePasswordOnly && hardwareProtector is not null)
            throw new CryptographicException("Vault protection mode does not match this device.");

        var chosen = new Argon2idSettings(
            MemoryKiB: (int)BinaryPrimitives.ReadUInt32BigEndian(wrappedBlob.AsSpan(6, 4)),
            Iterations: wrappedBlob[10],
            Parallelism: wrappedBlob[11]);
        if (!chosen.IsSupported || !IsAllowedV2Settings(chosen, mode))
            throw new CryptographicException("This vault's key settings were modified.");

        string passphrase = await requestPassphrase(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!AccountPassword.Validate(passphrase).IsValid)
            throw new CryptographicException("Incorrect password.");

        byte[] derived = new byte[KeyLength];
        byte[] inner = new byte[wrappedBlob.Length - V2HeaderLength - TagLength];
        byte[]? opened = null;
        bool ok = false;
        try
        {
            byte[] domain = [.. VaultDomain, mode, .. purposeContext];
            await Task.Run(() => AccountPassword.DeriveArgon2id(
                passphrase, wrappedBlob.AsSpan(12, SaltLength), domain, chosen, derived), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();

            using var aes = new AesGcm(derived, TagLength);
            aes.Decrypt(wrappedBlob.AsSpan(12 + SaltLength, NonceLength),
                wrappedBlob.AsSpan(V2HeaderLength, inner.Length), wrappedBlob.AsSpan(^TagLength),
                inner, AssociatedData(wrappedBlob, V2HeaderLength, purposeContext));
            ct.ThrowIfCancellationRequested();

            if (mode == ModePasswordOnly)
                opened = inner.ToArray();
            else
            {
                try
                {
                    opened = await hardwareProtector!.UnwrapAsync(inner, purposeContext, ct).ConfigureAwait(false);
                }
                catch (CryptographicException ex)
                {
                    throw new CryptographicException(
                        "The device key that protected this vault is missing or changed. Sign in on a linked device to restore your history.", ex);
                }
            }
            ct.ThrowIfCancellationRequested();
            ok = true;
            return opened;
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new CryptographicException("Incorrect password.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
            CryptographicOperations.ZeroMemory(inner);
            if (!ok && opened is not null) CryptographicOperations.ZeroMemory(opened);
        }
    }

    private bool IsAllowedV2Settings(Argon2idSettings candidate, byte mode)
    {
        if (candidate == (settings ?? Argon2idSettings.DefaultForPlatform())) return true;
        // Password-only envelopes can move between Windows and Android defaults.
        if (mode == ModePasswordOnly &&
            (candidate == new Argon2idSettings(65_536, 4, 2) || candidate == new Argon2idSettings(131_072, 3, 2)))
            return true;
        return false;
    }

    private async Task<byte[]> UnwrapV1Async(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
    {
        if (hardwareProtector is not null)
            throw new CryptographicException("Vault protection mode does not match this device.");
        if (wrappedBlob.Length is <= V1HeaderLength + TagLength or > V1HeaderLength + MaxInnerLength + TagLength ||
            wrappedBlob[4] != 1)
            throw new CryptographicException("Invalid or incompatible vault envelope.");

        uint iterations = BinaryPrimitives.ReadUInt32BigEndian(wrappedBlob.AsSpan(5, 4));
        if (iterations is < MinV1Iterations or > MaxV1Iterations)
            throw new CryptographicException("Unsupported vault key settings.");

        string passphrase = await requestPassphrase(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!AccountPassword.Validate(passphrase).IsValid)
            throw new CryptographicException("Incorrect password.");

        byte[] derived = new byte[KeyLength];
        byte[] plaintext = new byte[wrappedBlob.Length - V1HeaderLength - TagLength];
        bool ok = false;
        try
        {
            DeriveV1Key(passphrase, wrappedBlob.AsSpan(9, SaltLength), (int)iterations, derived);
            using var aes = new AesGcm(derived, TagLength);
            aes.Decrypt(wrappedBlob.AsSpan(9 + SaltLength, NonceLength),
                wrappedBlob.AsSpan(V1HeaderLength, plaintext.Length), wrappedBlob.AsSpan(^TagLength),
                plaintext, AssociatedData(wrappedBlob, V1HeaderLength, purposeContext));
            ct.ThrowIfCancellationRequested();
            ok = true;
            return plaintext;
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new CryptographicException("Incorrect password.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
            if (!ok) CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static void DeriveV1Key(string passphrase, ReadOnlySpan<byte> salt, int iterations, Span<byte> output)
    {
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(passphrase.Normalize(NormalizationForm.FormC));
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(utf8, salt, output, iterations, HashAlgorithmName.SHA256);
        }
        finally { CryptographicOperations.ZeroMemory(utf8); }
    }

    private static byte[] AssociatedData(byte[] envelope, int headerLength, byte[] context) =>
        [.. envelope.AsSpan(0, headerLength), .. context];
}
