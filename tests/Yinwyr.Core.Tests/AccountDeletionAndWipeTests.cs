using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class AccountDeletionAndWipeTests
{
    private sealed class TestProtector(KeyProtectionKind kind = KeyProtectionKind.ExternalSecret) : IVaultKeyProtector, IDisposable
    {
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public PlatformQualificationReport ProbeQualification() => new(kind, false, false, "Test protector", true, true);
        public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            byte[] envelope = new byte[60];
            RandomNumberGenerator.Fill(envelope.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(envelope.AsSpan(0, 12), secretKey, envelope.AsSpan(12, 32), envelope.AsSpan(44, 16), purposeContext);
            return Task.FromResult(envelope);
        }
        public Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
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
        public Task DestroyAsync(CancellationToken ct = default)
        {
            CryptographicOperations.ZeroMemory(key);
            return Task.CompletedTask;
        }
        public void Dispose() => CryptographicOperations.ZeroMemory(key);
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, byte[], Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            return await handle(request, body);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EnrollmentPrivacySurvivesReopen(bool restricted)
    {
        var dir = Directory.CreateTempSubdirectory("yinwyr-enrollment-");
        string path = Path.Combine(dir.FullName, "vault.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.SetEnrollmentPrivacy(!restricted);
                vault.SetEnrollmentPrivacy(restricted);
            }
            using var reopened = EncryptedVault.OpenExisting(path, key);
            var state = reopened.ReadPrivacyPreferences();
            Assert.Equal(restricted, state.ProtectScreenContent);
            Assert.Equal(restricted, state.VerifyDownloads);
            Assert.Equal(!restricted, state.ShowTypingIndicators);
            Assert.False(state.ShowGroupTypingIndicators);
            Assert.True(state.CleanMediaMetadata);
            Assert.Equal(restricted ? OnlineStatusVisibility.Nobody : OnlineStatusVisibility.FriendsOnly, state.OnlineStatusVisibility);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LinkedDeviceStartsWithRestrictivePrivacy()
    {
        using var service = new ContactServiceFixture();
        await using var pc = await service.CreateAccountAsync("mira");
        await using var phone = await service.LinkDeviceAsync(pc);

        var state = phone.Vault.ReadPrivacyPreferences();
        Assert.True(state.ProtectScreenContent);
        Assert.True(state.VerifyDownloads);
        Assert.False(state.ShowTypingIndicators);
        Assert.False(state.ShowGroupTypingIndicators);
        Assert.Equal(OnlineStatusVisibility.Nobody, state.OnlineStatusVisibility);
    }

    [Fact]
    public async Task RecoveredDeviceStartsWithRestrictivePrivacy()
    {
        using var service = new ContactServiceFixture();
        await using var pc = await service.CreateAccountAsync("mira");
        await using var recovered = await service.RecoverAsync(pc);

        var state = recovered.Vault.ReadPrivacyPreferences();
        Assert.True(state.ProtectScreenContent);
        Assert.True(state.VerifyDownloads);
        Assert.False(state.ShowTypingIndicators);
        Assert.False(state.ShowGroupTypingIndicators);
        Assert.Equal(OnlineStatusVisibility.Nobody, state.OnlineStatusVisibility);
    }

    [Fact]
    public void LockScreenAccountNameDefaultsOffAndPersistsAcrossReopen()
    {
        var dir = Directory.CreateTempSubdirectory("yinwyr-lock-privacy-");
        string dbPath = Path.Combine(dir.FullName, "vault.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(dbPath, key))
            {
                var initial = vault.ReadPrivacyPreferences();
                Assert.False(initial.ShowAccountNameOnLockScreen);
                vault.SetShowAccountNameOnLockScreen(true);
                Assert.True(vault.ReadPrivacyPreferences().ShowAccountNameOnLockScreen);
                vault.SetShowAccountNameOnLockScreen(false);
                Assert.False(vault.ReadPrivacyPreferences().ShowAccountNameOnLockScreen);
                vault.SetShowAccountNameOnLockScreen(true);
            }
            using var reopened = EncryptedVault.OpenExisting(dbPath, key);
            Assert.True(reopened.ReadPrivacyPreferences().ShowAccountNameOnLockScreen);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ProtectedVaultDestroyWithEraseAllRemovesAllAppArtifactsAndSubdirectories()
    {
        string root = Path.Combine(Path.GetTempPath(), "yinwyr-wipe-" + Guid.NewGuid().ToString("N"));
        using var protector = new TestProtector(KeyProtectionKind.DeviceLocalKey);
        using var deviceProtector = new TestProtector(KeyProtectionKind.DeviceLocalKey);
        try
        {
            var store = new ProtectedVault(root, protector, deviceProtector);
            using (var vault = await store.CreateAsync(enableDeviceUnlock: true))
            {
                Assert.Equal("ok", vault.VerifyIntegrity());
            }
            store.SetSignedOut(true);
            File.WriteAllText(Path.Combine(root, "welcome.shown"), "1");
            string nested = Path.Combine(root, "cache_sub");
            Directory.CreateDirectory(nested);
            File.WriteAllText(Path.Combine(nested, "thumb.bin"), "secret");

            Assert.Equal(VaultPresence.Present, store.Presence);
            await store.DestroyAsync(eraseAllAppArtifacts: true);

            Assert.False(Directory.Exists(root));
            Assert.Equal(VaultPresence.Absent, store.Presence);
            Assert.True(deviceProtector.ProbeQualification().CanProtectDeviceLocalKeys);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WireClientRevokeOwnDeviceSignsExactTranscriptWithoutSessionToken()
    {
        byte[] accountId = RandomNumberGenerator.GetBytes(32);
        byte[] deviceId = RandomNumberGenerator.GetBytes(16);
        byte[] nonce = RandomNumberGenerator.GetBytes(32);
        string challengeId = Guid.NewGuid().ToString("D");
        long expires = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60;
        using var deviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[]? capturedSig = null;
        byte[]? capturedAcct = null;
        byte[]? capturedDev = null;
        string? capturedId = null;
        bool sawAuthStart = false, sawRevokeSelf = false;

        var handler = new DelegateHandler((req, body) =>
        {
            string path = req.RequestUri!.AbsolutePath;
            if (path == "/v1/auth/start")
            {
                sawAuthStart = true;
                Assert.Null(req.Headers.Authorization);
                var r = new CborCanonicalReader(body);
                Assert.Equal(2, r.ReadMapHeader());
                Assert.Equal(1, r.ReadInt32());
                Assert.Equal("revoke-self", r.ReadText(32));
                Assert.Equal(2, r.ReadInt32());
                Assert.Equal(accountId, r.ReadBytes(32).ToArray());
                r.EnsureConsumed();

                using var w = new CborCanonicalWriter();
                w.WriteMapHeader(3);
                w.WriteInt(1); w.WriteText(challengeId);
                w.WriteInt(2); w.WriteBytes(nonce);
                w.WriteInt(3); w.WriteInt(expires);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(w.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") } }
                });
            }
            if (path == "/v1/auth/revoke-self")
            {
                sawRevokeSelf = true;
                Assert.Null(req.Headers.Authorization);
                var r = new CborCanonicalReader(body);
                Assert.Equal(4, r.ReadMapHeader());
                Assert.Equal(1, r.ReadInt32()); capturedId = r.ReadText(40);
                Assert.Equal(2, r.ReadInt32()); capturedAcct = r.ReadBytes(32).ToArray();
                Assert.Equal(3, r.ReadInt32()); capturedDev = r.ReadBytes(16).ToArray();
                Assert.Equal(4, r.ReadInt32()); capturedSig = r.ReadBytes(64).ToArray();
                r.EnsureConsumed();

                using var w = new CborCanonicalWriter();
                w.WriteMapHeader(1);
                w.WriteInt(1); w.WriteBool(true);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(w.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") } }
                });
            }
            throw new InvalidOperationException("Unexpected path " + path);
        });

        using var client = new YinwyrWireClient(new Uri("https://yinwyr.example"), handler);
        var challenge = await client.BeginRevokeOwnDeviceChallengeAsync(accountId);
        Assert.True(await client.CompleteRevokeOwnDeviceAsync(challenge, accountId, deviceId, deviceKey));

        Assert.True(sawAuthStart && sawRevokeSelf);
        Assert.Equal(challengeId, capturedId);
        Assert.Equal(accountId, capturedAcct);
        Assert.Equal(deviceId, capturedDev);
        Assert.NotNull(capturedSig);

        using var verifyKey = ECDsa.Create();
        verifyKey.ImportParameters(deviceKey.ExportParameters(false));
        using var transcript = new CborCanonicalWriter();
        transcript.WriteArrayHeader(5);
        transcript.WriteText("yinwyr-revoke-self-v1");
        transcript.WriteBytes(nonce);
        transcript.WriteBytes(accountId);
        transcript.WriteBytes(deviceId);
        transcript.WriteText(challengeId);
        Assert.True(verifyKey.VerifyData(transcript.ToArray(), capturedSig, HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
    }

    [Theory]
    [InlineData(false, true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task RetirementRequiresAnAcknowledgementOrTheWitnessedRecord(bool loseReply, bool acceptedByService,
        bool witnessAvailableAfterSubmit)
    {
        var dir = Directory.CreateTempSubdirectory("yinwyr-retire-core-");
        string dbPath = Path.Combine(dir.FullName, "vault.db");
        byte[] vaultKey = RandomNumberGenerator.GetBytes(32);
        using var protector = new TestProtector(KeyProtectionKind.ExternalSecret);
        byte[] accountId = RandomNumberGenerator.GetBytes(32);
        byte[] deviceId = RandomNumberGenerator.GetBytes(16);
        byte[] capability = RandomNumberGenerator.GetBytes(32);
        byte[] recoveryPriv, recoveryPub, adminPriv, adminPub, mlsPriv, mlsPub, archPriv, archPub;
        (recoveryPriv, recoveryPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        (adminPriv, adminPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        (mlsPriv, mlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        (archPriv, archPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        using var service = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] servicePriv = service.ExportPkcs8PrivateKey();
        byte[] servicePub = service.ExportSubjectPublicKeyInfo();

        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var devRec = new DeviceIdentityRecord(deviceId, "Primary", servicePub, mlsPub, archPub, now);
            byte[] genesis = ControlRecordCodec.SignGenesis(recoveryPriv, recoveryPub, accountId, adminPub, "retire_test", devRec, now);
            var chain = ControlChainState.FromGenesis(genesis);
            byte[] adminContext = [.. "yinwyr-admin-v1"u8, .. accountId, .. deviceId];
            byte[] wrappedAdmin = await protector.WrapAsync(adminPriv, adminContext, CancellationToken.None);
            byte[] pwdSalt = RandomNumberGenerator.GetBytes(AccountPassword.SaltLength);
            string password = "correct horse battery staple 2026!";

            using var vault = EncryptedVault.OpenOrCreate(dbPath, vaultKey);
            var account = new StoredAccountState(accountId, "retire_test", "Retire Test", deviceId, true,
                servicePriv, servicePub, mlsPriv, mlsPub, archPriv, archPub, wrappedAdmin,
                chain.HeadDigest, 1, 0, 0, 0, false, false);
            vault.SavePendingEnrollment(account, genesis,
                new StoredEnrollment("https://yinwyr.example", pwdSalt, AccountPassword.KdfIterations, capability, false, true));
            Assert.True(vault.ConfirmEnrollment(accountId, chain.HeadDigest));

            byte[]? submittedCose = null;
            int submissions = 0;
            byte[]? AcceptedRecord() => acceptedByService ? submittedCose : null;
            var handler = new DelegateHandler((req, body) =>
            {
                string path = req.RequestUri!.AbsolutePath;
                if (path == "/v1/auth/start")
                {
                    var r = new CborCanonicalReader(body);
                    int n = r.ReadMapHeader();
                    string ceremony = "";
                    for (int i = 0; i < n; i++)
                    {
                        int k = r.ReadInt32();
                        if (k == 1) ceremony = r.ReadText(32);
                        else if (k == 2) _ = r.ReadBytes(32);
                    }
                    r.EnsureConsumed();
                    using var w = new CborCanonicalWriter();
                    w.WriteMapHeader(3);
                    w.WriteInt(1); w.WriteText(Guid.NewGuid().ToString("D"));
                    w.WriteInt(2); w.WriteBytes(RandomNumberGenerator.GetBytes(32));
                    w.WriteInt(3); w.WriteInt(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 60);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(w.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") } }
                    });
                }
                if (path == "/v1/auth/finish" || path == "/v1/auth/device")
                {
                    using var w = new CborCanonicalWriter();
                    w.WriteMapHeader(3);
                    w.WriteInt(1); w.WriteText(Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant());
                    w.WriteInt(2); w.WriteText("linked");
                    w.WriteInt(3); w.WriteInt(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(w.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") } }
                    });
                }
                if (path == "/v1/control")
                {
                    submissions++;
                    var r = new CborCanonicalReader(body);
                    Assert.Equal(3, r.ReadMapHeader());
                    Assert.Equal(1, r.ReadInt32()); Assert.Equal(accountId, r.ReadBytes(32).ToArray());
                    Assert.Equal(2, r.ReadInt32()); Assert.Equal(chain.HeadDigest, r.ReadBytes(48).ToArray());
                    Assert.Equal(3, r.ReadInt32()); submittedCose = r.ReadBytes(YinwyrWireClient.MaxControlBytes).ToArray();
                    r.EnsureConsumed();
                    if (loseReply) throw new HttpRequestException("The control reply was lost.");

                    using var w = new CborCanonicalWriter();
                    w.WriteMapHeader(1);
                    w.WriteInt(1); w.WriteBytes(SHA384.HashData(submittedCose));
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(w.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") } }
                    });
                }
                if (path == "/v1/lookup")
                {
                    byte[]? accepted = AcceptedRecord();
                    int count = accepted is null ? 1 : 2;
                    using var w = new CborCanonicalWriter();
                    w.WriteMapHeader(3);
                    w.WriteInt(1); w.WriteArrayHeader(count); w.WriteBytes(genesis);
                    if (accepted is not null) w.WriteBytes(accepted);
                    w.WriteInt(2); w.WriteInt(count);
                    w.WriteInt(3); w.WriteInt(0);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(w.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") } }
                    });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new ByteArrayContent("{}"u8.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } }
                });
            });

            using var wire = new YinwyrWireClient(new Uri("https://yinwyr.example"), handler);
            var (witnessPriv, dummyWitnessPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            using var witness = new HttpFreshnessWitness(new Uri("https://witness.example"), dummyWitnessPub, null,
                new DelegateHandler((_, body) =>
                {
                    if (submittedCose is not null && !witnessAvailableAfterSubmit)
                        throw new HttpRequestException("Witness unavailable after submission.");
                    var r = new CborCanonicalReader(body);
                    Assert.Equal(3, r.ReadMapHeader());
                    Assert.Equal(1, r.ReadInt32()); byte[] reqAid = r.ReadBytes(32).ToArray();
                    Assert.Equal(2, r.ReadInt32()); r.ReadBytes(48);
                    Assert.Equal(3, r.ReadInt32()); byte[] reqNonce = r.ReadBytes(16).ToArray();
                    r.EnsureConsumed();

                    long wNow = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    var current = AcceptedRecord() is { } accepted ? ControlChainState.ReplayLog([genesis, accepted]) : chain;
                    var commit = new WitnessHeadCommitment(reqAid, current.RecoveryGeneration, current.Sequence,
                        current.HeadDigest, current.DeletionFloor, null, reqNonce, wNow, []);
                    byte[] sig = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, witnessPriv,
                        FreshnessEvaluator.EncodeWitnessCommitmentBody(commit));
                    using var w = new CborCanonicalWriter();
                    w.WriteCanonicalMap([
                        (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(reqAid)),
                        (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeUInt(current.RecoveryGeneration)),
                        (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeUInt(current.Sequence)),
                        (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeBytes(current.HeadDigest)),
                        (CborCanonicalWriter.EncodeInt(5), CborCanonicalWriter.EncodeUInt(current.DeletionFloor)),
                        (CborCanonicalWriter.EncodeInt(6), CborCanonicalWriter.EncodeBytes([])),
                        (CborCanonicalWriter.EncodeInt(7), CborCanonicalWriter.EncodeBytes(reqNonce)),
                        (CborCanonicalWriter.EncodeInt(8), CborCanonicalWriter.EncodeInt(wNow)),
                        (CborCanonicalWriter.EncodeInt(9), CborCanonicalWriter.EncodeBytes(sig)),
                    ]);
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(w.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") } }
                    });
                }));
            await using var lifecycle = new AccountLifecycle(vault, wire, "https://yinwyr.example", witness);

            var eligibility = await lifecycle.GetAccountDeletionEligibilityAsync();
            Assert.True(eligibility.CanDelete);
            Assert.True(eligibility.IsApprovingDevice);
            Assert.True(eligibility.RequiresSignIn);

            // Without password while signed out, fails closed with SessionExpiredException.
            await Assert.ThrowsAsync<SessionExpiredException>(() => lifecycle.RetireAccountAsync(protector));

            bool confirmed = !loseReply || acceptedByService && witnessAvailableAfterSubmit;
            if (confirmed) Assert.True(await lifecycle.RetireAccountAsync(protector, password));
            else await Assert.ThrowsAsync<HttpRequestException>(() => lifecycle.RetireAccountAsync(protector, password));
            Assert.Equal(1, submissions);
            Assert.NotNull(submittedCose);
            Assert.True(ControlRecordCodec.TryVerifyWithSigner(submittedCose!, accountId, adminPub, out var decoded));
            Assert.Equal(ControlRecordType.RetireAccount, decoded.Operation);
            Assert.Null(decoded.TargetDevice);
            Assert.Null(decoded.RevokedDeviceId);
            Assert.Null(decoded.NewAdminPublicKey);
            Assert.Null(decoded.SyncEnabled);
            var replay = ControlChainState.ReplayLog([genesis, submittedCose!]);
            Assert.True(replay.IsRetired);
            Assert.Empty(replay.ActiveDevices);
            if (confirmed) Assert.Equal(0, lifecycle.SessionExpiresAtUnixSeconds);
            else Assert.False(vault.LoadAccountState()!.IsRetired);
        }
        finally
        {
            foreach (byte[] b in new[] { vaultKey, recoveryPriv, adminPriv, mlsPriv, archPriv, servicePriv, capability })
                CryptographicOperations.ZeroMemory(b);
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task LinkedDeviceCannotRetireAccountAndTryRevokeHandlesOfflineGracefully()
    {
        var dir = Directory.CreateTempSubdirectory("yinwyr-linked-nodelete-");
        string dbPath = Path.Combine(dir.FullName, "vault.db");
        byte[] vaultKey = RandomNumberGenerator.GetBytes(32);
        using var protector = new TestProtector(KeyProtectionKind.DeviceLocalKey);
        byte[] accountId = RandomNumberGenerator.GetBytes(32);
        byte[] deviceId = RandomNumberGenerator.GetBytes(16);
        byte[] capability = RandomNumberGenerator.GetBytes(32);
        byte[] mlsPriv, mlsPub, archPriv, archPub;
        (mlsPriv, mlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        (archPriv, archPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        using var service = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] servicePriv = service.ExportPkcs8PrivateKey();
        byte[] servicePub = service.ExportSubjectPublicKeyInfo();

        try
        {
            byte[] pwdSalt = RandomNumberGenerator.GetBytes(AccountPassword.SaltLength);
            using var vault = EncryptedVault.OpenOrCreate(dbPath, vaultKey);
            byte[] genesis = CreateDummyGenesis(accountId, deviceId, servicePub, mlsPub, archPub);
            var chain = ControlChainState.FromGenesis(genesis);
            var account = new StoredAccountState(accountId, "linked_only", "Linked Only", deviceId, false,
                servicePriv, servicePub, mlsPriv, mlsPub, archPriv, archPub, null,
                chain.HeadDigest, 1, 0, 0, 0, false, false);
            vault.SaveInitialAccount(account, [genesis], chain);
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO account_enrollment(id, service_origin, credential_id, password_salt, password_iterations, inbox_write_capability, is_confirmed, stay_signed_in) VALUES(1, $o, X'', $s, $i, $c, 1, 0);";
                cmd.Parameters.AddWithValue("$o", "https://yinwyr.example");
                cmd.Parameters.AddWithValue("$s", pwdSalt);
                cmd.Parameters.AddWithValue("$i", AccountPassword.KdfIterations);
                cmd.Parameters.AddWithValue("$c", capability);
                cmd.ExecuteNonQuery();
            });

            var offlineHandler = new DelegateHandler((_, _) => throw new HttpRequestException("Offline"));
            using var wire = new YinwyrWireClient(new Uri("https://yinwyr.example"), offlineHandler);
            await using var lifecycle = new AccountLifecycle(vault, wire, "https://yinwyr.example");

            var eligibility = await lifecycle.GetAccountDeletionEligibilityAsync();
            Assert.False(eligibility.CanDelete);
            Assert.False(eligibility.IsApprovingDevice);
            Assert.NotNull(eligibility.BlockedReason);
            await Assert.ThrowsAsync<InvalidOperationException>(() => lifecycle.RetireAccountAsync(protector));

            // Offline bounded self-revocation returns false cleanly without throwing.
            bool revoked = await AccountLifecycle.TryRevokeOwnDeviceAccessAsync(
                new Uri("https://yinwyr.example"), accountId, deviceId, servicePriv,
                TimeSpan.FromSeconds(1), offlineHandler);
            Assert.False(revoked);
        }
        finally
        {
            foreach (byte[] b in new[] { vaultKey, mlsPriv, archPriv, servicePriv, capability })
                CryptographicOperations.ZeroMemory(b);
            dir.Delete(recursive: true);
        }
    }

    private static byte[] CreateDummyGenesis(byte[] accountId, byte[] deviceId, byte[] servicePub, byte[] mlsPub, byte[] archPub)
    {
        var (recPriv, recPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (_, admPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var dev = new DeviceIdentityRecord(deviceId, "Dev", servicePub, mlsPub, archPub, now);
        return ControlRecordCodec.SignGenesis(recPriv, recPub, accountId, admPub, "linked_only", dev, now);
    }
}
