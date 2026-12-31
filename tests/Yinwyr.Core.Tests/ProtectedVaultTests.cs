using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class ProtectedVaultTests
{
    // Exercises the storage contract only. This is not hardware qualification.
    private sealed class Protector : IVaultKeyProtector, IDisposable
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public KeyProtectionKind Level { get; set; } = KeyProtectionKind.ExternalSecret;
        public bool Authorized { get; set; } = true;
        public bool DeviceLocalAuthorized { get; set; } = true;
        public bool FailUnwrap { get; set; }
        public bool FailWrap { get; set; }
        public PlatformQualificationReport ProbeQualification() => new(Level, false, false, "Test fixture", Authorized, DeviceLocalAuthorized);
        public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (FailWrap) throw new CryptographicException("External secret generation must not run.");
            byte[] envelope = new byte[60];
            RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(envelope.AsSpan(0, 12), secretKey, envelope.AsSpan(12, 32), envelope.AsSpan(44, 16), purposeContext);
            return Task.FromResult(envelope);
        }

        public Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (FailUnwrap) throw new CryptographicException("Primary unwrap must not be called.");
            byte[] secret = new byte[32];
            try
            {
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(wrappedBlob.AsSpan(0, 12), wrappedBlob.AsSpan(12, 32), wrappedBlob.AsSpan(44, 16), secret, purposeContext);
                return Task.FromResult(secret);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(secret);
                throw;
            }
        }

        public bool FailDestroy { get; set; }
        public bool Destroyed { get; private set; }
        public Task DestroyAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (FailDestroy) throw new CryptographicException("Test destroy failure.");
            Destroyed = true;
            CryptographicOperations.ZeroMemory(key);
            return Task.CompletedTask;
        }

        public void Dispose() => CryptographicOperations.ZeroMemory(key);
    }

    [Fact]
    public async Task OpensExistingVaultAndRefusesMissingOrTamperedData()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var protector = new Protector();
        try
        {
            var store = new ProtectedVault(root, protector);
            Assert.Equal(VaultPresence.Absent, store.Presence);
            using (var vault = await store.CreateAsync())
            {
                Assert.Equal("ok", vault.VerifyIntegrity());
                await store.VerifyUnlockAsync(vault);
                using var otherProtector = new Protector();
                await Assert.ThrowsAnyAsync<CryptographicException>(() => new ProtectedVault(root, otherProtector).VerifyUnlockAsync(vault));
                string otherRoot = root + "-other";
                try
                {
                    var otherStore = new ProtectedVault(otherRoot, protector);
                    using var otherVault = await otherStore.CreateAsync();
                    await Assert.ThrowsAnyAsync<CryptographicException>(() => otherStore.VerifyUnlockAsync(vault));
                }
                finally { if (Directory.Exists(otherRoot)) Directory.Delete(otherRoot, true); }
                Assert.Equal(VaultPresence.Present, store.Presence);
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateAsync());
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.OpenAsync());
            }
            using (var reopened = await store.OpenAsync())
                Assert.Equal("ok", reopened.VerifyIntegrity());

            string descriptor = Path.Combine(root, "vault.key");
            byte[] original = File.ReadAllBytes(descriptor);
            byte[] altered = original.ToArray();
            altered[^1] ^= 1;
            File.WriteAllBytes(descriptor, altered);
            await Assert.ThrowsAnyAsync<CryptographicException>(() => store.OpenAsync());
            File.WriteAllBytes(descriptor, original);

            using var wrongProtector = new Protector();
            await Assert.ThrowsAnyAsync<CryptographicException>(() => new ProtectedVault(root, wrongProtector).OpenAsync());

            string database = Assert.Single(Directory.GetFiles(root, "*.vault"));
            File.Delete(descriptor);
            Assert.Equal(VaultPresence.Interrupted, store.Presence);
            await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateAsync());
            Assert.True(File.Exists(database));

            File.WriteAllBytes(descriptor, original);
            File.Delete(database);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.OpenAsync());
            Assert.False(File.Exists(database));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegularFileInVaultPathMakesItUnavailable(bool blockedByParent)
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-blocked-vault-");
        string file = Path.Combine(directory.FullName, "blocked");
        using var protector = new Protector();
        try
        {
            File.WriteAllText(file, "keep this file");
            string root = blockedByParent ? Path.Combine(file, "parent", "vault") : file;
            var store = new ProtectedVault(root, protector);

            Assert.Equal(VaultPresence.Unavailable, store.Presence);
            await Assert.ThrowsAnyAsync<IOException>(() => store.CreateAsync());
            Assert.Equal("keep this file", File.ReadAllText(file));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task RequiredUnlockVaultNeverCreatesAnOsOnlyEnvelope()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var external = new Protector { Authorized = false };
        using var device = new Protector { Level = KeyProtectionKind.DeviceLocalKey };
        try
        {
            var store = new ProtectedVault(root, external, device);
            await Assert.ThrowsAsync<CryptographicException>(() => store.CreateWithRequiredUnlockKeyAsync());
            Assert.Equal(VaultPresence.Absent, store.Presence);

            external.Authorized = true;
            using (var vault = await store.CreateWithRequiredUnlockKeyAsync())
                Assert.Equal(AppLockMode.RequireUnlockKey, vault.ReadPrivacyPreferences().LockMode);

            await Assert.ThrowsAsync<CryptographicException>(() => store.OpenDeviceAsync());
            using var wrong = new Protector();
            await Assert.ThrowsAnyAsync<CryptographicException>(() => new ProtectedVault(root, wrong, device).OpenAsync());

            using var opened = await store.OpenAsync();
            Assert.Equal("ok", opened.VerifyIntegrity());
            await Assert.ThrowsAsync<CryptographicException>(() => store.EnableDeviceUnlockAsync(opened));
            Assert.True(store.HasExternalUnlock);
            Assert.False(store.HasDeviceUnlock);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DeviceOnlyVaultCreatesNoExternalEnvelopeAndSecureLockIsExplicit()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var primary = new Protector { FailWrap = true };
        using var device = new Protector { Level = KeyProtectionKind.DeviceLocalKey };
        try
        {
            var store = new ProtectedVault(root, primary, device);
            using (var vault = await store.CreateAsync(enableDeviceUnlock: true))
                Assert.Equal("ok", vault.VerifyIntegrity());
            Assert.True(store.HasDeviceUnlock && store.CanUseDeviceUnlock && store.CanOpenExisting);
            Assert.False(File.Exists(Path.Combine(root, "vault.key")));
            Assert.True(File.Exists(Path.Combine(root, "vault.device")));
            using (var vault = await store.OpenDeviceAsync())
                Assert.Equal("ok", vault.VerifyIntegrity());

            using (var rejectingPrimary = new Protector { FailUnwrap = true })
            {
                var deviceOnly = new ProtectedVault(root, rejectingPrimary, device);
                Assert.True(deviceOnly.CanOpenExisting);
                using var vault = await deviceOnly.OpenDeviceAsync();
                Assert.Equal("ok", vault.VerifyIntegrity());
            }

            using (var wrongDevice = new Protector { Level = KeyProtectionKind.DeviceLocalKey })
                await Assert.ThrowsAnyAsync<CryptographicException>(() =>
                    new ProtectedVault(root, new Protector(), wrongDevice).OpenDeviceAsync());

            // Turning on secure lock generates the external key on demand and removes the device envelope last.
            primary.FailWrap = false;
            string devicePath = Path.Combine(root, "vault.device");
            string keyPath = Path.Combine(root, "vault.key");
            using (var vault = await store.OpenDeviceAsync())
            {
                await store.EnableExternalLockAsync(vault, primary);
                vault.SetLockMode(AppLockMode.RequireUnlockKey);
            }
            Assert.False(File.Exists(devicePath));
            Assert.True(File.Exists(keyPath));
            await Assert.ThrowsAnyAsync<CryptographicException>(() => store.OpenDeviceAsync());
            using (var vault = await store.OpenAsync())
                Assert.Equal(AppLockMode.RequireUnlockKey, vault.ReadPrivacyPreferences().LockMode);

            // Turning secure lock off restores the OS envelope and removes the external key.
            using (var vault = await store.OpenAsync())
            {
                vault.SetLockMode(AppLockMode.Normal);
                await store.EnableDeviceUnlockAsync(vault);
            }
            Assert.True(File.Exists(devicePath));
            Assert.False(File.Exists(keyPath));
            using (var vault = await store.OpenDeviceAsync())
                Assert.Equal(AppLockMode.Normal, vault.ReadPrivacyPreferences().LockMode);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }
    [Fact]
    public async Task RefusesUnqualifiedProtectorAndCancelledCreation()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string freshRoot = root + "-fresh";
        using var protector = new Protector { Authorized = false };
        try
        {
            var store = new ProtectedVault(root, protector);
            await Assert.ThrowsAsync<CryptographicException>(() => store.CreateAsync());
            protector.Authorized = true;
            protector.Level = KeyProtectionKind.SoftwareTestOnly;
            await Assert.ThrowsAsync<CryptographicException>(() => store.CreateAsync());
            protector.Level = KeyProtectionKind.ExternalSecret;
            using (var created = await store.CreateAsync())
                Assert.Equal("ok", created.VerifyIntegrity());
#if DEBUG
            protector.Authorized = false;
            protector.Level = KeyProtectionKind.SoftwareTestOnly;
            var imported = ProtectedVault.ForImportedLocalTest(root, protector);
            Assert.False(imported.IsProtectionQualified);
            Assert.True(imported.CanOpenExisting);
            await Assert.ThrowsAsync<CryptographicException>(() => imported.CreateAsync());
            using (var reopened = await imported.OpenAsync())
                Assert.Equal("ok", reopened.VerifyIntegrity());
#endif
            protector.Authorized = true;
            protector.Level = KeyProtectionKind.ExternalSecret;
            var fresh = new ProtectedVault(freshRoot, protector);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fresh.CreateAsync(new CancellationToken(true)));
            Assert.False(Directory.Exists(freshRoot));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (Directory.Exists(freshRoot)) Directory.Delete(freshRoot, true);
        }
    }

    [Fact]
    public async Task RejectsConfiguredPinWithoutValidMaterial()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var protector = new Protector();
        try
        {
            var store = new ProtectedVault(root, protector);
            using var vault = await store.CreateAsync();
            vault.SetPinLock("482915");
            Assert.False(vault.ResetMalformedPinLock());
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE local_privacy SET pin_hash=NULL WHERE id=1;";
                cmd.ExecuteNonQuery();
                return 0;
            });
            Assert.Throws<InvalidDataException>(() => vault.ReadPrivacyPreferences());
            Assert.True(vault.ResetMalformedPinLock());
            Assert.Equal(new PrivacyPreferences(AppLockMode.Normal, false, ProtectScreenContent: true),
                vault.ReadPrivacyPreferences());
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task DeviceEnvelopeCannotBypassStoredExternalLock()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var primary = new Protector();
        using var device = new Protector { Level = KeyProtectionKind.DeviceLocalKey };
        try
        {
            var store = new ProtectedVault(root, primary, device);
            using (var vault = await store.CreateAsync(enableDeviceUnlock: true))
                Assert.Equal("ok", vault.VerifyIntegrity());
            string devicePath = Path.Combine(root, "vault.device");
            byte[] staleDevice = await File.ReadAllBytesAsync(devicePath);
            using (var opened = await store.OpenDeviceAsync())
            {
                await store.EnableExternalLockAsync(opened, primary);
                opened.SetLockMode(AppLockMode.RequireUnlockKey);
            }
            Assert.False(File.Exists(devicePath));
            await File.WriteAllBytesAsync(devicePath, staleDevice);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.OpenDeviceAsync());
            using var recovered = await store.OpenAsync();
            Assert.Equal(AppLockMode.RequireUnlockKey, recovered.ReadPrivacyPreferences().LockMode);
            Assert.False(File.Exists(devicePath));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void NewerVaultSchemaVersionIsRejectedBeforeMigration()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".vault");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                int version = vault.RunRead(conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "PRAGMA user_version;";
                    return Convert.ToInt32(cmd.ExecuteScalar());
                });
                Assert.Equal(EncryptedVault.CurrentSchemaVersion, version);
                vault.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "PRAGMA user_version = 99;";
                    cmd.ExecuteNonQuery();
                });
            }
            Assert.Throws<InvalidDataException>(() => EncryptedVault.OpenExisting(path, key));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + ".lock")) File.Delete(path + ".lock");
        }
    }

    [Fact]
    public async Task SecondWriterIsRejectedWhileFirstVaultIsOpen()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var protector = new Protector();
        try
        {
            var store = new ProtectedVault(root, protector);
            var first = await store.CreateAsync();
            try
            {
                first.EnsureConversation(new StoredConversation("chat", RandomNumberGenerator.GetBytes(32),
                    RandomNumberGenerator.GetBytes(32), false, false, false, 1));
                first.SaveDraft("chat", "first-writer-marker", 1);

                // The vault lockfile rejects a second writer before any key check,
                // and the lifecycle guard rejects recreating an existing vault.
                await Assert.ThrowsAsync<InvalidOperationException>(() => store.CreateAsync());
                string database = Assert.Single(Directory.GetFiles(root, "*.vault"));
                var secondOpen = Assert.Throws<InvalidOperationException>(
                    () => EncryptedVault.OpenExisting(database, RandomNumberGenerator.GetBytes(32)));
                Assert.Contains("already owns", secondOpen.Message);
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => new ProtectedVault(root, protector).OpenAsync());

                // The first writer is unaffected and keeps its committed draft.
                Assert.Equal("ok", first.VerifyIntegrity());
                first.SaveDraft("chat", "still-first-writer", 2);
            }
            finally { first.Dispose(); }

            using var reopened = await store.OpenAsync();
            Assert.Equal("ok", reopened.VerifyIntegrity());
            Assert.Equal("still-first-writer",
                Assert.Single(reopened.BuildWorkspaceSnapshot(false, false).Conversations).Draft);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public void FullDiskWriteRollsBackAndVaultStaysIntact()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".vault");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(path, key);
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    CREATE TABLE scratch_full(id INTEGER PRIMARY KEY, data BLOB NOT NULL);
                    INSERT INTO scratch_full(data) VALUES (zeroblob(64));
                    """;
                cmd.ExecuteNonQuery();
            });
            vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "VACUUM;";
                cmd.ExecuteNonQuery();
                return true;
            });
            int pageCount = vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA page_count;";
                return Convert.ToInt32(cmd.ExecuteScalar());
            });

            // Cap the file at its current size, then try to grow it by 1 MiB in
            // one transaction. This trips the pager limit (SQLITE_FULL); a real
            // ENOSPC surfaces as SQLITE_IOERR_WRITE through the same rollback path.
            vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = $"PRAGMA max_page_count = {pageCount};";
                cmd.ExecuteNonQuery();
                return true;
            });
            var full = Assert.Throws<SqliteException>(() => vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO scratch_full(data) VALUES (zeroblob(1048576));";
                cmd.ExecuteNonQuery();
            }));
            Assert.Equal(13, full.SqliteErrorCode);

            // The failed transaction left no partial row, journal, or damage.
            Assert.Equal(1, vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT count(*) FROM scratch_full;";
                return Convert.ToInt32(cmd.ExecuteScalar());
            }));
            Assert.Equal("ok", vault.VerifyIntegrity());
            Assert.False(File.Exists(path + "-journal"));
            Assert.Equal(EncryptedVault.CurrentSchemaVersion, vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA user_version;";
                return Convert.ToInt32(cmd.ExecuteScalar());
            }));

            vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "PRAGMA max_page_count = 1000000;";
                cmd.ExecuteNonQuery();
                return true;
            });
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO scratch_full(data) VALUES (zeroblob(1048576));";
                cmd.ExecuteNonQuery();
            });
            Assert.Equal(2, vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT count(*) FROM scratch_full;";
                return Convert.ToInt32(cmd.ExecuteScalar());
            }));
            Assert.Equal("ok", vault.VerifyIntegrity());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + ".lock")) File.Delete(path + ".lock");
            if (File.Exists(path + "-journal")) File.Delete(path + "-journal");
        }
    }

    [Fact]
    public async Task DescriptorVersionRollbackAndPlaintextResidueAreRejected()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string canary = "CANARY_VAULT_RESIDUE_991";
        using var protector = new Protector();
        try
        {
            var store = new ProtectedVault(root, protector);
            using (var vault = await store.CreateAsync())
            {
                vault.EnsureConversation(new StoredConversation("chat", RandomNumberGenerator.GetBytes(32),
                    RandomNumberGenerator.GetBytes(32), false, false, false, 1));
                vault.SaveDraft("chat", canary, 1);
            }
            string descriptor = Path.Combine(root, "vault.key");
            byte[] original = await File.ReadAllBytesAsync(descriptor);
            byte[] rolled = original.ToArray();
            rolled[0] = 2;
            await File.WriteAllBytesAsync(descriptor, rolled);
            await Assert.ThrowsAsync<InvalidDataException>(() => store.OpenAsync());
            await File.WriteAllBytesAsync(descriptor, original);

            byte[] marker = System.Text.Encoding.UTF8.GetBytes(canary);
            foreach (string file in Directory.GetFiles(root))
            {
                string name = Path.GetFileName(file);
                Assert.False(name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
                Assert.False(name.EndsWith("-journal", StringComparison.OrdinalIgnoreCase) ||
                    name.EndsWith("-wal", StringComparison.OrdinalIgnoreCase));
                byte[] bytes = await File.ReadAllBytesAsync(file);
                Assert.True(bytes.AsSpan().IndexOf(marker) < 0, $"Plaintext residue found in {name}.");
            }
            using var reopened = await store.OpenAsync();
            Assert.Equal("ok", reopened.VerifyIntegrity());
            Assert.Equal(canary, Assert.Single(reopened.BuildWorkspaceSnapshot(false, false).Conversations).Draft);
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
    }

    [Fact]
    public async Task PinLockoutDestroyLeavesRestoredVaultCopiesUnopenable()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string copy = root + "-copy";
        using var primary = new Protector { FailWrap = true };
        using var device = new Protector { Level = KeyProtectionKind.DeviceLocalKey };
        try
        {
            var store = new ProtectedVault(root, primary, device);
            using (var vault = await store.CreateAsync(enableDeviceUnlock: true))
                Assert.Equal("ok", vault.VerifyIntegrity());
            Directory.CreateDirectory(copy);
            foreach (string file in Directory.GetFiles(root))
                File.Copy(file, Path.Combine(copy, Path.GetFileName(file)));

            await store.DestroyAsync();
            Assert.Equal(VaultPresence.Absent, store.Presence);
            Assert.Empty(Directory.GetFiles(root, "*.vault"));
            Assert.False(File.Exists(Path.Combine(root, "vault.device")));

            // Restoring the folder copied before the lockout must not reopen the vault:
            // the hardware-bound key was destroyed with it.
            foreach (string file in Directory.GetFiles(copy))
                File.Copy(file, Path.Combine(root, Path.GetFileName(file)), overwrite: true);
            Assert.Equal(VaultPresence.Present, store.Presence);
            await Assert.ThrowsAnyAsync<CryptographicException>(() => store.OpenDeviceAsync());
            await Assert.ThrowsAnyAsync<CryptographicException>(() => new ProtectedVault(root, primary, device).OpenDeviceAsync());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
            if (Directory.Exists(copy)) Directory.Delete(copy, true);
        }

        string root2 = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string copy2 = root2 + "-copy";
        using var only = new Protector();
        try
        {
            var store = new ProtectedVault(root2, only);
            using (var vault = await store.CreateAsync())
                Assert.Equal("ok", vault.VerifyIntegrity());
            Directory.CreateDirectory(copy2);
            foreach (string file in Directory.GetFiles(root2))
                File.Copy(file, Path.Combine(copy2, Path.GetFileName(file)));
            await store.DestroyAsync();
            Assert.Equal(VaultPresence.Absent, store.Presence);
            foreach (string file in Directory.GetFiles(copy2))
                File.Copy(file, Path.Combine(root2, Path.GetFileName(file)), overwrite: true);
            await Assert.ThrowsAnyAsync<CryptographicException>(() => store.OpenAsync());
        }
        finally
        {
            if (Directory.Exists(root2)) Directory.Delete(root2, true);
            if (Directory.Exists(copy2)) Directory.Delete(copy2, true);
        }
    }

    [Fact]
    public async Task DestroyAttemptsEveryStepAndStillDestroysKeysWhenFilesAreGone()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var primary = new Protector();
        using var device = new Protector { Level = KeyProtectionKind.DeviceLocalKey, FailDestroy = true };
        try
        {
            var store = new ProtectedVault(root, primary, device);
            using (var vault = await store.CreateAsync(enableDeviceUnlock: true))
                Assert.Equal("ok", vault.VerifyIntegrity());
            await Assert.ThrowsAsync<IOException>(() => store.DestroyAsync());
            Assert.True(primary.Destroyed);
            Assert.Equal(VaultPresence.Absent, store.Presence);
            Assert.Empty(Directory.GetFiles(root, "*.vault"));
        }
        finally { if (Directory.Exists(root)) Directory.Delete(root, true); }

        string missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var only = new Protector();
        try
        {
            var store = new ProtectedVault(missing, only);
            using (var vault = await store.CreateAsync())
                Assert.Equal("ok", vault.VerifyIntegrity());
            Directory.Delete(missing, true);
            await store.DestroyAsync();
            Assert.True(only.Destroyed);
            Assert.Equal(VaultPresence.Absent, store.Presence);
        }
        finally { if (Directory.Exists(missing)) Directory.Delete(missing, true); }
    }

    [Fact]
    public void CurrentSchemaReopenRunsMaintenanceAndLegacyVaultIsMigrated()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".vault");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.EnsureConversation(new StoredConversation("chat", RandomNumberGenerator.GetBytes(32),
                    RandomNumberGenerator.GetBytes(32), false, false, false, 1));
                vault.SaveDraft("chat", "zero revision", 1);
                Assert.Equal("zero revision", vault.BuildWorkspaceSnapshot(false, false).Conversations.Single().Draft);
                vault.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "DROP TABLE local_profile; PRAGMA user_version = 5;";
                    cmd.ExecuteNonQuery();
                });
            }
            using (var vault = EncryptedVault.OpenExisting(path, key))
            {
                Assert.Equal(new LocalProfile(null, null), vault.ReadLocalProfile());
                vault.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE drafts SET revision=0;";
                    cmd.ExecuteNonQuery();
                });
            }
            using (var vault = EncryptedVault.OpenExisting(path, key))
            {
                Assert.Equal(0, vault.RunRead(conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*) FROM drafts WHERE revision=0;";
                    return Convert.ToInt32(cmd.ExecuteScalar());
                }));
                vault.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "DROP INDEX idx_events_chat_seq; PRAGMA user_version = 15;";
                    cmd.ExecuteNonQuery();
                });
            }
            using (var vault = EncryptedVault.OpenExisting(path, key))
            {
                Assert.Equal(EncryptedVault.CurrentSchemaVersion, vault.RunRead(conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "PRAGMA user_version;";
                    return Convert.ToInt32(cmd.ExecuteScalar());
                }));
                Assert.Equal("zero revision", vault.BuildWorkspaceSnapshot(false, false).Conversations.Single().Draft);
                Assert.True(vault.RunRead(conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = """
                        EXPLAIN QUERY PLAN SELECT MAX(logical_seq) FROM events WHERE chat_id='chat';
                        """;
                    using var rows = cmd.ExecuteReader();
                    while (rows.Read())
                        if (rows.GetString(3).Contains("idx_events_chat_seq", StringComparison.Ordinal)) return true;
                    return false;
                }));
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (File.Exists(path)) File.Delete(path);
            if (File.Exists(path + ".lock")) File.Delete(path + ".lock");
            if (File.Exists(path + "-journal")) File.Delete(path + "-journal");
        }
    }

    [Fact]
    public async Task SetSignedOutAndDestroyRemoveSignedOutArtifacts()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using var primary = new Protector();
        try
        {
            var store = new ProtectedVault(root, primary);
            using (var vault = await store.CreateAsync())
                Assert.Equal("ok", vault.VerifyIntegrity());

            store.SetSignedOut(true);
            Assert.True(store.IsSignedOut);
            Assert.True(File.Exists(Path.Combine(root, "signed.out")));

            await store.DestroyAsync();
            Assert.False(File.Exists(Path.Combine(root, "signed.out")));
            Assert.Equal(VaultPresence.Absent, store.Presence);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }}
