using System.Security.Cryptography;
using Android.OS;
using Android.Runtime;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using CipherMode = Javax.Crypto.CipherMode;
using Yinwyr.Core.Platform;

namespace Yinwyr.Android;

// Hardware-backed Android Keystore key protector (StrongBox preferred, TEE checked explicitly).
// Binds unwrap to per-operation user authentication via BiometricPrompt CryptoObject.
public sealed class AndroidVaultKeyProtector
{
    private const string AndroidKeyStore = "AndroidKeyStore";
    private const string Transformation = "AES/GCM/NoPadding";
    private readonly string keyAlias;
#if YINWYR_PERFORMANCE_TRACE
    private static long probeCount;
#endif

    public AndroidVaultKeyProtector(string keyAlias = "yinwyr_vault_wrap_v1")
    {
        this.keyAlias = keyAlias;
    }

    public PlatformQualificationReport ProbeQualification()
    {
        using var trace = new AndroidTraceScope("YINWYR vault key probe");
#if YINWYR_PERFORMANCE_TRACE
        long started = Yinwyr.Core.PerformanceTrace.Timestamp();
#endif
        try
        {
            var key = GetOrCreateKey(out var level, create: false);
            if (key is null || level is not (KeyProtectionKind.AndroidStrongBoxKeystore or KeyProtectionKind.AndroidTeeKeystore))
            {
                return new PlatformQualificationReport(
                    KeyProtectionKind.Unsupported,
                    false,
                    false,
                    "No existing usable hardware-backed Keystore key (TEE/StrongBox required).");
            }

            return new PlatformQualificationReport(
                level,
                IsHardwareKeyCustodyReady: false,
                CanEnforceUserVerificationForDecrypt: false,
                DiagnosticSummary: $"Found {level}. Biometric operations still require device qualification.");
        }
        catch (Exception)
        {
            return new PlatformQualificationReport(KeyProtectionKind.Unsupported, false, false, "Unable to check Android Keystore.");
        }
#if YINWYR_PERFORMANCE_TRACE
        finally
        {
            Yinwyr.Core.PerformanceTrace.Record("android-vault-probe-us",
                Yinwyr.Core.PerformanceTrace.Microseconds(started, Yinwyr.Core.PerformanceTrace.Timestamp()),
                Interlocked.Increment(ref probeCount));
        }
#endif
    }

    internal Cipher CreateAuthorizedUnwrapCipher(ReadOnlySpan<byte> wrappedBlob)
    {
        if (wrappedBlob.Length != 12 + 32 + 16)
            throw new CryptographicException("Invalid Android wrapped key blob.");

        var key = GetOrCreateKey(out _, create: false)
            ?? throw new CryptographicException("Keystore wrapping key missing or invalidated.");

        var cipher = Cipher.GetInstance(Transformation)!;
        byte[] iv = wrappedBlob[..12].ToArray();
        try
        {
            cipher.Init(CipherMode.DecryptMode, key, new GCMParameterSpec(128, iv));
            return cipher;
        }
        catch (global::Android.Security.Keystore.KeyPermanentlyInvalidatedException ex)
        {
            cipher.Dispose();
            throw new CryptographicException("Biometrics changed. Unlock with your password or relink this device.", ex);
        }
        catch (Java.Lang.Exception ex)
        {
            cipher.Dispose();
            throw new CryptographicException("Hardware key unavailable or invalidated.", ex);
        }
    }

    internal byte[] UnwrapWithAuthorizedCipher(Cipher authorizedCipher, ReadOnlySpan<byte> wrappedBlob, ReadOnlySpan<byte> purposeContext)
    {
        if (wrappedBlob.Length != 12 + 32 + 16)
            throw new CryptographicException("Invalid Android wrapped key blob.");

        if (!purposeContext.IsEmpty)
            authorizedCipher.UpdateAAD(purposeContext.ToArray());

        var result = authorizedCipher.DoFinal(wrappedBlob[12..].ToArray())
            ?? throw new CryptographicException("Keystore unwrap failed.");
        if (result.Length == 32) return result;
        CryptographicOperations.ZeroMemory(result);
        throw new CryptographicException("Unexpected vault key size.");
    }

    internal Cipher CreateWrapCipher()
    {
        var key = GetOrCreateKey(out _) ?? throw new CryptographicException("Hardware Keystore key unavailable.");
        var cipher = Cipher.GetInstance(Transformation)!;
        try
        {
            cipher.Init(CipherMode.EncryptMode, key);
            return cipher;
        }
        catch (Java.Lang.Exception ex)
        {
            cipher.Dispose();
            throw new CryptographicException("Hardware key unavailable.", ex);
        }
    }

    internal byte[] WrapWithAuthorizedCipher(Cipher cipher, ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> purposeContext)
    {
        if (secretKey.Length != 32)
            throw new ArgumentException("Expected 32-byte key.", nameof(secretKey));
        if (!purposeContext.IsEmpty)
            cipher.UpdateAAD(purposeContext.ToArray());

        byte[] iv = cipher.GetIV() ?? throw new CryptographicException("Missing GCM IV.");
        if (iv.Length != 12) throw new CryptographicException("Unexpected GCM IV size.");
        byte[] plaintext = secretKey.ToArray();
        byte[] ciphertext;
        try
        {
            ciphertext = cipher.DoFinal(plaintext) ?? throw new CryptographicException("Wrap failed.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
        if (ciphertext.Length != 48) throw new CryptographicException("Unexpected wrapped key size.");

        byte[] combined = new byte[iv.Length + ciphertext.Length];
        iv.CopyTo(combined, 0);
        ciphertext.CopyTo(combined, iv.Length);
        return combined;
    }

    public void DestroyKey()
    {
        try
        {
            using var ks = KeyStore.GetInstance(AndroidKeyStore)!;
            ks.Load(null);
            if (ks.ContainsAlias(keyAlias)) ks.DeleteEntry(keyAlias);
        }
        catch (Java.Lang.Exception ex)
        {
            throw new CryptographicException("Android vault key could not be removed.", ex);
        }
    }
    private IKey? GetOrCreateKey(out KeyProtectionKind level, bool create = true)
    {
        level = KeyProtectionKind.Unsupported;
        using var ks = KeyStore.GetInstance(AndroidKeyStore)!;
        ks.Load(null);

        IKey? key = ks.GetKey(keyAlias, null);
        if (key is null && create)
        {
            using var keyGen = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, AndroidKeyStore)!;
            try
            {
                key = Generate(keyGen, true);
            }
            catch (StrongBoxUnavailableException)
            {
                using var teeGenerator = KeyGenerator.GetInstance(KeyProperties.KeyAlgorithmAes, AndroidKeyStore)!;
                key = Generate(teeGenerator, false);
            }
        }

        if (key is null) return null;

        using var secretKey = key.JavaCast<ISecretKey>();
        using var factory = SecretKeyFactory.GetInstance(secretKey.Algorithm, AndroidKeyStore)!;
        using var spec = (KeyInfo)factory.GetKeySpec(secretKey, Java.Lang.Class.FromType(typeof(KeyInfo)))!;
        if (!spec.IsUserAuthenticationRequired || !spec.IsUserAuthenticationRequirementEnforcedBySecureHardware ||
            spec.UserAuthenticationValidityDurationSeconds > 0 || spec.KeySize != 256)
            return null;

        level = (KeyStoreSecurityLevel)spec.SecurityLevel switch
        {
            KeyStoreSecurityLevel.Strongbox => KeyProtectionKind.AndroidStrongBoxKeystore,
            KeyStoreSecurityLevel.TrustedEnvironment => KeyProtectionKind.AndroidTeeKeystore,
            _ => KeyProtectionKind.Unsupported
        };
        return level == KeyProtectionKind.Unsupported ? null : key;
    }

    internal const int Authenticators = (int)(KeyPropertiesAuthType.BiometricStrong | KeyPropertiesAuthType.DeviceCredential);

    private ISecretKey Generate(KeyGenerator keyGen, bool strongBox)
    {
        var builder = new KeyGenParameterSpec.Builder(keyAlias, KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt)
            .SetBlockModes(KeyProperties.BlockModeGcm)
            .SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone)
            .SetKeySize(256)
            .SetUserAuthenticationRequired(true)
            .SetUserAuthenticationParameters(0, Authenticators)
            .SetInvalidatedByBiometricEnrollment(true)
            .SetUnlockedDeviceRequired(true)
            .SetIsStrongBoxBacked(strongBox);
        keyGen.Init(builder.Build());
        return keyGen.GenerateKey() ?? throw new CryptographicException("Keystore key generation failed.");
    }
}
