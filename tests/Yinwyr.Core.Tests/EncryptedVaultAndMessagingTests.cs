using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class EncryptedVaultAndMessagingTests
{
    private sealed class HostileInProcessRelay : IRelayTransport
    {
        private readonly ConcurrentDictionary<string, List<RelayEnvelope>> queues = new();
        private readonly ConcurrentDictionary<string, byte[]> capabilities = new();
        private long seqCounter;

        public bool LoseNextResponse { get; set; }
        public bool DropNextPut { get; set; }
        public bool LoseAck { get; set; }
        public bool DuplicateNextPull { get; set; }

        public void RegisterMailbox(byte[] deviceId, byte[] writeCapability) =>
            capabilities[Convert.ToHexString(deviceId)] = writeCapability.ToArray();

        public Task<RelayPutResult> PutInboxAsync(
            byte[] destinationDeviceId,
            byte[] writeCapability,
            byte[] deliveryId,
            byte[] ciphertext,
            byte[] digest,
            long expiresAtUnixSeconds,
            CancellationToken ct = default)
        {
            if (DropNextPut)
            {
                DropNextPut = false;
                return Task.FromResult(new RelayPutResult(false, false, true, 1));
            }

            string devKey = Convert.ToHexString(destinationDeviceId);
            if (!capabilities.TryGetValue(devKey, out byte[]? expectedCap) ||
                !expectedCap.AsSpan().SequenceEqual(writeCapability))
                return Task.FromResult(new RelayPutResult(false, false, false, null));

            var list = queues.GetOrAdd(devKey, _ => []);
            lock (list)
            {
                if (list.Any(e => e.DeliveryId.AsSpan().SequenceEqual(deliveryId)))
                    return Task.FromResult(new RelayPutResult(true, false, false, null)); // Idempotent

                long seq = Interlocked.Increment(ref seqCounter);
                list.Add(new RelayEnvelope(deliveryId.ToArray(), seq, ciphertext.ToArray(), digest.ToArray(), expiresAtUnixSeconds));
            }
            if (LoseNextResponse)
            {
                LoseNextResponse = false;
                throw new HttpRequestException("Response lost after acceptance.");
            }
            return Task.FromResult(new RelayPutResult(true, false, false, null));
        }

        public Task<IReadOnlyList<RelayEnvelope>> PullInboxAsync(byte[] deviceId, long afterSequence, int limit, CancellationToken ct = default)
        {
            string devKey = Convert.ToHexString(deviceId);
            if (!queues.TryGetValue(devKey, out var list))
                return Task.FromResult<IReadOnlyList<RelayEnvelope>>([]);

            lock (list)
            {
                var res = list.Where(e => e.Sequence > afterSequence).Take(limit).ToList();
                if (DuplicateNextPull && res.Count > 0)
                {
                    DuplicateNextPull = false;
                    res.Add(res[0]);
                }
                return Task.FromResult<IReadOnlyList<RelayEnvelope>>(res);
            }
        }

        public Task AckInboxAsync(byte[] deviceId, IReadOnlyList<byte[]> deliveryIds, CancellationToken ct = default)
        {
            if (LoseAck) { LoseAck = false; return Task.CompletedTask; }
            string devKey = Convert.ToHexString(deviceId);
            if (!queues.TryGetValue(devKey, out var list)) return Task.CompletedTask;
            lock (list)
            {
                list.RemoveAll(e => deliveryIds.Any(id => id.AsSpan().SequenceEqual(e.DeliveryId)));
            }
            return Task.CompletedTask;
        }
    }

    private static (StoredAccountState Account, ControlChainState Chain, byte[] AdminPriv) CreatePersona(string handle, string displayName)
    {
        var (recPriv, recPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (adminPriv, adminPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (mlsPriv, mlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (archPriv, archPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] svcPub = RandomNumberGenerator.GetBytes(65);
        svcPub[0] = 0x04;
        byte[] acctId = RandomNumberGenerator.GetBytes(32);
        byte[] devId = RandomNumberGenerator.GetBytes(16);

        var dev = new DeviceIdentityRecord(devId, "Desktop", svcPub, mlsPub, archPub, 1_700_000_000);
        byte[] genesis = ControlRecordCodec.SignGenesis(recPriv, recPub, acctId, adminPub, handle, dev, 1_700_000_000);
        var chain = ControlChainState.FromGenesis(genesis);

        var stored = new StoredAccountState(
            acctId, handle, displayName, devId, IsApprovingDevice: true,
            RandomNumberGenerator.GetBytes(32), svcPub, mlsPriv, mlsPub, archPriv, archPub,
            WrappedAdminPrivateSeed: null, chain.HeadDigest, 1, 0, 0, 1_700_000_000, false, false);
        CryptographicOperations.ZeroMemory(recPriv);
        return (stored, chain, adminPriv);
    }

    [Fact]
    public void EncryptedVault_FailsClosedOnWrongKey_EnforcesSingleWriter_And_ZeroPlaintextLeak()
    {
        string dir = Path.Combine(Path.GetTempPath(), "yinwyr-vault-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string dbPath = Path.Combine(dir, EncryptedVault.GenerateRandomVaultFileName());
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] wrongKey = RandomNumberGenerator.GetBytes(32);
        const string canary = "CANARY_SECRET_MESSAGE_9420";

        try
        {
            var (acct, chain, _) = CreatePersona("alice", "Alice");
            using (var vault = EncryptedVault.OpenOrCreate(dbPath, key))
            {
                vault.SaveInitialAccount(acct, [], chain);
                vault.SaveDraft("chat-1", canary, 1_700_000_000);
                Assert.Equal("ok", vault.VerifyIntegrity());

                // Second writer process/handle MUST be rejected
                Assert.Throws<InvalidOperationException>(() => EncryptedVault.OpenOrCreate(dbPath, key));
                Assert.True(vault.TryConsumeKeyPackageOnce(new byte[] { 1, 2, 3, 4 }, 10));
                Assert.False(vault.TryConsumeKeyPackageOnce(new byte[] { 1, 2, 3, 4 }, 11));
            }

            // Raw disk bytes must NOT have SQLite plaintext header or canary plaintext
            byte[] rawFile = File.ReadAllBytes(dbPath);
            Assert.False(rawFile.AsSpan(0, 16).SequenceEqual("SQLite format 3\0"u8));
            Assert.DoesNotContain(canary, System.Text.Encoding.UTF8.GetString(rawFile));

            // Wrong key must fail closed
            Assert.Throws<SqliteException>(() => EncryptedVault.OpenOrCreate(dbPath, wrongKey));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task LocalWorkspaceRejectsStaleWritesAndEditsAfterClose()
    {
        string dir = Directory.CreateTempSubdirectory("yinwyr-workspace-").FullName;
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(dir, "state.db"), key);
            vault.EnsureConversation(new StoredConversation("one", RandomNumberGenerator.GetBytes(32),
                RandomNumberGenerator.GetBytes(32), false, false, false, 1));
            var (session, snapshot) = DraftSession.Open(vault);
            var original = Assert.Single(snapshot.Conversations);
            Assert.True(vault.TryUpdateConversation(original, original with { IsPinned = true }));
            Assert.False(vault.TryUpdateConversation(original, original with { IsMuted = true }));
            vault.SaveDraft("one", "newer edit", 2);
            Assert.True(session.Queue("one", "stale edit"));
            Assert.False(await session.FlushAsync());
            await session.DisposeAsync();
            Assert.False(session.Queue("one", "late callback"));
            var current = Assert.Single(vault.BuildWorkspaceSnapshot(false, true).Conversations);
            Assert.Equal("newer edit", current.Draft);
            Assert.True(current.IsPinned);
            Assert.False(current.IsMuted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void NativeKeyBindingReadsExistingVaultAndRejectsAlteredFirstPage()
    {
        string dir = Directory.CreateTempSubdirectory("yinwyr-format-").FullName;
        string file = Path.Combine(dir, EncryptedVault.GenerateRandomVaultFileName());
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using (EncryptedVault.OpenOrCreate(file, key)) { }

            // The earlier build passed a SQLCipher raw-key literal to PRAGMA key.
            using (var old = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString()))
            {
                old.Open();
                using var cmd = old.CreateCommand();
                cmd.CommandText = $"PRAGMA cipher = 'sqlcipher'; PRAGMA legacy = 4; PRAGMA key = \"x'{Convert.ToHexString(key)}'\";";
                cmd.ExecuteNonQuery();
                cmd.CommandText = "INSERT INTO drafts VALUES ('legacy', 'prior draft', 123);";
                cmd.ExecuteNonQuery();
            }
            using (var reopened = EncryptedVault.OpenOrCreate(file, key))
            {
                string? draft = reopened.RunRead(connection =>
                {
                    using var cmd = connection.CreateCommand();
                    cmd.CommandText = "SELECT draft_text FROM drafts WHERE chat_id = 'legacy';";
                    return cmd.ExecuteScalar() as string;
                });
                Assert.Equal("prior draft", draft);
            }

            byte[] bytes = File.ReadAllBytes(file);
            bytes[512] ^= 1;
            File.WriteAllBytes(file, bytes);
            Assert.Throws<SqliteException>(() => EncryptedVault.OpenOrCreate(file, key));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task EndToEnd_TwoDeviceMessaging_OfflineCrashRetry_And_DuplicateRejection()
    {
        string dir = Path.Combine(Path.GetTempPath(), "yinwyr-e2e-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string alicePath = Path.Combine(dir, EncryptedVault.GenerateRandomVaultFileName());
        string bobPath = Path.Combine(dir, EncryptedVault.GenerateRandomVaultFileName());
        byte[] aliceKey = RandomNumberGenerator.GetBytes(32);
        byte[] bobKey = RandomNumberGenerator.GetBytes(32);

        try
        {
            var (aliceAcct, aliceChain, _) = CreatePersona("alice", "Alice");
            var (bobAcct, bobChain, _) = CreatePersona("bob", "Bob");

            var relay = new HostileInProcessRelay();
            byte[] aliceCap = RandomNumberGenerator.GetBytes(32);
            byte[] bobCap = RandomNumberGenerator.GetBytes(32);
            relay.RegisterMailbox(aliceAcct.OwnDeviceId, aliceCap);
            relay.RegisterMailbox(bobAcct.OwnDeviceId, bobCap);

            byte[] groupId = PairingCeremony.DeriveCanonicalDirectGroupId(aliceAcct.AccountId, bobAcct.AccountId);

            using (var aliceVault = EncryptedVault.OpenOrCreate(alicePath, aliceKey))
            using (var bobVault = EncryptedVault.OpenOrCreate(bobPath, bobKey))
            {
                aliceVault.SaveInitialAccount(aliceAcct, [], aliceChain);
                bobVault.SaveInitialAccount(bobAcct, [], bobChain);

                aliceVault.UpsertContact(new StoredContact(
                    bobAcct.AccountId, bobChain.RecoveryPublicKey, bobAcct.Handle, bobAcct.DisplayName,
                    FriendTrustState.Verified, bobCap, null, "FP-BOB", null, 1_700_000_000));
                bobVault.UpsertContact(new StoredContact(
                    aliceAcct.AccountId, aliceChain.RecoveryPublicKey, aliceAcct.Handle, aliceAcct.DisplayName,
                    FriendTrustState.Verified, aliceCap, null, "FP-ALICE", null, 1_700_000_000));

                using var bobKp = MlsGroupSession.CreateKeyPackage(
                    MlsCipherSuite.PqHybrid0x0020,
                    MlsCredential.Basic(bobAcct.OwnDeviceId),
                    bobAcct.MlsSigningPrivateSeed,
                    bobAcct.MlsSigningPublicKey,
                    1_700_000_000,
                    1_700_200_000);

                using var aliceGroup0 = MlsGroupSession.CreateNewGroup(
                    MlsCipherSuite.PqHybrid0x0020, groupId, MlsCredential.Basic(aliceAcct.OwnDeviceId),
                    aliceAcct.MlsSigningPrivateSeed, aliceAcct.MlsSigningPublicKey);
                using var commit = aliceGroup0.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: bobKp.KeyPackage)]);
                using var bobGroup = MlsGroupSession.JoinFromWelcome(commit.WelcomeBytes!, bobKp);

                aliceVault.SaveMlsGroupSession(commit.NextSession, 1_700_000_001);
                bobVault.SaveMlsGroupSession(bobGroup, 1_700_000_001);
            }

            // Reopen Alice, simulate offline/dropped relay put, crash/reopen, then retry identical bytes
            var aliceProof = IdentityAndFreshnessTests.SignedProof(aliceChain, 1_700_000_010);
            var bobProof = IdentityAndFreshnessTests.SignedProof(bobChain, 1_700_000_010);
            Assert.False(aliceProof.IsCurrentFor(bobChain, 1_700_000_010));
            relay.DropNextPut = true;

            byte[]? sealedFirst;
            byte[]? deliveryIdFirst;
            using (var aliceVault = EncryptedVault.OpenOrCreate(alicePath, aliceKey))
            {
                var engine = new MessagingEngine(aliceVault, relay);
                var cancelled = await engine.EnqueueAndSendTextAsync(
                    "chat-bob", groupId, bobAcct.AccountId, aliceChain, bobChain, aliceProof, bobProof,
                    "Never released", null, 1_700_000_010, queueOnly: true);
                Assert.Equal(MessageDeliveryState.Queued, cancelled.State);
                Assert.False(await engine.CancelQueuedAsync("other-chat", cancelled.EventId));
                Assert.True(await engine.CancelQueuedAsync("chat-bob", cancelled.EventId));
                Assert.Empty(aliceVault.GetPendingOutboxAttempts());
                var outcome = await engine.EnqueueAndSendTextAsync(
                    "chat-bob", groupId, bobAcct.AccountId, aliceChain, bobChain,
                    aliceProof, bobProof, "First message across crash boundary", null, 1_700_000_010);
                Assert.Equal(MessageDeliveryState.Queued, outcome.State);

                var pending = aliceVault.GetPendingOutboxAttempts();
                Assert.Single(pending);
                sealedFirst = pending[0].SealedBytes;
                deliveryIdFirst = pending[0].DeliveryId;
            }

            // Simulate process restart and retry: must reuse identical bytes & deliveryId without double-encrypting
            using (var aliceVault = EncryptedVault.OpenOrCreate(alicePath, aliceKey))
            {
                var pending = aliceVault.GetPendingOutboxAttempts();
                Assert.Single(pending);
                Assert.Equal(sealedFirst, pending[0].SealedBytes);
                Assert.Equal(deliveryIdFirst, pending[0].DeliveryId);

                var engine = new MessagingEngine(aliceVault, relay);
                Assert.Empty(aliceVault.GetPendingOutboxAttempts(aliceAcct.AccountId));
                Assert.Equal(0, await engine.RetryPendingOutboxAsync(aliceChain, bobChain, bobProof, aliceProof, 1_700_000_020));
                Assert.Equal(0, await engine.RetryPendingOutboxAsync(aliceChain, bobChain, aliceProof, bobProof, 1_700_000_041));
                Assert.Single(aliceVault.GetPendingOutboxAttempts(bobAcct.AccountId));
                relay.LoseNextResponse = true;
                Assert.Equal(1, await engine.RetryPendingOutboxAsync(aliceChain, bobChain, aliceProof, bobProof, 1_700_000_015));
                var uncertain = Assert.Single(aliceVault.GetPendingOutboxAttempts());
                Assert.Equal("Uncertain", uncertain.Status);
                Assert.False(await engine.CancelQueuedAsync("chat-bob", uncertain.EventId));
                Assert.Equal(sealedFirst, uncertain.SealedBytes);
                Assert.Equal(deliveryIdFirst, uncertain.DeliveryId);
                int retried = await engine.RetryPendingOutboxAsync(aliceChain, bobChain, aliceProof, bobProof, 1_700_000_020);
                Assert.Equal(1, retried);
                Assert.Empty(aliceVault.GetPendingOutboxAttempts());
            }

            // Bob pulls with hostile duplicate delivery in same batch -> commits exactly once
            relay.DuplicateNextPull = true;
            relay.LoseAck = true;
            using (var bobVault = EncryptedVault.OpenOrCreate(bobPath, bobKey))
            {
                var bobEngine = new MessagingEngine(bobVault, relay);
                int received = await bobEngine.ReceivePendingAsync("chat-alice", groupId, bobChain, aliceChain, bobProof, aliceProof, 0, 1_700_000_030);
                Assert.Equal(1, received);
                Assert.Single(bobVault.GetPendingOutboxAttempts());
                Assert.Equal(0, await bobEngine.ReceivePendingAsync("chat-alice", groupId, bobChain, aliceChain, bobProof, aliceProof, 0, 1_700_000_031));
                Assert.Empty(await relay.PullInboxAsync(bobAcct.OwnDeviceId, 0, 32));
                Assert.Equal(1, await bobEngine.RetryPendingOutboxAsync(bobChain, aliceChain, bobProof, aliceProof, 1_700_000_032));
                bobVault.SaveDraft("chat-alice", "Unsent reply", 1_700_000_031);
                Assert.Throws<InvalidOperationException>(() => bobVault.EnsureConversation(
                    new StoredConversation("chat-alice", bobAcct.AccountId, groupId, false, false, false, 1_700_000_032)));

                var snap = bobVault.BuildWorkspaceSnapshot(isOnline: true, hasMissingProof: false);
                Assert.Single(snap.Conversations);
                Assert.True(Assert.Single(snap.Friends).HasExistingChat);
                Assert.Equal(snap.Friends[0].Id, snap.Conversations[0].ContactId);
                Assert.Equal("Unsent reply", snap.Conversations[0].Draft);
                Assert.Single(snap.Conversations[0].Messages);
                Assert.Equal("First message across crash boundary", snap.Conversations[0].Messages[0].Body);
            }
            using (var alice = EncryptedVault.OpenOrCreate(alicePath, aliceKey))
            {
                var receiver = new MessagingEngine(alice, relay);
                Assert.Equal(1, await receiver.ReceivePendingAsync("chat-bob", groupId, aliceChain, bobChain, aliceProof, bobProof, 0, 1_700_000_033));
                Assert.Empty(alice.GetPendingOutboxAttempts());
                Assert.Equal(MessageDeliveryState.Delivered, alice.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages
                    .Single(m => m.Body == "First message across crash boundary").Delivery);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
