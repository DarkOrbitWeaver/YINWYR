using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Yinwyr.Core.Platform;

namespace Yinwyr.Desktop;

// Non-exportable TPM-backed anti-cluster wrapper for High risk vaults on Windows.
// Wraps inside Argon2id so copied vault files cannot be guessed offline on a GPU
// cluster; Windows login or TPM alone can never open the vault without the password.
// Returns Unsupported when no hardware TPM key storage provider is available.
[SupportedOSPlatform("windows")]
internal sealed class WindowsAntiClusterKeyProtector(string keyName = "yinwyr_anticluster_v1") : IVaultKeyProtector
{
    private const string PlatformCryptoProvider = "Microsoft Platform Crypto Provider";
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private static readonly object KeyGate = new();

    public PlatformQualificationReport ProbeQualification()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new PlatformQualificationReport(
                KeyProtectionKind.Unsupported, false, false, "TPM anti-cluster key requires Windows.");
        }
        try
        {
            lock (KeyGate)
            {
                using var key = OpenOrCreateKeyLocked();
                return new PlatformQualificationReport(
                    KeyProtectionKind.DeviceLocalKey, false, false,
                    "Windows TPM non-exportable anti-cluster key.",
                    IsDeviceLocalProtectionQualified: key is not null);
            }
        }
        catch (CryptographicException)
        {
            return new PlatformQualificationReport(
                KeyProtectionKind.Unsupported, false, false, "Windows TPM anti-cluster key unavailable.");
        }
    }

    public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (secretKey.Length != KeyLength || purposeContext.Length is < 1 or > 256)
            throw new ArgumentException("Invalid protected key or purpose.");

        byte[] aesKey = RandomNumberGenerator.GetBytes(KeyLength);
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceLength);
        byte[] ciphertext = new byte[KeyLength];
        byte[] tag = new byte[TagLength];
        try
        {
            byte[] wrappedAes;
            lock (KeyGate)
            {
                using var key = OpenOrCreateKeyLocked()
                    ?? throw new CryptographicException("Windows TPM anti-cluster key unavailable.");
                using var rsa = new RSACng(key);
                wrappedAes = rsa.Encrypt(aesKey, RSAEncryptionPadding.OaepSHA256);
            }
            using (var aes = new AesGcm(aesKey, TagLength))
                aes.Encrypt(nonce, secretKey, ciphertext, tag, purposeContext);

            byte[] envelope = new byte[4 + wrappedAes.Length + NonceLength + KeyLength + TagLength];
            BinaryPrimitives.WriteInt32BigEndian(envelope.AsSpan(0, 4), wrappedAes.Length);
            wrappedAes.CopyTo(envelope, 4);
            int offset = 4 + wrappedAes.Length;
            nonce.CopyTo(envelope, offset);
            ciphertext.CopyTo(envelope, offset + NonceLength);
            tag.CopyTo(envelope, offset + NonceLength + KeyLength);
            return Task.FromResult(envelope);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
            CryptographicOperations.ZeroMemory(ciphertext);
        }
    }

    public Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (purposeContext.Length is < 1 or > 256 || wrappedBlob.Length < 4 + NonceLength + KeyLength + TagLength)
            throw new CryptographicException("Invalid TPM anti-cluster envelope.");

        int wrappedLength = BinaryPrimitives.ReadInt32BigEndian(wrappedBlob.AsSpan(0, 4));
        if (wrappedLength is < 128 or > 1024 || wrappedBlob.Length != 4 + wrappedLength + NonceLength + KeyLength + TagLength)
            throw new CryptographicException("Invalid TPM anti-cluster envelope length.");

        byte[] wrappedAes = wrappedBlob.AsSpan(4, wrappedLength).ToArray();
        int offset = 4 + wrappedLength;
        ReadOnlySpan<byte> nonce = wrappedBlob.AsSpan(offset, NonceLength);
        ReadOnlySpan<byte> ciphertext = wrappedBlob.AsSpan(offset + NonceLength, KeyLength);
        ReadOnlySpan<byte> tag = wrappedBlob.AsSpan(offset + NonceLength + KeyLength, TagLength);

        byte[] aesKey;
        lock (KeyGate)
        {
            using var key = OpenExistingKeyLocked()
                ?? throw new CryptographicException("Windows TPM anti-cluster key missing.");
            using var rsa = new RSACng(key);
            aesKey = rsa.Decrypt(wrappedAes, RSAEncryptionPadding.OaepSHA256);
        }

        byte[] opened = new byte[KeyLength];
        try
        {
            using var aes = new AesGcm(aesKey, TagLength);
            aes.Decrypt(nonce, ciphertext, tag, opened, purposeContext);
            byte[] result = opened;
            opened = [];
            return Task.FromResult(result);
        }
        catch (AuthenticationTagMismatchException ex)
        {
            throw new CryptographicException("TPM anti-cluster envelope failed verification.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aesKey);
            if (opened.Length > 0) CryptographicOperations.ZeroMemory(opened);
        }
    }

    public Task DestroyAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (KeyGate)
        {
            var provider = new CngProvider(PlatformCryptoProvider);
            if (CngKey.Exists(keyName, provider))
            {
                using var key = CngKey.Open(keyName, provider);
                key.Delete();
            }
        }
        return Task.CompletedTask;
    }

    private CngKey? OpenExistingKeyLocked()
    {
        var provider = new CngProvider(PlatformCryptoProvider);
        return CngKey.Exists(keyName, provider) ? CngKey.Open(keyName, provider) : null;
    }

    private CngKey? OpenOrCreateKeyLocked()
    {
        var provider = new CngProvider(PlatformCryptoProvider);
        if (CngKey.Exists(keyName, provider))
            return CngKey.Open(keyName, provider);
        var parameters = new CngKeyCreationParameters
        {
            Provider = provider,
            ExportPolicy = CngExportPolicies.None,
            KeyUsage = CngKeyUsages.Decryption
        };
        parameters.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));
        return CngKey.Create(CngAlgorithm.Rsa, keyName, parameters);
    }
}
