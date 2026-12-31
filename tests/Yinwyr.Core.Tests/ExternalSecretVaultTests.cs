using System.Security.Cryptography;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class ExternalSecretVaultTests
{
    [Fact]
    public async Task EnrollmentRequiresIndependentConfirmationOfGeneratedSecret()
    {
        byte[]? entered = null;
        byte[] secret = await ExternalSecretVaultKeyProtector.GenerateConfirmedUnlockSecretAsync((generated, _) =>
        {
            entered = generated.ToArray();
            return Task.FromResult(entered);
        }, default);
        Assert.Equal(32, secret.Length);
        Assert.All(entered!, b => Assert.Equal(0, b));
        CryptographicOperations.ZeroMemory(secret);

        byte[]? wrong = null;
        await Assert.ThrowsAnyAsync<CryptographicException>(() =>
            ExternalSecretVaultKeyProtector.GenerateConfirmedUnlockSecretAsync((generated, _) =>
            {
                wrong = generated.ToArray();
                wrong[0] ^= 1;
                return Task.FromResult(wrong);
            }, default));
        Assert.All(wrong!, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task ReadsIndependentHkdfAndAesGcmVector()
    {
        // Generated independently with Python cryptography, using public test bytes.
        byte[] external = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        byte[] context = [.. "yinwyr-vault-v1"u8, .. Enumerable.Range(0, 16).Select(i => (byte)i)];
        byte[] envelope = Convert.FromHexString(
            "5956453101202122232425262728292A2B2C2D2E2F303132333435363738393A3B3C3D3E3F404142434445464748494A4B" +
            "2F3903AF71B16A7CD9A951D841C512EB4A1375755272D7139025DE5B7985FA77EAB604111649E157ABE86115A4AD5D28");
        var protector = new ExternalSecretVaultKeyProtector(_ => Task.FromResult(external));
        Assert.Equal(Enumerable.Range(96, 32).Select(i => (byte)i).ToArray(),
            await protector.UnwrapAsync(envelope, context, default));
        Assert.All(external, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task RejectsWrongSecretPurposeAndEveryModifiedEnvelopeByte()
    {
        byte[] external = [];
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] context = "vault"u8.ToArray();
        var issued = new List<byte[]>();
        var protector = new ExternalSecretVaultKeyProtector(_ =>
        {
            byte[] copy = external.ToArray();
            issued.Add(copy);
            return Task.FromResult(copy);
        }, confirmNewSecret: (generated, _) =>
        {
            external = generated.ToArray();
            return Task.FromResult(generated.ToArray());
        });
        byte[] envelope = await protector.WrapAsync(key, context, default);
        Assert.Equal(key, await protector.UnwrapAsync(envelope, context, default));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => protector.UnwrapAsync(envelope, "admin"u8.ToArray(), default));
        for (int i = 0; i < envelope.Length; i++)
        {
            byte[] altered = envelope.ToArray();
            altered[i] ^= 1;
            await Assert.ThrowsAnyAsync<CryptographicException>(() => protector.UnwrapAsync(altered, context, default));
        }
        var wrong = new ExternalSecretVaultKeyProtector(_ => Task.FromResult(RandomNumberGenerator.GetBytes(32)));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => wrong.UnwrapAsync(envelope, context, default));
        var shortSecret = new ExternalSecretVaultKeyProtector(_ => Task.FromResult(new byte[6]));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => shortSecret.UnwrapAsync(envelope, context, default));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => wrong.WrapAsync(key, context, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            protector.UnwrapAsync(envelope, context, new CancellationToken(true)));
        Assert.All(issued, bytes => Assert.All(bytes, b => Assert.Equal(0, b)));
    }

    [Fact]
    public async Task DualControlRequiresBothFactorsAndRejectsModeDowngrade()
    {
        byte[] external = [];
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] context = "admin"u8.ToArray();
        using var hardware = new HardwareFixture();
        var dual = new ExternalSecretVaultKeyProtector(_ => Task.FromResult(external.ToArray()), hardware,
            (generated, _) =>
            {
                external = generated.ToArray();
                return Task.FromResult(generated.ToArray());
            });
        byte[] envelope = await dual.WrapAsync(key, context, default);
        Assert.Equal(key, await dual.UnwrapAsync(envelope, context, default));
        Assert.Equal(1, hardware.UnwrapCalls);

        var wrongExternal = new ExternalSecretVaultKeyProtector(_ => Task.FromResult(RandomNumberGenerator.GetBytes(32)), hardware);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => wrongExternal.UnwrapAsync(envelope, context, default));
        Assert.Equal(1, hardware.UnwrapCalls);

        hardware.Authorized = false;
        await Assert.ThrowsAnyAsync<CryptographicException>(() => dual.UnwrapAsync(envelope, context, default));
        Assert.Equal(2, hardware.UnwrapCalls);

        var single = new ExternalSecretVaultKeyProtector(_ => Task.FromResult(external.ToArray()),
            confirmNewSecret: (generated, _) => Task.FromResult(generated.ToArray()));
        await Assert.ThrowsAnyAsync<CryptographicException>(() => single.UnwrapAsync(envelope, context, default));
        byte[] singleEnvelope = await single.WrapAsync(key, context, default);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => dual.UnwrapAsync(singleEnvelope, context, default));
        Assert.Equal(2, hardware.UnwrapCalls);
        Assert.False(dual.ProbeQualification().CanProtectKeys);
    }

    [Fact]
    public async Task CandidateStaysBlockedAndActualEnvelopeReopensEncryptedDatabaseInTest()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        byte[] external = [];
        var candidate = new ExternalSecretVaultKeyProtector(_ => Task.FromResult(external.ToArray()),
            confirmNewSecret: (generated, _) =>
            {
                external = generated.ToArray();
                return Task.FromResult(generated.ToArray());
            });
        try
        {
            await Assert.ThrowsAnyAsync<CryptographicException>(() => new ProtectedVault(root, candidate).CreateAsync());
            Assert.False(Directory.Exists(root));
            // The qualification override exists only inside this test. The envelope is real.
            var qualifiedFixture = new TestQualification(candidate);
            using (var vault = await new ProtectedVault(root, qualifiedFixture).CreateAsync())
                vault.SaveDraft("probe", "encrypted draft", 1);
            using (var vault = await new ProtectedVault(root, new TestQualification(
                new ExternalSecretVaultKeyProtector(_ => Task.FromResult(external.ToArray())))).OpenAsync())
                Assert.Equal("ok", vault.VerifyIntegrity());
            var wrong = new TestQualification(new ExternalSecretVaultKeyProtector(_ => Task.FromResult(RandomNumberGenerator.GetBytes(32))));
            await Assert.ThrowsAnyAsync<CryptographicException>(() => new ProtectedVault(root, wrong).OpenAsync());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(external);
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task PassphraseProtectorRoundTripsAndRejectsTampering()
    {
        string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        var fast = new Yinwyr.Core.Identity.Argon2idSettings(16_384, 1, 1);
        var protector = new PassphraseVaultKeyProtector(
            _ => Task.FromResult("correct horse battery staple"),
            _ => Task.FromResult("correct horse battery staple"),
            settings: fast);
        Assert.True(protector.ProbeQualification().CanProtectKeys);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] context = "yinwyr-vault-v1"u8.ToArray();
        try
        {
            byte[] envelope = await protector.WrapAsync(key, context, default);
            Assert.Equal("YVP2"u8.ToArray(), envelope[..4]);
            Assert.Equal(key, await protector.UnwrapAsync(envelope, context, default));
            await Assert.ThrowsAnyAsync<CryptographicException>(() => protector.UnwrapAsync(envelope, "yinwyr-admin-v1"u8.ToArray(), default));

            byte[] tampered = envelope.ToArray();
            tampered[^1] ^= 1;
            await Assert.ThrowsAnyAsync<CryptographicException>(() => protector.UnwrapAsync(tampered, context, default));

            var wrong = new PassphraseVaultKeyProtector(_ => Task.FromResult("wrong horse battery staple"), settings: fast);
            await Assert.ThrowsAnyAsync<CryptographicException>(() => wrong.UnwrapAsync(envelope, context, default));

            var tooShort = new PassphraseVaultKeyProtector(_ => Task.FromResult("short"), _ => Task.FromResult("short"), settings: fast);
            await Assert.ThrowsAnyAsync<CryptographicException>(() => tooShort.WrapAsync(key, context, default));

            var store = new ProtectedVault(root, protector);
            using (var vault = await store.CreateWithRequiredUnlockKeyAsync())
            {
                Assert.Equal(AppLockMode.RequireUnlockKey, vault.ReadPrivacyPreferences().LockMode);
                vault.SaveDraft("note", "high risk", 1);
            }
            Assert.True(store.HasExternalUnlock);
            Assert.False(store.HasDeviceUnlock);
            using (var reopened = await store.OpenAsync())
                Assert.Equal("ok", reopened.VerifyIntegrity());
            await Assert.ThrowsAnyAsync<CryptographicException>(() => new ProtectedVault(root, wrong).OpenAsync());
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task Argon2idWithHardwareAntiClusterBlocksCopiedVaultAndDestroysKey()
    {
        using var hardware = new HardwareFixture();
        var fast = new Yinwyr.Core.Identity.Argon2idSettings(16_384, 1, 1);
        var protector = new PassphraseVaultKeyProtector(
            _ => Task.FromResult("correct horse battery staple"),
            _ => Task.FromResult("correct horse battery staple"),
            hardwareProtector: hardware,
            settings: fast);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] context = "yinwyr-vault-v1"u8.ToArray();
        byte[] envelope = await protector.WrapAsync(key, context, default);
        Assert.Equal(key, await protector.UnwrapAsync(envelope, context, default));
        Assert.Equal(1, hardware.UnwrapCalls);

        // Wrong password stops before touching hardware.
        var wrong = new PassphraseVaultKeyProtector(
            _ => Task.FromResult("wrong horse battery staple"),
            hardwareProtector: hardware,
            settings: fast);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => wrong.UnwrapAsync(envelope, context, default));
        Assert.Equal(1, hardware.UnwrapCalls);

        // Copied file without the hardware key fails closed even with the right password.
        var noHardware = new PassphraseVaultKeyProtector(_ => Task.FromResult("correct horse battery staple"), settings: fast);
        await Assert.ThrowsAnyAsync<CryptographicException>(() => noHardware.UnwrapAsync(envelope, context, default));

        // Different hardware chip fails closed.
        using var otherHardware = new HardwareFixture();
        var otherDevice = new PassphraseVaultKeyProtector(
            _ => Task.FromResult("correct horse battery staple"),
            hardwareProtector: otherHardware,
            settings: fast);
        var missingKeyEx = await Assert.ThrowsAsync<CryptographicException>(() => otherDevice.UnwrapAsync(envelope, context, default));
        Assert.Contains("device key that protected this vault", missingKeyEx.Message);

        // Tampered Argon2id parameters must be refused before running derivation.
        byte[] tampered = envelope.ToArray();
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(tampered.AsSpan(6, 4), 524_288);
        tampered[10] = 20;
        tampered[11] = 8;
        int prompts = 0;
        var checkedProtector = new PassphraseVaultKeyProtector(
            _ => { prompts++; return Task.FromResult("correct horse battery staple"); },
            hardwareProtector: hardware,
            settings: fast);
        var tamperedEx = await Assert.ThrowsAsync<CryptographicException>(() => checkedProtector.UnwrapAsync(tampered, context, default));
        Assert.Contains("key settings were modified", tamperedEx.Message);
        Assert.Equal(0, prompts);
    }

    [Fact]
    public void PasswordStrengthAndDomainSeparationBehaveCleanly()
    {
        Assert.Equal(Yinwyr.Core.Identity.PasswordStrength.Weak, Yinwyr.Core.Identity.AccountPassword.EstimateStrength("12345678"));
        Assert.Equal(Yinwyr.Core.Identity.PasswordStrength.Good, Yinwyr.Core.Identity.AccountPassword.EstimateStrength("bluesky1234"));
        Assert.Equal(Yinwyr.Core.Identity.PasswordStrength.Strong, Yinwyr.Core.Identity.AccountPassword.EstimateStrength("correct horse battery staple"));

        var fast = new Yinwyr.Core.Identity.Argon2idSettings(16_384, 1, 1);
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] authKey = new byte[32];
        byte[] vaultKey = new byte[32];
        Yinwyr.Core.Identity.AccountPassword.DeriveArgon2id("correct horse battery staple", salt, "yinwyr-auth-v2"u8, fast, authKey);
        Yinwyr.Core.Identity.AccountPassword.DeriveArgon2id("correct horse battery staple", salt, "yinwyr-vault-v2"u8, fast, vaultKey);
        Assert.NotEqual(authKey, vaultKey);
    }

    private sealed class TestQualification(IVaultKeyProtector inner) : IVaultKeyProtector
    {
        public PlatformQualificationReport ProbeQualification() =>
            new(KeyProtectionKind.ExternalSecret, false, false, "Test-only qualification", true);
        public Task<byte[]> WrapAsync(byte[] secret, byte[] context, CancellationToken ct) => inner.WrapAsync(secret, context, ct);
        public Task<byte[]> UnwrapAsync(byte[] blob, byte[] context, CancellationToken ct) => inner.UnwrapAsync(blob, context, ct);
    }

    private sealed class HardwareFixture : IVaultKeyProtector, IDisposable
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public bool Authorized { get; set; } = true;
        public int UnwrapCalls { get; private set; }
        public PlatformQualificationReport ProbeQualification() =>
            new(KeyProtectionKind.SoftwareTestOnly, false, false, "Software fixture");
        public Task<byte[]> WrapAsync(byte[] secret, byte[] context, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!Authorized) throw new CryptographicException("Denied");
            byte[] envelope = new byte[60];
            RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(envelope.AsSpan(0, 12), secret, envelope.AsSpan(12, 32), envelope.AsSpan(44), context);
            return Task.FromResult(envelope);
        }
        public Task<byte[]> UnwrapAsync(byte[] blob, byte[] context, CancellationToken ct)
        {
            UnwrapCalls++;
            ct.ThrowIfCancellationRequested();
            if (!Authorized) throw new CryptographicException("Denied");
            byte[] opened = new byte[32];
            try
            {
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(blob.AsSpan(0, 12), blob.AsSpan(12, 32), blob.AsSpan(44), opened, context);
                return Task.FromResult(opened);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(opened);
                throw;
            }
        }
        public void Dispose() => CryptographicOperations.ZeroMemory(key);
    }
}
