namespace Yinwyr.Core.Platform;

public enum KeyProtectionKind
{
    Unsupported = 0,
    SoftwareTestOnly = 1,
    // Value 2 was the retired TPM experiment. Never reuse it.
    AndroidTeeKeystore = 3,
    AndroidStrongBoxKeystore = 4,
    ExternalSecret = 5,
    ExternalSecretAndHardware = 6,
    DeviceLocalKey = 7,
    Passphrase = 8
}

public sealed record PlatformQualificationReport(
    KeyProtectionKind ProtectionKind,
    bool IsHardwareKeyCustodyReady,
    bool CanEnforceUserVerificationForDecrypt,
    string DiagnosticSummary,
    bool IsExternalSecretProtectionQualified = false,
    bool IsDeviceLocalProtectionQualified = false,
    bool IsPassphraseProtectionQualified = false)
{
    public bool CanProtectKeys => ProtectionKind switch
    {
        KeyProtectionKind.ExternalSecret => !OperatingSystem.IsAndroid() && IsExternalSecretProtectionQualified,
        KeyProtectionKind.ExternalSecretAndHardware =>
            IsExternalSecretProtectionQualified && IsHardwareKeyCustodyReady && CanEnforceUserVerificationForDecrypt,
        KeyProtectionKind.Passphrase => IsPassphraseProtectionQualified,
        _ => false
    };

    public bool CanProtectDeviceLocalKeys =>
        ProtectionKind == KeyProtectionKind.DeviceLocalKey && IsDeviceLocalProtectionQualified;

    public bool CanProtectPrivateKeys => CanProtectKeys || CanProtectDeviceLocalKeys;
}

public interface IVaultKeyProtector
{
    PlatformQualificationReport ProbeQualification();
    Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct);
    Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct);
    // Destroys key material this protector owns so envelopes it wrapped cannot be opened
    // again (used when a PIN lockout signs the account out). Protectors whose key is the
    // OS user's own master key cannot revoke copies and leave this as a no-op.
    Task DestroyAsync(CancellationToken ct = default) => Task.CompletedTask;
}

// Tracks active unlock generation so any async dialog/picker/network callback from before lock is rejected.
public sealed class LockGenerationFence
{
    private long generation;

    public long CurrentGeneration => Volatile.Read(ref generation);

    public long AdvanceGeneration() => Interlocked.Increment(ref generation);

    public bool IsStillValid(long capturedGeneration) => Volatile.Read(ref generation) == capturedGeneration;
}
