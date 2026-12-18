using System.Security.Cryptography;
using Yinwyr.Core.Platform;

namespace Yinwyr.Core.Storage;

public enum VaultPresence { Absent, Present, Interrupted, Unavailable }

public sealed class ProtectedVault(string directory, IVaultKeyProtector protector)
{
    private const byte FormatVersion = 1;
    private const int HeaderLength = 17;
    private const int MaxWrappedKeyLength = 8192;
    private readonly string root = Path.GetFullPath(directory);
#if DEBUG
    private bool importedLocalTest;

    public static ProtectedVault ForImportedLocalTest(string directory, IVaultKeyProtector protector) =>
        new(directory, protector) { importedLocalTest = true };
#endif

    private string DescriptorPath => Path.Combine(root, "vault.key");

    public bool Exists => Presence == VaultPresence.Present;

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

    public async Task<EncryptedVault> CreateAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        RequireQualifiedProtector();
        Directory.CreateDirectory(root);
        using var guard = AcquireLifecycleLock();
        // A missing descriptor with surviving data is not a new installation.
        if (Presence != VaultPresence.Absent)
            throw new InvalidOperationException("An existing or interrupted vault requires recovery.");

        byte[] id = RandomNumberGenerator.GetBytes(16);
        string database = DatabasePath(id);
        string temporary = DescriptorPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        byte[] key = RandomNumberGenerator.GetBytes(32);
        EncryptedVault? vault = null;
        bool reserved = false;
        bool temporaryCreated = false;
        bool published = false;
        try
        {
            byte[] wrapped = await protector.WrapAsync(key, Context(id), ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (wrapped.Length is < 1 or > MaxWrappedKeyLength)
                throw new CryptographicException("Invalid platform key envelope.");

            using (File.Open(database, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
            reserved = true;
            vault = EncryptedVault.OpenOrCreate(database, key);

            // Publish the descriptor only after SQLite has created and committed its schema.
            // Never recreate an existing database when its descriptor or data is missing.
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                FileShare.None, 4096, FileOptions.WriteThrough))
            {
                temporaryCreated = true;
                stream.WriteByte(FormatVersion);
                stream.Write(id);
                stream.Write(wrapped);
                stream.Flush(flushToDisk: true);
            }
            ct.ThrowIfCancellationRequested();
            File.Move(temporary, DescriptorPath, overwrite: false);
            published = true;
            return vault;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (!published)
            {
                vault?.Dispose();
                if (temporaryCreated) File.Delete(temporary);
                if (reserved && !File.Exists(DescriptorPath))
                {
                    File.Delete(database + "-journal");
                    File.Delete(database);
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
        byte[] descriptor = ReadDescriptor();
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
            if (ct.IsCancellationRequested)
            {
                opened.Dispose();
                ct.ThrowIfCancellationRequested();
            }
            return opened;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    // Re-entering the external secret must unlock the same vault that is currently open.
    public async Task VerifyUnlockAsync(EncryptedVault active, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        RequireQualifiedProtector(openingExisting: true);
        using var guard = AcquireLifecycleLock();
        byte[] descriptor = ReadDescriptor();
        byte[] id = descriptor.AsSpan(1, 16).ToArray();
        byte[] key = await protector.UnwrapAsync(descriptor[HeaderLength..], Context(id), ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!active.MatchesKey(key)) throw new CryptographicException("The unlock key does not match the open vault.");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private byte[] ReadDescriptor()
    {
        byte[] descriptor;
        using (var stream = new FileStream(DescriptorPath, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length is <= HeaderLength or > HeaderLength + MaxWrappedKeyLength)
                throw new InvalidDataException("Invalid vault descriptor.");
            descriptor = new byte[(int)stream.Length];
            stream.ReadExactly(descriptor);
        }
        if (descriptor[0] != FormatVersion) throw new InvalidDataException("Unsupported vault descriptor.");
        return descriptor;
    }

    private FileStream AcquireLifecycleLock() =>
        new(Path.Combine(root, "vault.lifecycle.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    private string DatabasePath(ReadOnlySpan<byte> id) =>
        Path.Combine(root, Convert.ToHexStringLower(id) + ".vault");

    private static byte[] Context(ReadOnlySpan<byte> id) => [.. "yinwyr-vault-v1"u8, .. id];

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
