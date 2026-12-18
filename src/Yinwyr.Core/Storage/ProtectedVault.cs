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
            try
            {
                var files = Directory.EnumerateFileSystemEntries(root);
                bool interrupted = false;
                foreach (string path in files)
                {
                    string name = Path.GetFileName(path);
                    if (name.Equals("vault.key", StringComparison.OrdinalIgnoreCase))
                        return File.GetAttributes(path).HasFlag(FileAttributes.Directory)
                            ? VaultPresence.Interrupted : VaultPresence.Present;
                    if (name.StartsWith("vault.key.", StringComparison.OrdinalIgnoreCase) ||
                        name.Equals("vault.device", StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith("vault.device.", StringComparison.OrdinalIgnoreCase) ||
                        name.Contains(".vault", StringComparison.OrdinalIgnoreCase))
                        interrupted = true;
                }
                return interrupted ? VaultPresence.Interrupted : VaultPresence.Absent;
            }
            catch (DirectoryNotFoundException) { return VaultPresence.Absent; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { return VaultPresence.Unavailable; }
        }
    }

    public bool IsProtectionQualified => protector.ProbeQualification().CanProtectKeys;
    public bool CanOpenExisting => CanUseProtector(protector.ProbeQualification(), openingExisting: true);
    public bool HasDeviceUnlock => Presence == VaultPresence.Present && File.Exists(DeviceDescriptorPath);
    public bool CanCreateDeviceUnlock => deviceKeyProtector?.ProbeQualification().CanProtectDeviceLocalKeys == true;
    public bool CanUseDeviceUnlock => HasDeviceUnlock && CanCreateDeviceUnlock &&
        CanUseProtector(protector.ProbeQualification(), openingExisting: true);

    public async Task<EncryptedVault> CreateAsync(CancellationToken ct = default, bool enableDeviceUnlock = false)
    {
        ct.ThrowIfCancellationRequested();
        RequireQualifiedProtector();
        if (enableDeviceUnlock && !CanCreateDeviceUnlock)
            throw new CryptographicException("Device convenience unlock is unavailable.");
        Directory.CreateDirectory(root);
        using var guard = AcquireLifecycleLock();
        // A missing descriptor with surviving data is not a new installation.
        if (Presence != VaultPresence.Absent)
            throw new InvalidOperationException("An existing or interrupted vault requires recovery.");

        byte[] id = RandomNumberGenerator.GetBytes(16);
        string database = DatabasePath(id);
        string temporary = DescriptorPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string? deviceTemporary = null;
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[]? deviceWrapped = null;
        EncryptedVault? vault = null;
        bool reserved = false;
        bool primaryPublished = false;
        bool devicePublished = false;
        bool complete = false;
        try
        {
            byte[] wrapped = await protector.WrapAsync(key, Context(id), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (wrapped.Length is < 1 or > MaxWrappedKeyLength)
                throw new CryptographicException("Invalid platform key envelope.");
            if (enableDeviceUnlock)
            {
                deviceWrapped = await deviceKeyProtector!.WrapAsync(key, DeviceContext(id), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                if (deviceWrapped.Length is < 1 or > MaxWrappedKeyLength)
                    throw new CryptographicException("Invalid device key envelope.");
            }

            using (File.Open(database, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            reserved = true;
            vault = EncryptedVault.OpenOrCreate(database, key);

            // Publish descriptors only after SQLite has created and committed its schema.
            WriteDescriptorFile(temporary, FormatVersion, id, wrapped, ct);
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, DescriptorPath, overwrite: false);
            primaryPublished = true;

            if (deviceWrapped is not null)
            {
                deviceTemporary = DeviceDescriptorPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                WriteDescriptorFile(deviceTemporary, DeviceFormatVersion, id, deviceWrapped, ct);
                ct.ThrowIfCancellationRequested();
                File.Move(deviceTemporary, DeviceDescriptorPath, overwrite: false);
                devicePublished = true;
            }
            complete = true;
            if (File.Exists(SignedOutMarkerPath)) File.Delete(SignedOutMarkerPath);
            return vault;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (deviceWrapped is not null) CryptographicOperations.ZeroMemory(deviceWrapped);
            if (!complete)
            {
                vault?.Dispose();
                TryDelete(temporary);
                if (deviceTemporary is not null) TryDelete(deviceTemporary);
                if (devicePublished) TryDelete(DeviceDescriptorPath);
                if (primaryPublished) TryDelete(DescriptorPath);
                if (reserved && !File.Exists(DescriptorPath))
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
            var opened = EncryptedVault.OpenExisting(database, key);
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
        RequireQualifiedProtector(openingExisting: true);
        if (deviceKeyProtector is null || !deviceKeyProtector.ProbeQualification().CanProtectDeviceLocalKeys)
            throw new CryptographicException("Device convenience unlock is unavailable.");
        if (!Directory.Exists(root)) throw new InvalidDataException("Local vault is missing.");
        using var guard = AcquireLifecycleLock();
        byte[] descriptor = ReadDescriptor(DescriptorPath, FormatVersion);
        byte[] id = descriptor.AsSpan(1, 16).ToArray();
        string database = DatabasePath(id);
        if (!File.Exists(database) || new FileInfo(database).Length == 0)
            throw new InvalidDataException("The encrypted vault database is missing or empty.");
        if (!File.Exists(DeviceDescriptorPath))
            throw new CryptographicException("Device convenience unlock is not configured.");

        byte[] device = ReadDescriptor(DeviceDescriptorPath, DeviceFormatVersion);
        if (!CryptographicOperations.FixedTimeEquals(device.AsSpan(1, 16), id))
            throw new CryptographicException("Device unlock descriptor does not match this vault.");

        byte[] key = await deviceKeyProtector.UnwrapAsync(device[DeviceHeaderLength..], DeviceContext(id), ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (key.Length != 32) throw new CryptographicException("Invalid unwrapped vault key.");
            var opened = EncryptedVault.OpenExisting(database, key);
            if (ct.IsCancellationRequested)
            {
                opened.Dispose();
                ct.ThrowIfCancellationRequested();
            }
            return opened;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public async Task EnableDeviceUnlockAsync(EncryptedVault active, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        RequireQualifiedProtector(openingExisting: true);
        if (deviceKeyProtector is null || !deviceKeyProtector.ProbeQualification().CanProtectDeviceLocalKeys)
            throw new CryptographicException("Device convenience unlock is unavailable.");
        using var guard = AcquireLifecycleLock();
        byte[] descriptor = ReadDescriptor(DescriptorPath, FormatVersion);
        byte[] id = descriptor.AsSpan(1, 16).ToArray();
        byte[] key = await protector.UnwrapAsync(descriptor[HeaderLength..], Context(id), ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!active.MatchesKey(key))
                throw new CryptographicException("The unlock key does not match the open vault.");
            await WriteDeviceDescriptorAsync(id, key, overwrite: true, ct).ConfigureAwait(false);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public void DisableDeviceUnlock()
    {
        if (!Directory.Exists(root)) return;
        using var guard = AcquireLifecycleLock();
        if (File.Exists(DeviceDescriptorPath)) File.Delete(DeviceDescriptorPath);
        if (File.Exists(DeviceDescriptorPath))
            throw new IOException("Could not remove the device convenience envelope.");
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
