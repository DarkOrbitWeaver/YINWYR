using System.Security.Cryptography;
using Yinwyr.Core.Platform;

namespace Yinwyr.Core.Storage;

public enum VaultPresence { Absent, Present, Interrupted, Unavailable }

public sealed class ProtectedVault(string directory, IVaultKeyProtector protector, IVaultKeyProtector? deviceKeyProtector = null)
{
    private const byte FormatVersion = 1;
    private const byte DeviceFormatVersion = 1;
    private const int HeaderLength = 17;
    private const int DeviceHeaderLength = 17;
    private const int MaxWrappedKeyLength = 8192;
    private readonly string root = Path.GetFullPath(directory);
#if DEBUG
    private bool importedLocalTest;

    public static ProtectedVault ForImportedLocalTest(string directory, IVaultKeyProtector protector, IVaultKeyProtector? deviceKeyProtector = null) =>
        new(directory, protector, deviceKeyProtector) { importedLocalTest = true };
#endif

    private string DescriptorPath => Path.Combine(root, "vault.key");
    private string DeviceDescriptorPath => Path.Combine(root, "vault.device");
    private string SignedOutMarkerPath => Path.Combine(root, "signed.out");

    public bool Exists => Presence == VaultPresence.Present;
    public bool IsSignedOut => Presence == VaultPresence.Present && File.Exists(SignedOutMarkerPath);

    public void SetSignedOut(bool signedOut)
    {
        Directory.CreateDirectory(root);
        if (signedOut)
            File.WriteAllBytes(SignedOutMarkerPath, []);
        else if (File.Exists(SignedOutMarkerPath))
            File.Delete(SignedOutMarkerPath);
    }

    public VaultPresence Presence
    {
        get
        {
            if (IsBlockedByFile(root)) return VaultPresence.Unavailable;
            try
            {
                bool hasDescriptor = false;
                bool interrupted = false;
                bool hasDatabase = false;
                foreach (string path in Directory.EnumerateFileSystemEntries(root))
                {
                    string name = Path.GetFileName(path);
                    bool isKey = name.Equals("vault.key", StringComparison.OrdinalIgnoreCase);
                    bool isDevice = name.Equals("vault.device", StringComparison.OrdinalIgnoreCase);
                    if (isKey || isDevice)
                    {
                        if (File.GetAttributes(path).HasFlag(FileAttributes.Directory))
                            return VaultPresence.Interrupted;
                        hasDescriptor = true;
                        continue;
                    }
                    if (name.StartsWith("vault.key.", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("vault.device.", StringComparison.OrdinalIgnoreCase))
                        interrupted = true;
                    else if (name.Contains(".vault", StringComparison.OrdinalIgnoreCase))
                        hasDatabase = true;
                }
                if (hasDescriptor) return VaultPresence.Present;
                return interrupted || hasDatabase ? VaultPresence.Interrupted : VaultPresence.Absent;
            }
            catch (DirectoryNotFoundException)
            {
                return IsBlockedByFile(root) ? VaultPresence.Unavailable : VaultPresence.Absent;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return VaultPresence.Unavailable; }
        }
    }

    private static bool IsBlockedByFile(string path)
    {
        string? current = path;
        while (!string.IsNullOrEmpty(current))
        {
            if (File.Exists(current)) return true;
            string? parent = Path.GetDirectoryName(current);
            if (string.Equals(parent, current, StringComparison.Ordinal)) break;
            current = parent;
        }
        return false;
    }
    public bool IsProtectionQualified => CanCreateDeviceUnlock || CanCreateExternalUnlock;
    public bool CanOpenExisting =>
        (File.Exists(DeviceDescriptorPath) && CanCreateDeviceUnlock) ||
        (File.Exists(DescriptorPath) && CanUseProtector(protector.ProbeQualification(), openingExisting: true));
    public bool HasDeviceUnlock => Presence == VaultPresence.Present && File.Exists(DeviceDescriptorPath);
    public bool HasExternalUnlock => Presence == VaultPresence.Present && File.Exists(DescriptorPath);
    public bool CanCreateDeviceUnlock => deviceKeyProtector?.ProbeQualification().CanProtectDeviceLocalKeys == true;
    public bool CanCreateExternalUnlock => protector.ProbeQualification().CanProtectKeys;
    public bool CanUseDeviceUnlock => HasDeviceUnlock && CanCreateDeviceUnlock;


    public Task<EncryptedVault> CreateAsync(CancellationToken ct = default, bool enableDeviceUnlock = false) =>
        CreateCoreAsync(enableDeviceUnlock, requireUnlockKey: false, ct);

    public Task<EncryptedVault> CreateWithRequiredUnlockKeyAsync(CancellationToken ct = default) =>
        CreateCoreAsync(enableDeviceUnlock: false, requireUnlockKey: true, ct);

    private async Task<EncryptedVault> CreateCoreAsync(bool enableDeviceUnlock, bool requireUnlockKey, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool deviceProtected = enableDeviceUnlock && CanCreateDeviceUnlock;
        if (enableDeviceUnlock && !deviceProtected)
            throw new CryptographicException("Device unlock is unavailable.");
        if (!deviceProtected) RequireQualifiedProtector();
        Directory.CreateDirectory(root);
        using var guard = AcquireLifecycleLock();
        if (Presence != VaultPresence.Absent)
            throw new InvalidOperationException("An existing or interrupted vault requires recovery.");

        byte[] id = RandomNumberGenerator.GetBytes(16);
        string database = DatabasePath(id);
        string descriptorPath = deviceProtected ? DeviceDescriptorPath : DescriptorPath;
        byte descriptorVersion = deviceProtected ? DeviceFormatVersion : FormatVersion;
        string descriptorTemporary = descriptorPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[]? wrapped = null;
        EncryptedVault? vault = null;
        bool reserved = false;
        bool published = false;
        bool complete = false;
        try
        {
            wrapped = deviceProtected
                ? await deviceKeyProtector!.WrapAsync(key, DeviceContext(id), ct).ConfigureAwait(false)
                : await protector.WrapAsync(key, Context(id), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (wrapped.Length is < 1 or > MaxWrappedKeyLength)
                throw new CryptographicException("Invalid key envelope.");

            using (File.Open(database, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            reserved = true;
            vault = EncryptedVault.OpenOrCreate(database, key);
            if (requireUnlockKey) vault.SetLockMode(AppLockMode.RequireUnlockKey);

            WriteDescriptorFile(descriptorTemporary, descriptorVersion, id, wrapped, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(descriptorTemporary, descriptorPath, overwrite: false);
            published = true;
            complete = true;
            if (File.Exists(SignedOutMarkerPath)) File.Delete(SignedOutMarkerPath);
            return vault;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (wrapped is not null) CryptographicOperations.ZeroMemory(wrapped);
            if (!complete)
            {
                vault?.Dispose();
                TryDelete(descriptorTemporary);
                if (published) TryDelete(descriptorPath);
                if (reserved && !File.Exists(descriptorPath))
                {
                    TryDelete(database + "-journal");
                    TryDelete(database);
                }
            }
        }
    }
    public async Task<EncryptedVault> OpenAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        RequireQualifiedProtector(openingExisting: true);
        if (!Directory.Exists(root)) throw new InvalidDataException("Local vault is missing.");
        using var guard = AcquireLifecycleLock();
        byte[] descriptor = ReadDescriptor(DescriptorPath, FormatVersion);
        byte[] id = descriptor.AsSpan(1, 16).ToArray();
        string database = DatabasePath(id);
        if (!File.Exists(database) || new FileInfo(database).Length == 0)
            throw new InvalidDataException("The encrypted vault database is missing or empty.");

        byte[] key = await protector.UnwrapAsync(descriptor[HeaderLength..], Context(id), ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (key.Length != 32) throw new CryptographicException("Invalid unwrapped vault key.");
            var opened = await Task.Run(() => EncryptedVault.OpenExisting(database, key), ct).ConfigureAwait(false);
            try
            {
                // A fresh full unlock keeps the convenience envelope aligned with the selected mode.
                if (deviceKeyProtector is not null && CanCreateDeviceUnlock)
                {
                    var mode = opened.ReadPrivacyPreferences().LockMode;
                    if (mode == AppLockMode.RequireUnlockKey)
                    {
                        if (File.Exists(DeviceDescriptorPath)) File.Delete(DeviceDescriptorPath);
                    }
                    else
                    {
                        // A full unlock restores quick unlock if the device key was replaced or invalidated.
                        await WriteDeviceDescriptorAsync(id, key, overwrite: true, ct).ConfigureAwait(false);
                    }
                }
                ct.ThrowIfCancellationRequested();
                return opened;
            }
            catch
            {
                opened.Dispose();
                throw;
            }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public async Task<EncryptedVault> OpenDeviceAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!CanCreateDeviceUnlock)
            throw new CryptographicException("Device unlock is unavailable.");
        if (!Directory.Exists(root)) throw new InvalidDataException("Local vault is missing.");
        using var guard = AcquireLifecycleLock();
        if (!File.Exists(DeviceDescriptorPath))
            throw new CryptographicException("Device unlock is not configured.");
        byte[] device = ReadDescriptor(DeviceDescriptorPath, DeviceFormatVersion);
        byte[] id = device.AsSpan(1, 16).ToArray();
        if (File.Exists(DescriptorPath))
        {
            byte[] primary = ReadDescriptor(DescriptorPath, FormatVersion);
            if (!CryptographicOperations.FixedTimeEquals(primary.AsSpan(1, 16), id))
                throw new CryptographicException("Vault descriptors do not match.");
        }
        string database = DatabasePath(id);
        if (!File.Exists(database) || new FileInfo(database).Length == 0)
            throw new InvalidDataException("The encrypted vault database is missing or empty.");

        byte[] key = await deviceKeyProtector!.UnwrapAsync(device[DeviceHeaderLength..], DeviceContext(id), ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (key.Length != 32) throw new CryptographicException("Invalid unwrapped vault key.");
            var opened = await Task.Run(() => EncryptedVault.OpenExisting(database, key), ct).ConfigureAwait(false);
            try
            {
                ct.ThrowIfCancellationRequested();
                // A device envelope must never bypass an explicitly stored external-key lock.
                if (opened.ReadPrivacyPreferences().LockMode == AppLockMode.RequireUnlockKey)
                    throw new InvalidDataException("This vault requires its saved unlock key.");
                return opened;
            }
            catch
            {
                opened.Dispose();
                throw;
            }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
    public async Task EnableDeviceUnlockAsync(EncryptedVault active, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!CanCreateDeviceUnlock)
            throw new CryptographicException("Device unlock is unavailable.");
        if (!Directory.Exists(root)) throw new InvalidDataException("Local vault is missing.");
        using var guard = AcquireLifecycleLock();
        byte[] descriptor;
        byte[] id;
        byte[] key;
        if (File.Exists(DescriptorPath))
        {
            RequireQualifiedProtector(openingExisting: true);
            descriptor = ReadDescriptor(DescriptorPath, FormatVersion);
            id = descriptor.AsSpan(1, 16).ToArray();
            key = await protector.UnwrapAsync(descriptor[HeaderLength..], Context(id), ct).ConfigureAwait(false);
        }
        else if (File.Exists(DeviceDescriptorPath))
        {
            descriptor = ReadDescriptor(DeviceDescriptorPath, DeviceFormatVersion);
            id = descriptor.AsSpan(1, 16).ToArray();
            key = await deviceKeyProtector!.UnwrapAsync(descriptor[DeviceHeaderLength..], DeviceContext(id), ct).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidDataException("Vault descriptor is missing.");
        }
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!active.MatchesKey(key))
                throw new CryptographicException("The unlock key does not match the open vault.");
            if (active.ReadPrivacyPreferences().LockMode == AppLockMode.RequireUnlockKey)
                throw new CryptographicException("This vault requires its saved unlock key.");
            if (!File.Exists(DeviceDescriptorPath))
                await WriteDeviceDescriptorAsync(id, key, overwrite: true, ct).ConfigureAwait(false);
            if (File.Exists(DescriptorPath))
            {
                File.Delete(DescriptorPath);
                if (File.Exists(DescriptorPath))
                    throw new IOException("Could not remove the external unlock envelope.");
            }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    // Turning on Secure lock generates and confirms a new external key
    // while the vault is open, then removes the device envelope last.
    public async Task EnableExternalLockAsync(EncryptedVault active, IVaultKeyProtector externalProtector, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (!CanCreateDeviceUnlock)
            throw new CryptographicException("Device unlock is unavailable.");
        if (!Directory.Exists(root)) throw new InvalidDataException("Local vault is missing.");
        if (!externalProtector.ProbeQualification().CanProtectKeys)
            throw new CryptographicException("External unlock key protection is unavailable.");
        using var guard = AcquireLifecycleLock();
        if (!File.Exists(DeviceDescriptorPath))
            throw new CryptographicException("Device unlock is required before creating a secure lock.");
        byte[] device = ReadDescriptor(DeviceDescriptorPath, DeviceFormatVersion);
        byte[] id = device.AsSpan(1, 16).ToArray();
        string database = DatabasePath(id);
        if (!File.Exists(database) || new FileInfo(database).Length == 0)
            throw new InvalidDataException("The encrypted vault database is missing or empty.");

        byte[] key = await deviceKeyProtector!.UnwrapAsync(device[DeviceHeaderLength..], DeviceContext(id), ct).ConfigureAwait(false);
        byte[]? wrapped = null;
        string temporary = DescriptorPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!active.MatchesKey(key))
                throw new CryptographicException("Device envelope does not match the open vault.");
            wrapped = await externalProtector.WrapAsync(key, Context(id), ct).ConfigureAwait(false);
            if (wrapped.Length is < 1 or > MaxWrappedKeyLength)
                throw new CryptographicException("Invalid external key envelope.");
            WriteDescriptorFile(temporary, FormatVersion, id, wrapped, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, DescriptorPath, overwrite: true);
            File.Delete(DeviceDescriptorPath);
            if (File.Exists(DeviceDescriptorPath))
                throw new IOException("Could not remove the device unlock envelope.");
        }
        finally
        {
            TryDelete(temporary);
            if (wrapped is not null) CryptographicOperations.ZeroMemory(wrapped);
            CryptographicOperations.ZeroMemory(key);
        }
    }

    // Irreversibly removes this device's vault: destroys key material where the platform
    // allows revocation (Android Keystore), then deletes the descriptors and database
    // files. Every step is attempted even if another fails, and a folder copy taken
    // before this call cannot be opened once the hardware key is gone.
    public async Task DestroyAsync(CancellationToken ct = default, bool eraseAllAppArtifacts = false)
    {
        bool failed = false;
        FileStream? guard = null;
        if (Directory.Exists(root))
        {
            try { guard = AcquireLifecycleLock(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
        }
        try
        {
            if (deviceKeyProtector is not null)
            {
                try { await deviceKeyProtector.DestroyAsync(ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException) { failed = true; }
            }
            try { await protector.DestroyAsync(ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or InvalidOperationException or OperationCanceledException) { failed = true; }
            if (Directory.Exists(root))
            {
                foreach (string path in Directory.EnumerateFiles(root))
                {
                    string name = Path.GetFileName(path);
                    if (eraseAllAppArtifacts && name.Equals("vault.lifecycle.lock", StringComparison.OrdinalIgnoreCase))
                        continue;
                    bool vaultArtifact = eraseAllAppArtifacts ||
                        name.Equals("vault.key", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("vault.key.", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("vault.device", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("vault.device.", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("signed.out", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("welcome.shown", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains(".vault", StringComparison.OrdinalIgnoreCase);
                    if (!vaultArtifact) continue;
                    try { File.Delete(path); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
                }
                if (eraseAllAppArtifacts)
                {
                    foreach (string dir in Directory.EnumerateDirectories(root))
                    {
                        try { Directory.Delete(dir, recursive: true); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed = true; }
                    }
                }
            }
        }
        finally { guard?.Dispose(); }
        if (eraseAllAppArtifacts && Directory.Exists(root))
        {
            TryDelete(Path.Combine(root, "vault.lifecycle.lock"));
            try
            {
                if (!Directory.EnumerateFileSystemEntries(root).Any())
                    Directory.Delete(root, recursive: false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        if (failed) throw new IOException("Local vault files could not all be removed.");
    }

    // Best-effort extraction of this installation's device identity solely to sign
    // a self-revocation request during an emergency locked-screen wipe. Never runs
    // when the vault requires an external unlock key (RequireUnlockKey).
    public async Task<(byte[] AccountId, byte[] DeviceId, byte[] ServiceP256PrivateKey)?> TryReadDeviceIdentityForSelfRevocationAsync(
        CancellationToken ct = default)
    {
        if (!CanUseDeviceUnlock || !HasDeviceUnlock || !Directory.Exists(root) || !File.Exists(DeviceDescriptorPath))
            return null;
        FileStream? guard = null;
        byte[]? key = null;
        EncryptedVault? opened = null;
        try
        {
            guard = AcquireLifecycleLock();
            byte[] device = ReadDescriptor(DeviceDescriptorPath, DeviceFormatVersion);
            byte[] id = device.AsSpan(1, 16).ToArray();
            string database = DatabasePath(id);
            if (!File.Exists(database) || new FileInfo(database).Length == 0)
                return null;
            key = await deviceKeyProtector!.UnwrapAsync(device[DeviceHeaderLength..], DeviceContext(id), ct).ConfigureAwait(false);
            if (key.Length != 32) return null;
            opened = EncryptedVault.OpenExisting(database, key);
            var privacy = opened.ReadPrivacyPreferences();
            if (privacy.LockMode == AppLockMode.RequireUnlockKey)
                return null;
            var account = opened.LoadAccountState();
            if (account is null) return null;
            try
            {
                if (account.IsRetired || account.AccountId.Length != 32 ||
                    account.OwnDeviceId.Length != 16 || account.ServiceP256PrivateKey.Length == 0)
                    return null;
                return (account.AccountId.ToArray(), account.OwnDeviceId.ToArray(), account.ServiceP256PrivateKey.ToArray());
            }
            finally
            {
                CryptographicOperations.ZeroMemory(account.ServiceP256PrivateKey);
                CryptographicOperations.ZeroMemory(account.MlsSigningPrivateSeed);
                CryptographicOperations.ZeroMemory(account.ArchiveWriterPrivateSeed);
                if (account.WrappedAdminPrivateSeed is not null)
                    CryptographicOperations.ZeroMemory(account.WrappedAdminPrivateSeed);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidDataException or InvalidOperationException or OperationCanceledException)
        {
            return null;
        }
        finally
        {
            opened?.Dispose();
            guard?.Dispose();
            if (key is not null) CryptographicOperations.ZeroMemory(key);
        }
    }
    // Re-entering the external secret must unlock the same vault that is currently open.
    public async Task VerifyUnlockAsync(EncryptedVault active, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        RequireQualifiedProtector(openingExisting: true);
        using var guard = AcquireLifecycleLock();
        byte[] descriptor = ReadDescriptor(DescriptorPath, FormatVersion);
        byte[] id = descriptor.AsSpan(1, 16).ToArray();
        byte[] key = await protector.UnwrapAsync(descriptor[HeaderLength..], Context(id), ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!active.MatchesKey(key)) throw new CryptographicException("The unlock key does not match the open vault.");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private async Task WriteDeviceDescriptorAsync(byte[] id, byte[] key, bool overwrite, CancellationToken ct)
    {
        byte[] wrapped = await deviceKeyProtector!.WrapAsync(key, DeviceContext(id), ct).ConfigureAwait(false);
        string temporary = DeviceDescriptorPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            ct.ThrowIfCancellationRequested();
            if (wrapped.Length is < 1 or > MaxWrappedKeyLength)
                throw new CryptographicException("Invalid device key envelope.");
            WriteDescriptorFile(temporary, DeviceFormatVersion, id, wrapped, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, DeviceDescriptorPath, overwrite);
        }
        finally
        {
            TryDelete(temporary);
            CryptographicOperations.ZeroMemory(wrapped);
        }
    }

    private static void WriteDescriptorFile(string path, byte version, ReadOnlySpan<byte> id, ReadOnlySpan<byte> wrapped, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.None, 4096, FileOptions.WriteThrough);
        stream.WriteByte(version);
        stream.Write(id);
        stream.Write(wrapped);
        stream.Flush(flushToDisk: true);
    }

    private static byte[] ReadDescriptor(string path, byte expectedVersion)
    {
        if (!File.Exists(path)) throw new InvalidDataException("Vault descriptor is missing.");
        byte[] descriptor;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length is <= HeaderLength or > HeaderLength + MaxWrappedKeyLength)
                throw new InvalidDataException("Invalid vault descriptor.");
            descriptor = new byte[(int)stream.Length];
            stream.ReadExactly(descriptor);
        }
        if (descriptor[0] != expectedVersion) throw new InvalidDataException("Unsupported vault descriptor.");
        return descriptor;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private FileStream AcquireLifecycleLock() =>
        new(Path.Combine(root, "vault.lifecycle.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private string DatabasePath(ReadOnlySpan<byte> id) =>
        Path.Combine(root, Convert.ToHexStringLower(id) + ".vault");

    private static byte[] Context(ReadOnlySpan<byte> id) => [.. "yinwyr-vault-v1"u8, .. id];

    private static byte[] DeviceContext(ReadOnlySpan<byte> id) => [.. "yinwyr-vault-device-v1"u8, .. id];

    private bool CanUseProtector(PlatformQualificationReport report, bool openingExisting)
    {
#if DEBUG
        if (importedLocalTest && openingExisting && report.ProtectionKind == KeyProtectionKind.SoftwareTestOnly)
            return true;
#endif
        return report.CanProtectKeys;
    }

    private void RequireQualifiedProtector(bool openingExisting = false)
    {
        if (!CanUseProtector(protector.ProbeQualification(), openingExisting))
            throw new CryptographicException("Qualified vault key protection is unavailable.");
    }
}
