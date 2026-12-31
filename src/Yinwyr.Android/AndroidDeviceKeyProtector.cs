using System.Security.Cryptography;
using Android.Runtime;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using Yinwyr.Core.Platform;
using CipherMode = Javax.Crypto.CipherMode;

namespace Yinwyr.Android;

// Hardware-backed non-exportable Android Keystore AES key.
// Default alias protects Normal/PIN convenience unlock (requires unlocked device).
// Anti-cluster alias wraps inside Argon2id for High risk so copied files cannot be
// brute-forced off-device; OS/fingerprint alone never opens a High risk vault.
internal sealed class AndroidDeviceKeyProtector(
    string keyAlias = "yinwyr_device_vault_v1",
    bool requireUnlockedDevice = true) : IVaultKeyProtector
{
    private const string AndroidKeyStore = "AndroidKeyStore";
    private const string Transformation = "AES/GCM/NoPadding";
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
#if YINWYR_PERFORMANCE_TRACE
    private static long probeCount;
#endif

    public PlatformQualificationReport ProbeQualification()
    {
        using var trace = new AndroidTraceScope("YINWYR device key probe");
#if YINWYR_PERFORMANCE_TRACE
        long started = Yinwyr.Core.PerformanceTrace.Timestamp();
#endif
        try
        {
            var key = GetOrCreateKey(keyAlias, requireUnlockedDevice, out var level, create: true);
            if (key is null || level is not (KeyProtectionKind.AndroidStrongBoxKeystore or KeyProtectionKind.AndroidTeeKeystore))
            {
                return new PlatformQualificationReport(
                    KeyProtectionKind.Unsupported, false, false,
                    "No hardware-backed Keystore key for convenience unlock.");
            }
            return new PlatformQualificationReport(
                KeyProtectionKind.DeviceLocalKey, true, false,
                $"Hardware-backed {level} convenience key (device unlocked required).",
                IsDeviceLocalProtectionQualified: true);
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or CryptographicException)
        {
            return new PlatformQualificationReport(
                KeyProtectionKind.Unsupported, false, false,
                "Unable to prepare the Android convenience key.");
        }
#if YINWYR_PERFORMANCE_TRACE
        finally
        {
            Yinwyr.Core.PerformanceTrace.Record("android-device-probe-us",
                Yinwyr.Core.PerformanceTrace.Microseconds(started, Yinwyr.Core.PerformanceTrace.Timestamp()),
                Interlocked.Increment(ref probeCount));
        }
#endif
    }

    public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (secretKey.Length != KeyLength) throw new ArgumentException("Expected a 256-bit vault key.", nameof(secretKey));
        if (purposeContext.Length is < 1 or > 256) throw new ArgumentException("Invalid key purpose.", nameof(purposeContext));

        using var key = GetOrCreateKey(keyAlias, requireUnlockedDevice, out _, create: true)
            ?? throw new CryptographicException("Android convenience key is unavailable.");
        using var cipher = Cipher.GetInstance(Transformation)!;
        byte[] plaintext = secretKey.ToArray();
        try
        {
            cipher.Init(CipherMode.EncryptMode, key);
            cipher.UpdateAAD(purposeContext.ToArray());
            byte[] ciphertext = cipher.DoFinal(plaintext) ?? throw new CryptographicException("Device key wrap failed.");
            byte[] iv = cipher.GetIV() ?? throw new CryptographicException("Device key wrap returned no IV.");
            if (iv.Length != NonceLength || ciphertext.Length != KeyLength + TagLength)
            {
                CryptographicOperations.ZeroMemory(ciphertext);
                throw new CryptographicException("Unexpected device key envelope size.");
            }
            byte[] envelope = new byte[NonceLength + ciphertext.Length];
            iv.CopyTo(envelope, 0);
            ciphertext.CopyTo(envelope, NonceLength);
            CryptographicOperations.ZeroMemory(ciphertext);
            return Task.FromResult(envelope);
        }
        catch (Java.Lang.Exception ex)
        {
            throw new CryptographicException("Android convenience key protection failed.", ex);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (wrappedBlob.Length != NonceLength + KeyLength + TagLength)
            throw new CryptographicException("Invalid device key envelope.");
        if (purposeContext.Length is < 1 or > 256)
            throw new CryptographicException("Invalid key purpose.");

        using var key = GetOrCreateKey(keyAlias, requireUnlockedDevice, out _, create: false)
            ?? throw new CryptographicException("Android convenience key is unavailable.");
        using var cipher = Cipher.GetInstance(Transformation)!;
        byte[]? opened = null;
        try
        {
            byte[] iv = wrappedBlob[..NonceLength];
            cipher.Init(CipherMode.DecryptMode, key, new GCMParameterSpec(128, iv));
            cipher.UpdateAAD(purposeContext.ToArray());
            opened = cipher.DoFinal(wrappedBlob[NonceLength..]) ?? throw new CryptographicException("Device key unwrap failed.");
            if (opened.Length != KeyLength)
            {
                CryptographicOperations.ZeroMemory(opened);
                throw new CryptographicException("Unexpected device key length.");
            }
            byte[] result = opened;
            opened = null;
            return Task.FromResult(result);
        }
        catch (Java.Lang.Exception ex)
        {
            throw new CryptographicException("Android convenience key unwrap failed.", ex);
        }
        finally
        {
            if (opened is not null) CryptographicOperations.ZeroMemory(opened);
        }
    }

    public Task DestroyAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (KeyGate)
        {
            try
            {
                using var store = KeyStore.GetInstance(AndroidKeyStore)!;
                store.Load(null);
                if (store.ContainsAlias(keyAlias)) store.DeleteEntry(keyAlias);
            }
            catch (Java.Lang.Exception ex)
            {
                throw new CryptographicException("Android key could not be removed.", ex);
            }
        }
        return Task.CompletedTask;
    }
    private static readonly object KeyGate = new();

    private static IKey? GetOrCreateKey(string alias, bool unlockedRequired, out KeyProtectionKind level, bool create)
    {
        lock (KeyGate) return GetOrCreateKeyLocked(alias, unlockedRequired, out level, create);
    }

    private static IKey? GetOrCreateKeyLocked(string alias, bool unlockedRequired, out KeyProtectionKind level, bool create)
    {
        level = KeyProtectionKind.Unsupported;
        using var store = KeyStore.GetInstance(AndroidKeyStore)!;
        store.Load(null);
        IKey? key = store.GetKey(alias, null);
        if (key is null && create)
        {
            try { key = Generate(alias, unlockedRequired, strongBox: true); }
            catch (StrongBoxUnavailableException) { key = Generate(alias, unlockedRequired, strongBox: false); }
            if (key is not null) store.Load(null);
        }
        if (key is null) return null;

        using var secretKey = key.JavaCast<ISecretKey>();
        using var factory = SecretKeyFactory.GetInstance(secretKey.Algorithm, AndroidKeyStore)!;
        using var info = (KeyInfo)factory.GetKeySpec(secretKey, Java.Lang.Class.FromType(typeof(KeyInfo)))!;
        if (info.IsUserAuthenticationRequired || info.KeySize != 256)
        {
            if (create) DeleteKey(alias);
            return null;
        }
        level = (KeyStoreSecurityLevel)info.SecurityLevel switch
        {
            KeyStoreSecurityLevel.Strongbox => KeyProtectionKind.AndroidStrongBoxKeystore,
            KeyStoreSecurityLevel.TrustedEnvironment => KeyProtectionKind.AndroidTeeKeystore,
            _ => KeyProtectionKind.Unsupported
        };
        if (level == KeyProtectionKind.Unsupported)
        {
            if (create) DeleteKey(alias);
            return null;
        }
        return key;
    }

    private static ISecretKey Generate(string alias, bool unlockedRequired, bool strongBox)
    {
        using var generator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, AndroidKeyStore)!;
        var builder = new KeyGenParameterSpec.Builder(alias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetKeySize(256)
            .SetUnlockedDeviceRequired(unlockedRequired)
            .SetIsStrongBoxBacked(strongBox);
        generator.Init(builder.Build());
        return generator.GenerateKey() ?? throw new CryptographicException("Android key generation failed.");
    }

    private static void DeleteKey(string alias)
    {
        try
        {
            using var store = KeyStore.GetInstance(AndroidKeyStore)!;
            store.Load(null);
            if (store.ContainsAlias(alias)) store.DeleteEntry(alias);
        }
        catch (Exception ex) when (ex is Java.Lang.Exception or CryptographicException)
        {
            global::Android.Util.Log.Warn("Yinwyr", "Could not remove an unusable Android key.");
        }
    }
}
