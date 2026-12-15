using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Yinwyr.Core.Platform;

public enum HardwareSecurityLevel
{
    Unsupported = 0,
    SoftwareTestOnly = 1,
    WindowsTpmCngWithDpapi = 2,
    AndroidTeeKeystore = 3,
    AndroidStrongBoxKeystore = 4
}

public sealed record PlatformQualificationReport(
    HardwareSecurityLevel SecurityLevel,
    bool IsHardwareKeyCustodyReady,
    bool CanEnforceUserVerificationForDecrypt,
    string DiagnosticSummary);

public interface IVaultKeyProtector
{
    PlatformQualificationReport ProbeQualification();
    byte[] WrapSecretKey(ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> purposeContext);
    byte[] UnwrapSecretKey(ReadOnlySpan<byte> wrappedBlob, ReadOnlySpan<byte> purposeContext);
}

// Tracks active unlock generation so any async dialog/picker/network callback from before lock is rejected.
public sealed class LockGenerationFence
{
    private long generation;

    public long CurrentGeneration => Volatile.Read(ref generation);

    public long AdvanceGeneration() => Interlocked.Increment(ref generation);

    public bool IsStillValid(long capturedGeneration) => Volatile.Read(ref generation) == capturedGeneration;
}

// Windows platform key guard probing TPM Platform Crypto Provider (CNG) + DPAPI defense in depth.
// Fails closed when TPM PCP is unavailable or cannot enforce authorization on this host.
public sealed class WindowsPlatformKeyGuard : IVaultKeyProtector
{
    private const string TpmProviderName = "Microsoft Platform Crypto Provider";
    private readonly string keyName;
    private static bool UserVerificationQualified => false;

    public WindowsPlatformKeyGuard(string keyName = "YinwyrVaultWrapV1")
    {
        this.keyName = keyName;
    }

    public PlatformQualificationReport ProbeQualification()
    {
        if (!OperatingSystem.IsWindows())
            return new PlatformQualificationReport(HardwareSecurityLevel.Unsupported, false, false, "Not running on Windows.");

        string stage = "create key";
        try
        {
            var provider = new CngProvider(TpmProviderName);
            using var probeKey = TryOpenOrCreateTpmKey(provider, "YinwyrProbe-" + Guid.NewGuid().ToString("N"), persist: false);
            if (probeKey is null)
            {
                return new PlatformQualificationReport(
                    HardwareSecurityLevel.Unsupported,
                    false,
                    false,
                    "TPM Platform Crypto Provider is not ready on this device.");
            }

            try
            {
                stage = "open RSA";
                using var rsa = new RSACng(probeKey);
                byte[] challenge = RandomNumberGenerator.GetBytes(32);
                stage = "encrypt OAEP-SHA256";
                byte[] wrapped = rsa.Encrypt(challenge, RSAEncryptionPadding.OaepSHA256);
                stage = "decrypt OAEP-SHA256";
                byte[] unwrapped = rsa.Decrypt(wrapped, RSAEncryptionPadding.OaepSHA256);
                bool roundTripOk = CryptographicOperations.FixedTimeEquals(challenge, unwrapped);
                CryptographicOperations.ZeroMemory(challenge);
                CryptographicOperations.ZeroMemory(unwrapped);

                if (!roundTripOk)
                    return new PlatformQualificationReport(HardwareSecurityLevel.Unsupported, false, false, "TPM OAEP round-trip check failed.");

                return new PlatformQualificationReport(
                    HardwareSecurityLevel.WindowsTpmCngWithDpapi,
                    IsHardwareKeyCustodyReady: false,
                    CanEnforceUserVerificationForDecrypt: false,
                    DiagnosticSummary: "TPM RSA-OAEP round trip passed. Vault key protection and user verification remain unqualified.");
            }
            finally
            {
                probeKey.Delete();
            }
        }
        catch (CryptographicException ex)
        {
            return new PlatformQualificationReport(
                HardwareSecurityLevel.Unsupported,
                false,
                false,
                $"TPM Platform Crypto Provider failed to {stage} (0x{ex.HResult:X8}): {ex.Message}");
        }
    }

    public byte[] WrapSecretKey(ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> purposeContext)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("WindowsPlatformKeyGuard requires Windows.");
        if (secretKey.Length != 32)
            throw new ArgumentException("Expected 32-byte key.", nameof(secretKey));

        if (!UserVerificationQualified)
            throw new CryptographicException("User verification for the vault key has not been qualified.");

        var provider = new CngProvider(TpmProviderName);
        using var tpmKey = TryOpenOrCreateTpmKey(provider, keyName, persist: true)
            ?? throw new CryptographicException("Hardware TPM key unavailable; refusing software-only fallback.");

        using var rsa = new RSACng(tpmKey);
        byte[] tpmCipher = rsa.Encrypt(secretKey.ToArray(), RSAEncryptionPadding.OaepSHA256);
        try
        {
            return WindowsDpapi.Protect(tpmCipher, purposeContext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tpmCipher);
        }
    }

    public byte[] UnwrapSecretKey(ReadOnlySpan<byte> wrappedBlob, ReadOnlySpan<byte> purposeContext)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("WindowsPlatformKeyGuard requires Windows.");

        if (!UserVerificationQualified)
            throw new CryptographicException("User verification for the vault key has not been qualified.");

        var provider = new CngProvider(TpmProviderName);
        if (!CngKey.Exists(keyName, provider))
            throw new CryptographicException("Hardware TPM wrapping key missing or invalidated.");

        byte[] tpmCipher = WindowsDpapi.Unprotect(wrappedBlob, purposeContext);
        try
        {
            using var tpmKey = CngKey.Open(keyName, provider);
            using var rsa = new RSACng(tpmKey);
            return rsa.Decrypt(tpmCipher, RSAEncryptionPadding.OaepSHA256);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tpmCipher);
        }
    }

    [SupportedOSPlatform("windows")]
    private static CngKey? TryOpenOrCreateTpmKey(CngProvider provider, string name, bool persist)
    {
        try
        {
            if (persist && CngKey.Exists(name, provider))
                return CngKey.Open(name, provider);

            var creation = new CngKeyCreationParameters
            {
                Provider = provider,
                ExportPolicy = CngExportPolicies.None,
                KeyUsage = CngKeyUsages.Decryption,
                UIPolicy = new CngUIPolicy(CngUIProtectionLevels.ForceHighProtection, "YINWYR Vault", "Unlock local encrypted vault")
            };
            creation.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(2048), CngPropertyOptions.None));

            if (!persist)
            {
                creation.UIPolicy = null;
                return CngKey.Create(CngAlgorithm.Rsa, name, creation);
            }

            return CngKey.Create(CngAlgorithm.Rsa, name, creation);
        }
        catch (CryptographicException) when (persist)
        {
            return null;
        }
    }
}

internal static partial class WindowsDpapi
{
    private const uint CryptprotectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct DataBlob
    {
        public uint cbData;
        public byte* pbData;
    }

    [SupportedOSPlatform("windows")]
    public static unsafe byte[] Protect(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> entropy)
    {
        fixed (byte* pData = plaintext)
        fixed (byte* pEnt = entropy)
        {
            var inBlob = new DataBlob { cbData = (uint)plaintext.Length, pbData = pData };
            var entBlob = new DataBlob { cbData = (uint)entropy.Length, pbData = pEnt };
            if (!CryptProtectData(ref inBlob, nint.Zero, entropy.IsEmpty ? nint.Zero : (nint)(&entBlob), nint.Zero, nint.Zero, CryptprotectUiForbidden, out var outBlob))
                throw new CryptographicException(Marshal.GetLastWin32Error());

            try
            {
                byte[] result = new byte[outBlob.cbData];
                Marshal.Copy((nint)outBlob.pbData, result, 0, result.Length);
                return result;
            }
            finally
            {
                if (outBlob.pbData != null)
                {
                    CryptographicOperations.ZeroMemory(new Span<byte>(outBlob.pbData, (int)outBlob.cbData));
                    LocalFree((nint)outBlob.pbData);
                }
            }
        }
    }

    [SupportedOSPlatform("windows")]
    public static unsafe byte[] Unprotect(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> entropy)
    {
        fixed (byte* pData = ciphertext)
        fixed (byte* pEnt = entropy)
        {
            var inBlob = new DataBlob { cbData = (uint)ciphertext.Length, pbData = pData };
            var entBlob = new DataBlob { cbData = (uint)entropy.Length, pbData = pEnt };
            if (!CryptUnprotectData(ref inBlob, nint.Zero, entropy.IsEmpty ? nint.Zero : (nint)(&entBlob), nint.Zero, nint.Zero, CryptprotectUiForbidden, out var outBlob))
                throw new CryptographicException(Marshal.GetLastWin32Error());

            try
            {
                byte[] result = new byte[outBlob.cbData];
                Marshal.Copy((nint)outBlob.pbData, result, 0, result.Length);
                return result;
            }
            finally
            {
                if (outBlob.pbData != null)
                {
                    CryptographicOperations.ZeroMemory(new Span<byte>(outBlob.pbData, (int)outBlob.cbData));
                    LocalFree((nint)outBlob.pbData);
                }
            }
        }
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(
        ref DataBlob pDataIn,
        nint szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint hMem);
}
