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
    [Fact]
    public async Task GroupTypingUsesVerifiedDirectChannelAndCurrentOptedInRoster()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-group-typing-");
        byte[] aliceKey = RandomNumberGenerator.GetBytes(32), bobKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var av = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "alice.vault"), aliceKey);
            using var bv = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "bob.vault"), bobKey);
            var (alice, aliceChain, _, aliceGenesis) = CreatePersona("alice", "Alice");
            var (bob, bobChain, _, bobGenesis) = CreatePersona("bob", "Bob");
            byte[] bobCap = RandomNumberGenerator.GetBytes(32);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var relay = new HostileInProcessRelay();
            relay.RegisterMailbox(bob.OwnDeviceId, bobCap);
            av.SaveInitialAccount(alice, [], aliceChain);
            bv.SaveInitialAccount(bob, [], bobChain);
            av.UpsertContact(new StoredContact(bob.AccountId, bobChain.RecoveryPublicKey, bob.Handle,
                bob.DisplayName, FriendTrustState.Verified, bobCap, null, "Bob", null, now));
            bv.UpsertContact(new StoredContact(alice.AccountId, aliceChain.RecoveryPublicKey, alice.Handle,
                alice.DisplayName, FriendTrustState.Verified, null, null, "Alice", null, now));
            InstallGrant(av, alice, aliceChain, bob, bobChain, bobCap, now);
            PinPeer(av, bobChain, now, bobGenesis);
            PinPeer(bv, aliceChain, now, aliceGenesis);

            byte[] directId = PairingCeremony.DeriveCanonicalDirectGroupId(alice.AccountId, bob.AccountId);
            using var package = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                MlsCredential.Basic(bob.OwnDeviceId), bob.MlsSigningPrivateSeed, bob.MlsSigningPublicKey,
                (ulong)(now - 60), (ulong)(now + 3600));
            using var initial = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, directId,
                MlsCredential.Basic(alice.OwnDeviceId), alice.MlsSigningPrivateSeed, alice.MlsSigningPublicKey);
            using var commit = initial.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: package.KeyPackage)]);
            using var joined = MlsGroupSession.JoinFromWelcome(commit.WelcomeBytes!, package);
            av.SaveMlsGroupSession(commit.NextSession, now);
            bv.SaveMlsGroupSession(joined, now);

            byte[] appGroup = RandomNumberGenerator.GetBytes(32);
            string chat = av.CreateLocalGroup("Trip", [bob.AccountId], now, appGroup);
            bv.CreateLocalGroup("Trip", [alice.AccountId], now, appGroup);
            var sender = new MessagingEngine(av, relay);
            var indicator = new List<(string Chat, string Sender, long Expiry)>();
            var receiver = new MessagingEngine(bv, relay)
            {
                OnGroupTypingReceived = (id, author, expiry) => indicator.Add((id, author, expiry))
            };
            byte[] scope = GroupTypingSignal.Encode(appGroup, 1);

            Task<bool> SendAsync(ApplicationEventKind kind = ApplicationEventKind.GroupTypingIndicator, byte[]? payload = null)
            {
                now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                return sender.SendEphemeralEventAsync(directId, bob.AccountId, aliceChain, bobChain,
                    IdentityAndFreshnessTests.SignedProof(aliceChain, now), IdentityAndFreshnessTests.SignedProof(bobChain, now),
                    kind, payload ?? scope, now);
            }

            Task<int> ReceiveAsync() => receiver.ReceivePendingAsync("chat-alice", directId, bobChain, aliceChain,
                IdentityAndFreshnessTests.SignedProof(bobChain, now), IdentityAndFreshnessTests.SignedProof(aliceChain, now), 0, now);

            Assert.False(av.ReadPrivacyPreferences().ShowGroupTypingIndicators);
            Assert.False(await SendAsync());
            av.SetShowGroupTypingIndicators(true);
            Assert.True(await SendAsync());
            Assert.Equal(1, await ReceiveAsync());
            Assert.Empty(indicator);

            bv.SetShowGroupTypingIndicators(true);
            Assert.True(await SendAsync());
            var queued = Assert.Single(await relay.PullInboxAsync(bob.OwnDeviceId, 0, 10));
            Assert.Equal(now + 6, queued.ExpiresAtUnixSeconds);
            Assert.Equal(1, await ReceiveAsync());
            Assert.Equal((chat, Convert.ToHexString(alice.AccountId), now + 6), Assert.Single(indicator));
            Assert.Equal(0, await ReceiveAsync());
            Assert.Empty(bv.TakeNewMessages());
            Assert.Empty(bv.BuildWorkspaceSnapshot(true, false, activeChatId: chat).Conversations.Single(c => c.Id == chat).Messages);

            byte[] notice = new GroupMessagePayload(appGroup, "group-notice", "Meet at six", null, now).Encode();
            Assert.True(await SendAsync(ApplicationEventKind.GroupMessage, notice));
            Assert.Equal(1, await ReceiveAsync());
            var alert = Assert.Single(bv.TakeNewMessages());
            Assert.Equal(chat, alert.ChatId);
            Assert.Equal(1, alert.Count);
            Assert.Equal("Meet at six", alert.Preview);
            Assert.True(await SendAsync(ApplicationEventKind.GroupMessage, notice));
            Assert.Equal(1, await ReceiveAsync());
            Assert.Empty(bv.TakeNewMessages());

            Assert.True(bv.RemoveLocalGroupMember(chat, alice.AccountId, now));
            Assert.True(await SendAsync());
            Assert.Equal(1, await ReceiveAsync());
            Assert.Single(indicator);
            Assert.True(av.SetContactTrust(bob.AccountId, FriendTrustState.Blocked, now));
            Assert.False(await SendAsync());
            Assert.Empty(av.GetPendingOutboxAttempts());
            Assert.Single(bv.BuildWorkspaceSnapshot(true, false, activeChatId: chat).Conversations.Single(c => c.Id == chat).Messages);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aliceKey);
            CryptographicOperations.ZeroMemory(bobKey);
            directory.Delete(recursive: true);
        }
    }

    private sealed class HostileInProcessRelay : IRelayTransport, IEncryptedAttachmentTransport
    {
        private readonly ConcurrentDictionary<string, List<RelayEnvelope>> queues = new();
        private readonly ConcurrentDictionary<string, bool> capabilities = new();
        private long seqCounter;
        private readonly Dictionary<string, (int Size, byte[][] Digests, Dictionary<int, byte[]> Chunks)> media = [];

        public bool LoseNextResponse { get; set; }
        public bool DropNextPut { get; set; }
        public bool LoseAck { get; set; }
        public bool DuplicateNextPull { get; set; }
        public bool ReverseNextPull { get; set; }
        public bool LoseNextChunkResponse { get; set; }
        public bool CorruptNextMediaRead { get; set; }
        public bool DenyMediaReads { get; set; }

        public Task ReserveAttachmentAsync(byte[] id, int size, IReadOnlyList<byte[]> digests, CancellationToken ct)
        {
            string key = Convert.ToHexString(id);
            if (media.TryGetValue(key, out var existing))
            {
                if (existing.Size != size || existing.Digests.Length != digests.Count ||
                    existing.Digests.Where((digest, index) => !digest.AsSpan().SequenceEqual(digests[index])).Any())
                    throw new InvalidDataException("Reservation changed.");
            }
            else media.Add(key, (size, digests.Select(d => d.ToArray()).ToArray(), []));
            return Task.CompletedTask;
        }

        public Task PutAttachmentChunkAsync(byte[] id, int index, byte[] ciphertext, CancellationToken ct)
        {
            var item = media[Convert.ToHexString(id)];
            if (!SHA384.HashData(ciphertext).AsSpan().SequenceEqual(item.Digests[index]))
                throw new InvalidDataException("Chunk changed.");
            item.Chunks[index] = ciphertext.ToArray();
            if (LoseNextChunkResponse)
            {
                LoseNextChunkResponse = false;
                throw new HttpRequestException("Chunk response lost after storage.");
            }
            return Task.CompletedTask;
        }

        public Task CompleteAttachmentAsync(byte[] id, CancellationToken ct)
        {
            var item = media[Convert.ToHexString(id)];
            if (item.Chunks.Count != item.Digests.Length) throw new InvalidDataException("Incomplete upload.");
            return Task.CompletedTask;
        }

        public Task<byte[]> ReadAttachmentChunkAsync(byte[] id, int index, CancellationToken ct)
        {
            if (DenyMediaReads) throw new HttpRequestException("Media unavailable.");
            byte[] result = media[Convert.ToHexString(id)].Chunks[index].ToArray();
            if (CorruptNextMediaRead)
            {
                CorruptNextMediaRead = false;
                result[0] ^= 1;
            }
            return Task.FromResult(result);
        }

        public Task CancelAttachmentAsync(byte[] id, CancellationToken ct)
        {
            media.Remove(Convert.ToHexString(id));
            return Task.CompletedTask;
        }

        public void RegisterMailbox(byte[] deviceId, byte[] writeCapability) =>
            capabilities[Convert.ToHexString(deviceId) + ":" + Convert.ToHexString(writeCapability)] = true;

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
            if (!capabilities.ContainsKey(devKey + ":" + Convert.ToHexString(writeCapability)))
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

        public Task<RelayPutResult> PutSiblingInboxAsync(byte[] destinationDeviceId,byte[] writeCapability,byte[] deliveryId,
            byte[] ciphertext,byte[] digest,long expiresAtUnixSeconds,CancellationToken ct=default)=>
            throw new InvalidOperationException("This relay fixture does not implement authenticated sibling transport.");

        public Task<IReadOnlyList<RelayEnvelope>> PullInboxAsync(byte[] deviceId, long afterSequence, int limit, CancellationToken ct = default)
        {
            string devKey = Convert.ToHexString(deviceId);
            if (!queues.TryGetValue(devKey, out var list))
                return Task.FromResult<IReadOnlyList<RelayEnvelope>>([]);

            lock (list)
            {
                var res = list.Where(e => e.Sequence > afterSequence).Take(limit).ToList();
                if (ReverseNextPull)
                {
                    ReverseNextPull = false;
                    res.Reverse();
                }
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

    private static void InstallGrant(EncryptedVault vault, StoredAccountState own, ControlChainState ownChain,
        StoredAccountState issuer, ControlChainState issuerChain, byte[] capability, long now)
    {
        byte[] signed = MailboxCapabilityGrant.Sign(issuer.MlsSigningPrivateSeed,
            new MailboxCapabilityGrant(issuer.AccountId, issuer.OwnDeviceId, own.AccountId,
                RandomNumberGenerator.GetBytes(16), 1, issuerChain.RecoveryGeneration, capability));
        vault.ApplyVerifiedMailboxGrant(signed, ownChain, issuerChain,
            IdentityAndFreshnessTests.SignedProof(ownChain, now), IdentityAndFreshnessTests.SignedProof(issuerChain, now), now);
        CryptographicOperations.ZeroMemory(signed);
    }

    [Fact]
    public void OnlyAddFriendPutsARemovedFriendBackInFriends()
    {
        var me = CreatePersona("mira", "Mira");
        var them = CreatePersona("noah", "Noah");
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".vault");
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(path, RandomNumberGenerator.GetBytes(32));
            vault.SaveInitialAccount(me.Account, [me.Genesis], me.Chain);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            byte[] id = them.Chain.AccountId;
            long IsFriend() => vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT is_friend FROM contacts WHERE account_id=$id;";
                cmd.Parameters.AddWithValue("$id", id);
                return (long)cmd.ExecuteScalar()!;
            });

            PinPeer(vault, them.Chain, now, them.Genesis);
            Assert.True(vault.SetContactFriend(id, false, now));
            // A background refresh keeps the removal.
            Assert.True(vault.SaveWitnessedPeerDirectory(RecoveryKeyCodec.ComputeRootFingerprint(them.Chain.RecoveryPublicKey),
                [them.Genesis], IdentityAndFreshnessTests.SignedProof(them.Chain, now), now, allowNewPin: false));
            Assert.Equal(0, IsFriend());
            // Comparing safety codes says who someone is, not that they are a friend again.
            PinPeer(vault, them.Chain, now + 1, them.Genesis);
            Assert.Equal(0, IsFriend());
            Assert.True(vault.SetContactFriend(id, true, now + 2));
            Assert.Equal(1, IsFriend());
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static void PinPeer(EncryptedVault vault, ControlChainState chain, long now, params byte[][] log)
    {
        byte[] fingerprint = RecoveryKeyCodec.ComputeRootFingerprint(chain.RecoveryPublicKey);
        Assert.True(vault.SaveWitnessedPeerDirectory(fingerprint, log,
            IdentityAndFreshnessTests.SignedProof(chain, now), now, allowNewPin: true));
    }

    private static (StoredAccountState Account, ControlChainState Chain, byte[] AdminPriv, byte[] Genesis)
        CreatePersona(string handle, string displayName)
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
        return (stored, chain, adminPriv, genesis);
    }

    [Fact]
    public async Task TextAttachmentRetriesVerifiesAndPublishesOnlyWithCurrentAuthority()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-attachment-send-");
        byte[] aliceKey = RandomNumberGenerator.GetBytes(32), bobKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            string alicePath = Path.Combine(directory.FullName, "alice.vault");
            string bobPath = Path.Combine(directory.FullName, "bob.vault");
            var (alice, aliceChain, _, aliceGenesis) = CreatePersona("alice", "Alice");
            var (bob, bobChain, _, bobGenesis) = CreatePersona("bob", "Bob");
            var relay = new HostileInProcessRelay();
            byte[] aliceCap = RandomNumberGenerator.GetBytes(32), bobCap = RandomNumberGenerator.GetBytes(32);
            relay.RegisterMailbox(alice.OwnDeviceId, aliceCap);
            relay.RegisterMailbox(bob.OwnDeviceId, bobCap);
            byte[] group = PairingCeremony.DeriveCanonicalDirectGroupId(alice.AccountId, bob.AccountId);
            long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Task<DirectSendAuthority> Authority(CancellationToken _) => Task.FromResult(new DirectSendAuthority(
                aliceChain, bobChain, IdentityAndFreshnessTests.SignedProof(aliceChain, Now()),
                IdentityAndFreshnessTests.SignedProof(bobChain, Now())));

            string draft = new string('a', AttachmentManifest.ChunkBytes) + "🙂";
            string eventId;
            using (var av = EncryptedVault.OpenOrCreate(alicePath, aliceKey))
            using (var bv = EncryptedVault.OpenOrCreate(bobPath, bobKey))
            {
                av.SaveInitialAccount(alice, [], aliceChain);
                bv.SaveInitialAccount(bob, [], bobChain);
                av.UpsertContact(new StoredContact(bob.AccountId, bobChain.RecoveryPublicKey, bob.Handle,
                    bob.DisplayName, FriendTrustState.Verified, bobCap, null, "Bob", null, Now()));
                bv.UpsertContact(new StoredContact(alice.AccountId, aliceChain.RecoveryPublicKey, alice.Handle,
                    alice.DisplayName, FriendTrustState.Verified, aliceCap, null, "Alice", null, Now()));
                InstallGrant(av, alice, aliceChain, bob, bobChain, bobCap, Now());
                InstallGrant(bv, bob, bobChain, alice, aliceChain, aliceCap, Now());
                PinPeer(av, bobChain, Now(), bobGenesis);
                PinPeer(bv, aliceChain, Now(), aliceGenesis);
                using var package = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                    MlsCredential.Basic(bob.OwnDeviceId), bob.MlsSigningPrivateSeed, bob.MlsSigningPublicKey,
                    (ulong)(Now() - 60), (ulong)(Now() + 3600));
                using var start = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, group,
                    MlsCredential.Basic(alice.OwnDeviceId), alice.MlsSigningPrivateSeed, alice.MlsSigningPublicKey);
                using var commit = start.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: package.KeyPackage)]);
                using var joined = MlsGroupSession.JoinFromWelcome(commit.WelcomeBytes!, package);
                av.SaveMlsGroupSession(commit.NextSession, Now());
                bv.SaveMlsGroupSession(joined, Now());
                av.EnsureConversation(new StoredConversation("chat-bob", bob.AccountId, group, false, false, false, Now()));
                long textDraftRevision = av.SaveDraftRevision("chat-bob", draft, Now());
                Guid id = av.StageTextAttachment(group, draft);
                var sender = new MessagingEngine(av, relay);

                relay.LoseNextChunkResponse = true;
                await Assert.ThrowsAsync<HttpRequestException>(() =>
                    sender.SendStagedTextAttachmentAsync("chat-bob", group, bob.AccountId, id, draft, Authority, draftRevision: textDraftRevision));
                Assert.Empty(av.GetPendingOutboxAttempts());
                relay.CorruptNextMediaRead = true;
                await Assert.ThrowsAsync<CryptographicException>(() =>
                    sender.SendStagedTextAttachmentAsync("chat-bob", group, bob.AccountId, id, draft, Authority, draftRevision: textDraftRevision));
                Assert.Empty(av.GetPendingOutboxAttempts());
                Assert.Equal(draft, av.BuildWorkspaceSnapshot(true, false).Conversations.Single().Draft);

                int refreshes = 0;
                async Task<DirectSendAuthority> RevokedAfterUpload(CancellationToken ct)
                {
                    var proof = await Authority(ct);
                    if (++refreshes == 2) av.SetContactTrust(bob.AccountId, FriendTrustState.Blocked, Now());
                    return proof;
                }
                var blocked = await sender.SendStagedTextAttachmentAsync("chat-bob", group, bob.AccountId,
                    id, draft, RevokedAfterUpload);
                Assert.Equal(MessageDeliveryState.Failed, blocked.State);
                Assert.Empty(av.GetPendingOutboxAttempts());
                Assert.Equal(draft, av.BuildWorkspaceSnapshot(true, false).Conversations.Single().Draft);
                av.SetContactTrust(bob.AccountId, FriendTrustState.Verified, Now());

                var sent = await sender.SendStagedTextAttachmentAsync("chat-bob", group, bob.AccountId,
                    id, draft, Authority, queueOnly: true, draftRevision: textDraftRevision);
                Assert.Equal(MessageDeliveryState.Queued, sent.State);
                eventId = sent.EventId;
                Assert.Empty(av.BuildWorkspaceSnapshot(true, false).Conversations.Single().Draft);
                byte[] local = await sender.OpenAttachmentAsync("chat-bob", eventId, group);
                try { Assert.Equal(draft, System.Text.Encoding.UTF8.GetString(local)); }
                finally { CryptographicOperations.ZeroMemory(local); }
                var proofs = await Authority(default);
                Assert.Equal(1, await sender.RetryPendingOutboxAsync(aliceChain, bobChain,
                    proofs.OwnProof, proofs.PeerProof, Now()));
                var receiver = new MessagingEngine(bv, relay);
                Assert.Equal(1, await receiver.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                    proofs.PeerProof, proofs.OwnProof, 0, Now()));
                relay.CorruptNextMediaRead = true;
                await Assert.ThrowsAsync<CryptographicException>(() =>
                    receiver.OpenAttachmentAsync("chat-alice", eventId, group));
                byte[] opened = await receiver.OpenAttachmentAsync("chat-alice", eventId, group);
                try { Assert.Equal(draft, System.Text.Encoding.UTF8.GetString(opened)); }
                finally { CryptographicOperations.ZeroMemory(opened); }

                byte[] file = RandomNumberGenerator.GetBytes(1024);
                using var source = new MemoryStream(file, writable: false);
                Guid fileId = await av.StageFileAttachmentAsync(group, "sample.bin", source, default);
                av.SaveDraft("chat-bob", "Keep this draft", Now());
                var fileSent = await sender.SendStagedAttachmentAsync("chat-bob", group, bob.AccountId,
                    fileId, null, Authority, queueOnly: true);
                Assert.Equal(MessageDeliveryState.Queued, fileSent.State);
                Assert.Equal("Keep this draft", av.BuildWorkspaceSnapshot(true, false).Conversations.Single().Draft);
                proofs = await Authority(default);
                Assert.Equal(1, await sender.RetryPendingOutboxAsync(aliceChain, bobChain,
                    proofs.OwnProof, proofs.PeerProof, Now()));
                Assert.Equal(1, await receiver.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                    proofs.PeerProof, proofs.OwnProof, 0, Now()));
                byte[] downloaded = await receiver.OpenAttachmentAsync("chat-alice", fileSent.EventId, group);
                try { Assert.Equal(file, downloaded); }
                finally
                {
                    CryptographicOperations.ZeroMemory(downloaded);
                    CryptographicOperations.ZeroMemory(file);
                }

                var usage = bv.ReadLocalStorageUsage();
                Assert.Equal(2, usage.DownloadCount);
                Assert.True(usage.DownloadBytes > 0);
                Assert.Equal(0, av.ReadLocalStorageUsage().DownloadCount);
                using (var cachedText = bv.ReadMessageAttachment("chat-alice", eventId, group))
                {
                    long epoch = bv.ReadDownloadCacheEpoch();
                    Assert.False(bv.ClearDownloadedAttachments(usage.CacheRevision - 1));
                    Assert.True(bv.ClearDownloadedAttachments(usage.CacheRevision));
                    Assert.Equal(0, bv.ReadLocalStorageUsage().DownloadCount);
                    Assert.Throws<InvalidOperationException>(() => bv.CacheMessageAttachment("chat-alice", eventId, group,
                        cachedText.Manifest, cachedText.Ciphertext, epoch));
                }
                byte[] restored = await receiver.OpenAttachmentAsync("chat-alice", eventId, group);
                try { Assert.Equal(draft, System.Text.Encoding.UTF8.GetString(restored)); }
                finally { CryptographicOperations.ZeroMemory(restored); }

                byte[] sourceGroup = RandomNumberGenerator.GetBytes(32);
                byte[] sourceBytes = RandomNumberGenerator.GetBytes(64);
                av.EnsureConversation(new StoredConversation("source-attachment-chat", bob.AccountId, sourceGroup,
                    false, false, false, Now()));
                using (var stream = new MemoryStream(sourceBytes, writable: false))
                {
                    Guid sourceId = await av.StageFileAttachmentAsync(sourceGroup, "forward.bin", stream, default);
                    using var sourceAttachment = av.ReadStagedAttachmentForTransfer(sourceGroup, sourceId);
                    av.RunWriteTransaction((conn, tx) =>
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = """
                            INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                              body_text,delivery_state,created_at) VALUES('source-attachment','source-attachment-chat',$peer,$device,1,'attachment','forward.bin',0,$now);
                            """;
                        cmd.Parameters.AddWithValue("$peer", bob.AccountId);
                        cmd.Parameters.AddWithValue("$device", bob.OwnDeviceId);
                        cmd.Parameters.AddWithValue("$now", Now());
                        cmd.ExecuteNonQuery();
                        av.PromoteStagedAttachmentInTx(conn, tx, "source-attachment", "source-attachment-chat", sourceGroup,
                            sourceId, sourceAttachment.Manifest, null);
                    });
                }
                var sourceInfo = av.ReadMessageAttachmentInfo("source-attachment-chat", "source-attachment", sourceGroup);
                await Assert.ThrowsAsync<InvalidOperationException>(() => sender.ForwardAttachmentAsync("chat-bob", group,
                    bob.AccountId, "source-attachment-chat", sourceGroup, "source-attachment", sourceInfo with { Name = "changed.bin" }, Authority,
                    queueOnly: true));
                int forwardChecks = 0;
                async Task<DirectSendAuthority> ExpireAfterUpload(CancellationToken ct)
                {
                    var proof = await Authority(ct);
                    if (++forwardChecks == 2)
                        av.RunWriteTransaction((conn, tx) =>
                        {
                            using var cmd = conn.CreateCommand();
                            cmd.Transaction = tx;
                            cmd.CommandText = "UPDATE events SET expires_at=1 WHERE event_id='source-attachment';";
                            cmd.ExecuteNonQuery();
                        });
                    return proof;
                }
                await Assert.ThrowsAsync<InvalidOperationException>(() => sender.ForwardAttachmentAsync("chat-bob", group,
                    bob.AccountId, "source-attachment-chat", sourceGroup, "source-attachment", sourceInfo, ExpireAfterUpload,
                    queueOnly: true));
                Assert.Empty(av.GetPendingOutboxAttempts());
                av.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE events SET expires_at=NULL WHERE event_id='source-attachment';";
                    cmd.ExecuteNonQuery();
                });
                var attachmentForward = await sender.ForwardAttachmentAsync("chat-bob", group, bob.AccountId,
                    "source-attachment-chat", sourceGroup, "source-attachment", sourceInfo, Authority, queueOnly: true);
                Assert.Equal(MessageDeliveryState.Queued, attachmentForward.State);
                Assert.Equal("Keep this draft", av.BuildWorkspaceSnapshot(true, false).Conversations.Single(c => c.Id == "chat-bob").Draft);
                proofs = await Authority(default);
                Assert.Equal(1, await sender.RetryPendingOutboxAsync(aliceChain, bobChain, proofs.OwnProof, proofs.PeerProof, Now()));
                Assert.Equal(1, await receiver.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                    proofs.PeerProof, proofs.OwnProof, 0, Now()));
                byte[] forwardedBytes = await receiver.OpenAttachmentAsync("chat-alice", attachmentForward.EventId, group);
                try { Assert.Equal(sourceBytes, forwardedBytes); }
                finally { CryptographicOperations.ZeroMemory(forwardedBytes); CryptographicOperations.ZeroMemory(sourceBytes); }

                av.EnsureConversation(new StoredConversation("source-chat", RandomNumberGenerator.GetBytes(32),
                    RandomNumberGenerator.GetBytes(32), false, false, false, Now()));
                av.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                            body_text,delivery_state,created_at) VALUES('source-event','source-chat',$peer,$device,1,'text','Forward this',0,$now);
                        """;
                    cmd.Parameters.AddWithValue("$peer", bob.AccountId);
                    cmd.Parameters.AddWithValue("$device", bob.OwnDeviceId);
                    cmd.Parameters.AddWithValue("$now", Now());
                    cmd.ExecuteNonQuery();
                });
                av.SaveDraft("chat-bob", "Forward this", Now());
                proofs = await Authority(default);
                await Assert.ThrowsAsync<InvalidOperationException>(() => sender.EnqueueForwardedTextAsync("chat-bob", group,
                    bob.AccountId, aliceChain, bobChain, proofs.OwnProof, proofs.PeerProof,
                    "source-chat", "source-event", "Stale text", Now(), queueOnly: true));
                av.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE events SET expires_at=1 WHERE event_id='source-event';";
                    cmd.ExecuteNonQuery();
                });
                await Assert.ThrowsAsync<InvalidOperationException>(() => sender.EnqueueForwardedTextAsync("chat-bob", group,
                    bob.AccountId, aliceChain, bobChain, proofs.OwnProof, proofs.PeerProof,
                    "source-chat", "source-event", "Forward this", Now(), queueOnly: true));
                av.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE events SET expires_at=NULL WHERE event_id='source-event';";
                    cmd.ExecuteNonQuery();
                });
                var forwarded = await sender.EnqueueForwardedTextAsync("chat-bob", group, bob.AccountId,
                    aliceChain, bobChain, proofs.OwnProof, proofs.PeerProof, "source-chat", "source-event", "Forward this", Now(), queueOnly: true);
                Assert.Equal(MessageDeliveryState.Queued, forwarded.State);
                Assert.Equal("Forward this", av.BuildWorkspaceSnapshot(true, false).Conversations.Single(c => c.Id == "chat-bob").Draft);
                Assert.Equal(1, await sender.RetryPendingOutboxAsync(aliceChain, bobChain, proofs.OwnProof, proofs.PeerProof, Now()));
                Assert.Equal(1, await receiver.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                    proofs.PeerProof, proofs.OwnProof, 0, Now()));
                var received = bv.BuildWorkspaceSnapshot(true, false).Conversations.Single(c => c.Id == "chat-alice")
                    .Messages.Single(m => m.Id == forwarded.EventId);
                Assert.Equal("Forward this", received.Body);
                Assert.Null(received.ReplyPreview);

                using var photo = new MemoryStream([1, 2, 3]);
                using var video = new MemoryStream([4, 5, 6]);
                Guid firstMedia = await av.StageFileAttachmentAsync(group, "photo.png", photo, default, "chat-bob");
                Guid lastMedia = await av.StageFileAttachmentAsync(group, "video.mp4", video, default, "chat-bob");
                av.BindDraftAlbum("chat-bob", group, [firstMedia, lastMedia]);
                var binding = av.ReadAttachmentDrafts("chat-bob", group).Select(item => item.Album).ToArray();
                av.BindDraftAlbum("chat-bob", group, [lastMedia, firstMedia]);
                Assert.Equal(binding, av.ReadAttachmentDrafts("chat-bob", group).Select(item => item.Album));
                Assert.Equal(binding[0]!.Value.Id, binding[1]!.Value.Id);

                var later = await sender.SendStagedAttachmentAsync("chat-bob", group, bob.AccountId,
                    lastMedia, null, Authority, queueOnly: true);
                Assert.Equal(MessageDeliveryState.Queued, later.State);
                Assert.Equal(1, await sender.RetryPendingOutboxAsync(aliceChain, bobChain, proofs.OwnProof, proofs.PeerProof, Now()));
                Assert.Equal(1, await receiver.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                    proofs.PeerProof, proofs.OwnProof, 0, Now()));
                var partialAlbum = bv.ReadSharedAttachmentAlbum("chat-alice", later.EventId)!;
                Assert.Equal(2, partialAlbum.ExpectedCount);
                Assert.Equal(later.EventId, Assert.Single(partialAlbum.Items).EventId);

                var earlier = await sender.SendStagedAttachmentAsync("chat-bob", group, bob.AccountId,
                    firstMedia, null, Authority, queueOnly: true);
                Assert.Equal(MessageDeliveryState.Queued, earlier.State);
                Assert.Equal(1, await sender.RetryPendingOutboxAsync(aliceChain, bobChain, proofs.OwnProof, proofs.PeerProof, Now()));
                Assert.Equal(1, await receiver.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                    proofs.PeerProof, proofs.OwnProof, 0, Now()));
                Assert.Null(bv.ReadSharedAttachmentAlbum("other-chat", earlier.EventId));
                Assert.Equal(new[] { earlier.EventId, later.EventId },
                    bv.ReadSharedAttachmentAlbum("chat-alice", later.EventId)!.Items.Select(item => item.EventId));
            }
            using var reopened = EncryptedVault.OpenExisting(bobPath, bobKey);
            relay.DenyMediaReads = true;
            byte[] cached = await new MessagingEngine(reopened, relay).OpenAttachmentAsync("chat-alice", eventId, group);
            try { Assert.Equal(draft, System.Text.Encoding.UTF8.GetString(cached)); }
            finally { CryptographicOperations.ZeroMemory(cached); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aliceKey);
            CryptographicOperations.ZeroMemory(bobKey);
            directory.Delete(recursive: true);
        }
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
            var (acct, chain, _, _) = CreatePersona("alice", "Alice");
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
    public async Task TextTypedWhileTheWorkspaceIsReadStaysInTheDraft()
    {
        string dir = Directory.CreateTempSubdirectory("yinwyr-draft-").FullName;
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(dir, "state.db"), key);
            vault.EnsureConversation(new StoredConversation("one", RandomNumberGenerator.GetBytes(32),
                RandomNumberGenerator.GetBytes(32), false, false, false, 1));
            var (session, _) = DraftSession.Open(vault);
            async Task TypeAsync(string text)
            {
                Assert.True(session.Queue("one", text));
                Assert.True(await session.FlushAsync());
            }
            string Draft(WorkspaceSnapshot? state) => Assert.Single(Assert.IsType<WorkspaceSnapshot>(state).Conversations).Draft;

            await TypeAsync("hel");
            long before = session.NextRevision;
            var read = vault.BuildWorkspaceSnapshot(false, true);
            await TypeAsync("hello");
            Assert.Equal("hello", Draft(session.Reconcile(read, before)));

            // A draft that was sent or removed before the read is not brought back.
            before = session.NextRevision;
            vault.SaveDraft("one", "", 2);
            Assert.Equal("", Draft(session.Reconcile(vault.BuildWorkspaceSnapshot(false, true), before)));
            await TypeAsync("next");
            Assert.Equal("next", Assert.Single(vault.BuildWorkspaceSnapshot(false, true).Conversations).Draft);
            await session.DisposeAsync();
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
                cmd.CommandText = "INSERT INTO drafts(chat_id, draft_text, updated_at) VALUES ('legacy', 'prior draft', 123);";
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
    public async Task PendingTextSendsQueuePreserveOrderCancelFailRetryAndSealWithTheSameId()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-pending-");
        byte[] aliceKey = RandomNumberGenerator.GetBytes(32), bobKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            string alicePath = Path.Combine(directory.FullName, "alice.vault");
            string bobPath = Path.Combine(directory.FullName, "bob.vault");
            var (aliceAcct, aliceChain, _, aliceGenesis) = CreatePersona("alice", "Alice");
            var (bobAcct, bobChain, _, bobGenesis) = CreatePersona("bob", "Bob");
            var relay = new HostileInProcessRelay();
            byte[] aliceCap = RandomNumberGenerator.GetBytes(32), bobCap = RandomNumberGenerator.GetBytes(32);
            relay.RegisterMailbox(aliceAcct.OwnDeviceId, aliceCap);
            relay.RegisterMailbox(bobAcct.OwnDeviceId, bobCap);
            byte[] groupId = PairingCeremony.DeriveCanonicalDirectGroupId(aliceAcct.AccountId, bobAcct.AccountId);
            string gidHex = Convert.ToHexString(groupId);
            long now = 1_700_000_100;
            string firstId, secondId;

            using (var aliceVault = EncryptedVault.OpenOrCreate(alicePath, aliceKey))
            using (var bobVault = EncryptedVault.OpenOrCreate(bobPath, bobKey))
            {
                aliceVault.SaveInitialAccount(aliceAcct, [], aliceChain);
                bobVault.SaveInitialAccount(bobAcct, [], bobChain);
                aliceVault.UpsertContact(new StoredContact(bobAcct.AccountId, bobChain.RecoveryPublicKey, bobAcct.Handle,
                    bobAcct.DisplayName, FriendTrustState.Verified, bobCap, null, "FP-BOB", null, now));
                bobVault.UpsertContact(new StoredContact(aliceAcct.AccountId, aliceChain.RecoveryPublicKey, aliceAcct.Handle,
                    aliceAcct.DisplayName, FriendTrustState.Verified, aliceCap, null, "FP-ALICE", null, now));
                InstallGrant(aliceVault, aliceAcct, aliceChain, bobAcct, bobChain, bobCap, now);
                InstallGrant(bobVault, bobAcct, bobChain, aliceAcct, aliceChain, aliceCap, now);
                PinPeer(aliceVault, bobChain, now, bobGenesis);
                PinPeer(bobVault, aliceChain, now, aliceGenesis);
                using var bobKp = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                    MlsCredential.Basic(bobAcct.OwnDeviceId), bobAcct.MlsSigningPrivateSeed, bobAcct.MlsSigningPublicKey,
                    (ulong)now, (ulong)(now + 200_000));
                using var aliceGroup0 = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, groupId,
                    MlsCredential.Basic(aliceAcct.OwnDeviceId), aliceAcct.MlsSigningPrivateSeed, aliceAcct.MlsSigningPublicKey);
                using var commit = aliceGroup0.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: bobKp.KeyPackage)]);
                using var bobGroup = MlsGroupSession.JoinFromWelcome(commit.WelcomeBytes!, bobKp);
                aliceVault.SaveMlsGroupSession(commit.NextSession, now + 1);
                bobVault.SaveMlsGroupSession(bobGroup, now + 1);
                aliceVault.EnsureConversation(new StoredConversation(gidHex, bobAcct.AccountId, groupId, false, false, false, now));

                var first = aliceVault.QueuePendingTextSend(bobAcct.AccountId, gidHex, "Same text", null, now)
                    ?? throw new InvalidOperationException("First pending send was not admitted.");
                var second = aliceVault.QueuePendingTextSend(bobAcct.AccountId, gidHex, "Same text", null, now)
                    ?? throw new InvalidOperationException("Second pending send was not admitted.");
                Assert.Equal(MessageDeliveryState.Queued, first.State);
                Assert.Equal(MessageDeliveryState.Queued, second.State);
                Assert.NotEqual(first.EventId, second.EventId);
                firstId = first.EventId;
                secondId = second.EventId;
                Assert.Equal(2, aliceVault.LoadPendingTextSends(chatId: gidHex).Count);
                Assert.Equal(bobAcct.AccountId, Assert.Single(aliceVault.LoadPendingOutboundPeerIds()));

                var snapshot = aliceVault.BuildWorkspaceSnapshot(false, false).Conversations.Single();
                Assert.Equal(2, snapshot.Messages.Count);
                Assert.All(snapshot.Messages, message => Assert.True(message.IsPendingSend));
                Assert.All(snapshot.Messages, message => Assert.False(message.CanForward || message.CanSave));
                Assert.Equal(new[] { "Same text", "Same text" }, snapshot.Messages.Select(message => message.Body).ToArray());
                Assert.Equal(new[] { firstId, secondId }, snapshot.Messages.Select(message => message.Id).ToArray());

                var third = aliceVault.QueuePendingTextSend(bobAcct.AccountId, gidHex, "Will fail", null, now + 1)
                    ?? throw new InvalidOperationException("Third pending send was not admitted.");
                Assert.True(aliceVault.UpdatePendingTextSendState(gidHex, third.EventId, MessageDeliveryState.Failed, "No route"));
                var failedEntry = aliceVault.BuildWorkspaceSnapshot(false, false).Conversations.Single().Messages
                    .Single(message => message.Id == third.EventId);
                Assert.Equal(MessageDeliveryState.Failed, failedEntry.Delivery);
                Assert.Equal("No route", failedEntry.DeliveryNote);
                Assert.Equal(2, aliceVault.LoadPendingTextSends(chatId: gidHex, includeFailed: false).Count);
                Assert.True(aliceVault.RetryPendingTextSend(gidHex, third.EventId));
                Assert.Equal(MessageDeliveryState.Queued,
                    aliceVault.LoadPendingTextSends(chatId: gidHex).Single(message => message.EventId == third.EventId).Delivery);
                Assert.True(aliceVault.CancelPendingTextSend(gidHex, third.EventId));
                Assert.Equal(new[] { firstId, secondId },
                    aliceVault.LoadPendingTextSends(chatId: gidHex).Select(message => message.EventId).ToArray());
            }

            long sealNow = now + 10;
            var aliceProof = IdentityAndFreshnessTests.SignedProof(aliceChain, sealNow);
            var bobProof = IdentityAndFreshnessTests.SignedProof(bobChain, sealNow);
            using (var aliceVault = EncryptedVault.OpenOrCreate(alicePath, aliceKey))
            {
                var engine = new MessagingEngine(aliceVault, relay);
                foreach (var intent in aliceVault.LoadPendingTextSends(chatId: gidHex))
                {
                    var outcome = await engine.EnqueueAndSendTextAsync(intent.ChatId, groupId, bobAcct.AccountId,
                        aliceChain, bobChain, aliceProof, bobProof, intent.Body, intent.ReplyToId, sealNow,
                        existingEventId: intent.EventId, eventCreatedAtUnixSeconds: intent.CreatedAtUnixSeconds,
                        eventLogicalSequence: intent.LogicalSequence);
                    Assert.Equal(intent.EventId, outcome.EventId);
                    Assert.NotEqual(MessageDeliveryState.Failed, outcome.State);
                }
                Assert.Empty(aliceVault.LoadPendingTextSends(chatId: gidHex));
                Assert.Empty(aliceVault.LoadPendingOutboundPeerIds());
                var own = aliceVault.BuildWorkspaceSnapshot(true, false).Conversations.Single();
                Assert.Equal(2, own.Messages.Count);
                Assert.All(own.Messages, message => Assert.False(message.IsPendingSend));
                Assert.Equal(new[] { firstId, secondId }, own.Messages.Select(message => message.Id).ToArray());
            }
            using (var bobVault = EncryptedVault.OpenOrCreate(bobPath, bobKey))
            {
                var bobEngine = new MessagingEngine(bobVault, relay);
                int received = await bobEngine.ReceivePendingAsync(gidHex, groupId, bobChain, aliceChain,
                    bobProof, aliceProof, 0, sealNow + 1);
                Assert.Equal(2, received);
                var messages = bobVault.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages;
                Assert.Equal(2, messages.Count);
                Assert.All(messages, message => Assert.Equal("Same text", message.Body));
                Assert.Equal(new[] { firstId, secondId }, messages.Select(message => message.Id).ToArray());
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aliceKey);
            CryptographicOperations.ZeroMemory(bobKey);
            directory.Delete(true);
        }
    }
    [Fact]
    public async Task DraftRevisionsAndWithdrawnRepliesDoNotChangeSendMeaning()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-draft-identity-");
        byte[] aliceKey = RandomNumberGenerator.GetBytes(32), bobKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            string alicePath = Path.Combine(directory.FullName, "alice.vault");
            string bobPath = Path.Combine(directory.FullName, "bob.vault");
            var (aliceAcct, aliceChain, _, aliceGenesis) = CreatePersona("alice", "Alice");
            var (bobAcct, bobChain, _, bobGenesis) = CreatePersona("bob", "Bob");
            var relay = new HostileInProcessRelay();
            byte[] aliceCap = RandomNumberGenerator.GetBytes(32), bobCap = RandomNumberGenerator.GetBytes(32);
            relay.RegisterMailbox(aliceAcct.OwnDeviceId, aliceCap);
            relay.RegisterMailbox(bobAcct.OwnDeviceId, bobCap);
            byte[] groupId = PairingCeremony.DeriveCanonicalDirectGroupId(aliceAcct.AccountId, bobAcct.AccountId);
            string gidHex = Convert.ToHexString(groupId);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string firstId, secondId, queuedReplyId;
            using (var aliceVault = EncryptedVault.OpenOrCreate(alicePath, aliceKey))
            using (var bobVault = EncryptedVault.OpenOrCreate(bobPath, bobKey))
            {
                aliceVault.SaveInitialAccount(aliceAcct, [], aliceChain);
                bobVault.SaveInitialAccount(bobAcct, [], bobChain);
                aliceVault.UpsertContact(new StoredContact(bobAcct.AccountId, bobChain.RecoveryPublicKey, bobAcct.Handle,
                    bobAcct.DisplayName, FriendTrustState.Verified, bobCap, null, "FP-BOB", null, now));
                bobVault.UpsertContact(new StoredContact(aliceAcct.AccountId, aliceChain.RecoveryPublicKey, aliceAcct.Handle,
                    aliceAcct.DisplayName, FriendTrustState.Verified, aliceCap, null, "FP-ALICE", null, now));
                InstallGrant(aliceVault, aliceAcct, aliceChain, bobAcct, bobChain, bobCap, now);
                InstallGrant(bobVault, bobAcct, bobChain, aliceAcct, aliceChain, aliceCap, now);
                PinPeer(aliceVault, bobChain, now, bobGenesis);
                PinPeer(bobVault, aliceChain, now, aliceGenesis);
                using var bobKp = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                    MlsCredential.Basic(bobAcct.OwnDeviceId), bobAcct.MlsSigningPrivateSeed, bobAcct.MlsSigningPublicKey,
                    (ulong)(now - 60), (ulong)(now + 3600));
                using var aliceGroup0 = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, groupId,
                    MlsCredential.Basic(aliceAcct.OwnDeviceId), aliceAcct.MlsSigningPrivateSeed, aliceAcct.MlsSigningPublicKey);
                using var commit = aliceGroup0.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: bobKp.KeyPackage)]);
                using var bobGroup = MlsGroupSession.JoinFromWelcome(commit.WelcomeBytes!, bobKp);
                aliceVault.SaveMlsGroupSession(commit.NextSession, now + 1);
                bobVault.SaveMlsGroupSession(bobGroup, now + 1);
                aliceVault.EnsureConversation(new StoredConversation(gidHex, bobAcct.AccountId, groupId, false, false, false, now));

                long firstDraft = aliceVault.SaveDraftRevision(gidHex, "Same text", now);
                long replacementDraft = aliceVault.SaveDraftRevision(gidHex, "Same text", now + 1);
                Assert.NotEqual(firstDraft, replacementDraft);
                var first = aliceVault.QueuePendingTextSend(bobAcct.AccountId, gidHex, "Same text", null,
                    now + 2, firstDraft) ?? throw new InvalidOperationException("First send was not queued.");
                var afterFirst = aliceVault.BuildWorkspaceSnapshot(false, false).Conversations.Single();
                Assert.Equal("Same text", afterFirst.Draft);
                Assert.Equal(replacementDraft, afterFirst.DraftRevision);
                var second = aliceVault.QueuePendingTextSend(bobAcct.AccountId, gidHex, "Same text", null,
                    now + 3, replacementDraft) ?? throw new InvalidOperationException("Second send was not queued.");
                firstId = first.EventId;
                secondId = second.EventId;
                Assert.NotEqual(firstId, secondId);
                Assert.Equal("", aliceVault.BuildWorkspaceSnapshot(false, false).Conversations.Single().Draft);
                Assert.Equal(replacementDraft, aliceVault.BuildWorkspaceSnapshot(false, false).Conversations.Single().DraftRevision);

                aliceVault.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,
                            event_type,body_text,delivery_state,created_at)
                        VALUES('reply-target',$chat,$peer,$device,1,'text','Original',0,$now);
                        """;
                    cmd.Parameters.AddWithValue("$chat", gidHex);
                    cmd.Parameters.AddWithValue("$peer", bobAcct.AccountId);
                    cmd.Parameters.AddWithValue("$device", bobAcct.OwnDeviceId);
                    cmd.Parameters.AddWithValue("$now", now);
                    cmd.ExecuteNonQuery();
                });
                long queuedReplyDraft = aliceVault.SaveDraftRevision(gidHex, "Queued reply", now + 4);
                var queuedReply = aliceVault.QueuePendingTextSend(bobAcct.AccountId, gidHex, "Queued reply",
                    "reply-target", now + 5, queuedReplyDraft) ?? throw new InvalidOperationException("Reply was not queued.");
                queuedReplyId = queuedReply.EventId;
                Assert.Equal(MessageDeliveryState.Queued, queuedReply.State);
                Assert.True(aliceVault.RunWriteTransaction((conn, tx) => EncryptedVault.ApplyMessageControlInTx(
                    conn, tx, gidHex, "reply-target", bobAcct.AccountId, ApplicationEventKind.WithdrawMessage,
                    "", now + 6, "withdraw-target", now + 6, false)));
                var failedReply = aliceVault.LoadPendingTextSends(chatId: gidHex)
                    .Single(send => send.EventId == queuedReplyId);
                Assert.Equal(MessageDeliveryState.Failed, failedReply.Delivery);
                Assert.Equal(EncryptedVault.ReplyTargetUnavailableMessage, failedReply.Reason);
                Assert.Equal(2, aliceVault.LoadPendingTextSends(chatId: gidHex, includeFailed: false).Count);

                long replyDraft = aliceVault.SaveDraftRevision(gidHex, "Reply text", now + 7);
                var refusedQueue = aliceVault.QueuePendingTextSend(bobAcct.AccountId, gidHex, "Reply text",
                    "reply-target", now + 8, replyDraft);
                Assert.NotNull(refusedQueue);
                Assert.Empty(refusedQueue.EventId);
                Assert.Equal(MessageDeliveryState.Failed, refusedQueue.State);
                Assert.Equal(EncryptedVault.ReplyTargetUnavailableMessage, refusedQueue.ErrorMessage);
                Assert.Equal(3, aliceVault.LoadPendingTextSends(chatId: gidHex).Count);
                var beforeOnline = aliceVault.BuildWorkspaceSnapshot(false, false).Conversations.Single();
                Assert.Equal("Reply text", beforeOnline.Draft);
                Assert.Equal(replyDraft, beforeOnline.DraftRevision);

                var proofAt = now + 9;
                var refusedOnline = await new MessagingEngine(aliceVault, relay).EnqueueAndSendTextAsync(
                    gidHex, groupId, bobAcct.AccountId, aliceChain, bobChain,
                    IdentityAndFreshnessTests.SignedProof(aliceChain, proofAt),
                    IdentityAndFreshnessTests.SignedProof(bobChain, proofAt),
                    "Reply text", "reply-target", proofAt, draftRevision: replyDraft);
                Assert.Empty(refusedOnline.EventId);
                Assert.Equal(MessageDeliveryState.Failed, refusedOnline.State);
                Assert.Equal(EncryptedVault.ReplyTargetUnavailableMessage, refusedOnline.ErrorMessage);
                Assert.Empty(aliceVault.GetPendingOutboxAttempts());
                Assert.Equal("Reply text", aliceVault.BuildWorkspaceSnapshot(false, false).Conversations.Single().Draft);
            }
            using (var reopened = EncryptedVault.OpenExisting(alicePath, aliceKey))
            {
                var persistedPending = reopened.LoadPendingTextSends(chatId: gidHex);
                Assert.Equal(new[] { firstId, secondId, queuedReplyId },
                    persistedPending.Select(send => send.EventId).ToArray());
                Assert.Equal(MessageDeliveryState.Failed,
                    persistedPending.Single(send => send.EventId == queuedReplyId).Delivery);
                Assert.Equal(EncryptedVault.ReplyTargetUnavailableMessage,
                    persistedPending.Single(send => send.EventId == queuedReplyId).Reason);
                var persisted = reopened.BuildWorkspaceSnapshot(false, false).Conversations.Single();
                Assert.Equal("Reply text", persisted.Draft);
                Assert.Equal(4, persisted.DraftRevision);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aliceKey);
            CryptographicOperations.ZeroMemory(bobKey);
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task PendingAttachmentResumesWithSameEventIdAfterReopenAndDeliversOnce()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-pending-media-");
        byte[] aliceKey = RandomNumberGenerator.GetBytes(32), bobKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            string alicePath = Path.Combine(directory.FullName, "alice.vault");
            string bobPath = Path.Combine(directory.FullName, "bob.vault");
            var (aliceAcct, aliceChain, _, aliceGenesis) = CreatePersona("alice", "Alice");
            var (bobAcct, bobChain, _, bobGenesis) = CreatePersona("bob", "Bob");
            var relay = new HostileInProcessRelay();
            byte[] aliceCap = RandomNumberGenerator.GetBytes(32), bobCap = RandomNumberGenerator.GetBytes(32);
            relay.RegisterMailbox(aliceAcct.OwnDeviceId, aliceCap);
            relay.RegisterMailbox(bobAcct.OwnDeviceId, bobCap);
            byte[] groupId = PairingCeremony.DeriveCanonicalDirectGroupId(aliceAcct.AccountId, bobAcct.AccountId);
            string gidHex = Convert.ToHexString(groupId);
            long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long now = Now();
            Task<DirectSendAuthority> Authority(CancellationToken _) => Task.FromResult(new DirectSendAuthority(
                aliceChain, bobChain, IdentityAndFreshnessTests.SignedProof(aliceChain, Now()),
                IdentityAndFreshnessTests.SignedProof(bobChain, Now())));
            string eventId;
            Guid attachmentId;
            byte[] payload = RandomNumberGenerator.GetBytes(4096);
            try
            {
                using (var aliceVault = EncryptedVault.OpenOrCreate(alicePath, aliceKey))
                using (var bobVault = EncryptedVault.OpenOrCreate(bobPath, bobKey))
                {
                    aliceVault.SaveInitialAccount(aliceAcct, [], aliceChain);
                    bobVault.SaveInitialAccount(bobAcct, [], bobChain);
                    aliceVault.UpsertContact(new StoredContact(bobAcct.AccountId, bobChain.RecoveryPublicKey, bobAcct.Handle,
                        bobAcct.DisplayName, FriendTrustState.Verified, bobCap, null, "FP-BOB", null, now));
                    bobVault.UpsertContact(new StoredContact(aliceAcct.AccountId, aliceChain.RecoveryPublicKey, aliceAcct.Handle,
                        aliceAcct.DisplayName, FriendTrustState.Verified, aliceCap, null, "FP-ALICE", null, now));
                    InstallGrant(aliceVault, aliceAcct, aliceChain, bobAcct, bobChain, bobCap, now);
                    InstallGrant(bobVault, bobAcct, bobChain, aliceAcct, aliceChain, aliceCap, now);
                    PinPeer(aliceVault, bobChain, now, bobGenesis);
                    PinPeer(bobVault, aliceChain, now, aliceGenesis);
                    using var bobKp = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                        MlsCredential.Basic(bobAcct.OwnDeviceId), bobAcct.MlsSigningPrivateSeed, bobAcct.MlsSigningPublicKey,
                        (ulong)(now - 60), (ulong)(now + 3600));
                    using var aliceGroup0 = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, groupId,
                        MlsCredential.Basic(aliceAcct.OwnDeviceId), aliceAcct.MlsSigningPrivateSeed, aliceAcct.MlsSigningPublicKey);
                    using var commit = aliceGroup0.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: bobKp.KeyPackage)]);
                    using var bobGroup = MlsGroupSession.JoinFromWelcome(commit.WelcomeBytes!, bobKp);
                    aliceVault.SaveMlsGroupSession(commit.NextSession, now + 1);
                    bobVault.SaveMlsGroupSession(bobGroup, now + 1);
                    aliceVault.EnsureConversation(new StoredConversation(gidHex, bobAcct.AccountId, groupId, false, false, false, now));
                    attachmentId = await aliceVault.StageFileAttachmentAsync(groupId, "song.m4a",
                        new MemoryStream(payload), default, gidHex, "First caption");
                    var queued = aliceVault.QueuePendingAttachmentSend(bobAcct.AccountId, gidHex, groupId, attachmentId, now);
                    eventId = queued.EventId;
                }

                using (var aliceVault = EncryptedVault.OpenOrCreate(alicePath, aliceKey))
                {
                    var intent = Assert.Single(aliceVault.LoadPendingAttachmentSends(chatId: gidHex));
                    Assert.Equal(eventId, intent.EventId);
                    var engine = new MessagingEngine(aliceVault, relay);
                    var outcome = await engine.SendStagedAttachmentAsync(gidHex, groupId, bobAcct.AccountId,
                        intent.AttachmentId, null, Authority, default,
                        existingEventId: intent.EventId, eventCreatedAtUnixSeconds: intent.CreatedAtUnixSeconds,
                        eventLogicalSequence: intent.LogicalSequence);
                    Assert.Equal(eventId, outcome.EventId);
                    Assert.NotEqual(MessageDeliveryState.Failed, outcome.State);
                    Assert.Empty(aliceVault.LoadPendingAttachmentSends(chatId: gidHex));
                    var own = aliceVault.BuildWorkspaceSnapshot(true, false).Conversations.Single();
                    var message = Assert.Single(own.Messages);
                    Assert.False(message.IsPendingSend);
                    Assert.Equal(eventId, message.Id);
                    Assert.Equal("song.m4a", message.Attachment?.Name);
                    Assert.Equal("First caption", message.Attachment?.Caption);
                    await Assert.ThrowsAsync<InvalidOperationException>(() => engine.SendStagedAttachmentAsync(
                        gidHex, groupId, bobAcct.AccountId, intent.AttachmentId, null,
                        Authority, default));
                }
                using (var bobVault = EncryptedVault.OpenOrCreate(bobPath, bobKey))
                {
                    var proofs = await Authority(default);
                    long receiveAt = Now();
                    var bobEngine = new MessagingEngine(bobVault, relay);
                    int received = await bobEngine.ReceivePendingAsync(gidHex, groupId, bobChain, aliceChain,
                        proofs.PeerProof, proofs.OwnProof, 0, receiveAt);
                    Assert.Equal(1, received);
                    var messages = bobVault.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages;
                    var message = Assert.Single(messages);
                    Assert.Equal(eventId, message.Id);
                    Assert.Equal("song.m4a", message.Attachment?.Name);
                    Assert.Equal("First caption", message.Attachment?.Caption);
                }
            }
            finally { CryptographicOperations.ZeroMemory(payload); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aliceKey);
            CryptographicOperations.ZeroMemory(bobKey);
            directory.Delete(true);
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
            var (aliceAcct, aliceChain, _, aliceGenesis) = CreatePersona("alice", "Alice");
            var (bobAcct, bobChain, _, bobGenesis) = CreatePersona("bob", "Bob");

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
                InstallGrant(aliceVault, aliceAcct, aliceChain, bobAcct, bobChain, bobCap, 1_700_000_000);
                InstallGrant(bobVault, bobAcct, bobChain, aliceAcct, aliceChain, aliceCap, 1_700_000_000);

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

                const long now = 1_700_000_001;
                var blocked = await new MessagingEngine(aliceVault, relay).EnqueueAndSendTextAsync(
                    "chat-bob", groupId, bobAcct.AccountId, aliceChain, bobChain,
                    IdentityAndFreshnessTests.SignedProof(aliceChain, now), IdentityAndFreshnessTests.SignedProof(bobChain, now),
                    "Needs a durable peer checkpoint", null, now);
                Assert.Equal(MessageDeliveryState.WaitingProof, blocked.State);
                Assert.Empty(aliceVault.GetPendingOutboxAttempts());
                PinPeer(aliceVault, bobChain, now, bobGenesis);
                PinPeer(bobVault, aliceChain, now, aliceGenesis);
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

                // Deliberately sending the same text twice is two messages. Only a replay of
                // the same delivery ID is collapsed.
                var firstSame = await receiver.EnqueueAndSendTextAsync("chat-bob", groupId, bobAcct.AccountId,
                    aliceChain, bobChain, IdentityAndFreshnessTests.SignedProof(aliceChain, 1_700_000_034),
                    IdentityAndFreshnessTests.SignedProof(bobChain, 1_700_000_034), "Same text on purpose", null, 1_700_000_034);
                var secondSame = await receiver.EnqueueAndSendTextAsync("chat-bob", groupId, bobAcct.AccountId,
                    aliceChain, bobChain, IdentityAndFreshnessTests.SignedProof(aliceChain, 1_700_000_035),
                    IdentityAndFreshnessTests.SignedProof(bobChain, 1_700_000_035), "Same text on purpose", null, 1_700_000_035);
                Assert.NotEmpty(firstSame.EventId);
                Assert.NotEmpty(secondSame.EventId);
                Assert.NotEqual(firstSame.EventId, secondSame.EventId);
                Assert.NotEqual(MessageDeliveryState.Failed, firstSame.State);
                Assert.NotEqual(MessageDeliveryState.Failed, secondSame.State);
            }
            using (var bobVault = EncryptedVault.OpenOrCreate(bobPath, bobKey))
            {
                var bobReceiver = new MessagingEngine(bobVault, relay);
                int receivedSame = await bobReceiver.ReceivePendingAsync("chat-alice", groupId, bobChain, aliceChain,
                    IdentityAndFreshnessTests.SignedProof(bobChain, 1_700_000_036),
                    IdentityAndFreshnessTests.SignedProof(aliceChain, 1_700_000_036), 0, 1_700_000_036);
                Assert.Equal(2, receivedSame);
                var sameBodies = bobVault.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages
                    .Where(m => m.Body == "Same text on purpose").ToArray();
                Assert.Equal(2, sameBodies.Length);
                Assert.NotEqual(sameBodies[0].Id, sameBodies[1].Id);
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task MixedInbox_Pagination_RepeatedCommitAckLoss_And_Quarantine_DoNotStarve()
    {
        string dir = Directory.CreateTempSubdirectory("yinwyr-mixed-").FullName;
        byte[] aliceKey = RandomNumberGenerator.GetBytes(32);
        byte[] bobKey = RandomNumberGenerator.GetBytes(32);
        byte[] carolKey = RandomNumberGenerator.GetBytes(32);

        try
        {
            var (aliceAcct, aliceChain, _, aliceGenesis) = CreatePersona("alice", "Alice");
            var (bobAcct, bobChain, _, bobGenesis) = CreatePersona("bob", "Bob");
            var (carolAcct, carolChain, _, carolGenesis) = CreatePersona("carol", "Carol");

            var relay = new HostileInProcessRelay();
            byte[] aliceCap = RandomNumberGenerator.GetBytes(32);
            byte[] bobCap = RandomNumberGenerator.GetBytes(32);
            byte[] carolCap = RandomNumberGenerator.GetBytes(32);
            byte[] aliceCapForCarol = RandomNumberGenerator.GetBytes(32);
            relay.RegisterMailbox(aliceAcct.OwnDeviceId, aliceCapForCarol);
            relay.RegisterMailbox(aliceAcct.OwnDeviceId, aliceCap);
            relay.RegisterMailbox(bobAcct.OwnDeviceId, bobCap);
            relay.RegisterMailbox(carolAcct.OwnDeviceId, carolCap);

            byte[] groupAB = PairingCeremony.DeriveCanonicalDirectGroupId(aliceAcct.AccountId, bobAcct.AccountId);
            byte[] groupAC = PairingCeremony.DeriveCanonicalDirectGroupId(aliceAcct.AccountId, carolAcct.AccountId);

            long t = 1_700_000_000;

            using var aliceVault = EncryptedVault.OpenOrCreate(Path.Combine(dir, "alice.db"), aliceKey);
            using var bobVault = EncryptedVault.OpenOrCreate(Path.Combine(dir, "bob.db"), bobKey);
            using var carolVault = EncryptedVault.OpenOrCreate(Path.Combine(dir, "carol.db"), carolKey);

            aliceVault.SaveInitialAccount(aliceAcct, [], aliceChain);
            bobVault.SaveInitialAccount(bobAcct, [], bobChain);
            carolVault.SaveInitialAccount(carolAcct, [], carolChain);

            PinPeer(aliceVault, bobChain, t, bobGenesis);
            PinPeer(aliceVault, carolChain, t, carolGenesis);
            PinPeer(bobVault, aliceChain, t, aliceGenesis);
            PinPeer(carolVault, aliceChain, t, aliceGenesis);
            InstallGrant(aliceVault, aliceAcct, aliceChain, bobAcct, bobChain, bobCap, t);
            InstallGrant(aliceVault, aliceAcct, aliceChain, carolAcct, carolChain, carolCap, t);
            InstallGrant(bobVault, bobAcct, bobChain, aliceAcct, aliceChain, aliceCap, t);
            InstallGrant(carolVault, carolAcct, carolChain, aliceAcct, aliceChain, aliceCapForCarol, t);

            using (var aliceKpB = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020, MlsCredential.Basic(aliceAcct.OwnDeviceId), aliceAcct.MlsSigningPrivateSeed, aliceAcct.MlsSigningPublicKey, (ulong)t, (ulong)(t + 100000)))
            using (var bobG0 = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, groupAB, MlsCredential.Basic(bobAcct.OwnDeviceId), bobAcct.MlsSigningPrivateSeed, bobAcct.MlsSigningPublicKey))
            using (var cAB = bobG0.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: aliceKpB.KeyPackage)]))
            using (var aliceAB = MlsGroupSession.JoinFromWelcome(cAB.WelcomeBytes!, aliceKpB))
            {
                bobVault.SaveMlsGroupSession(cAB.NextSession, t);
                aliceVault.SaveMlsGroupSession(aliceAB, t);
            }

            using (var aliceKpC = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020, MlsCredential.Basic(aliceAcct.OwnDeviceId), aliceAcct.MlsSigningPrivateSeed, aliceAcct.MlsSigningPublicKey, (ulong)t, (ulong)(t + 100000)))
            using (var carolG0 = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, groupAC, MlsCredential.Basic(carolAcct.OwnDeviceId), carolAcct.MlsSigningPrivateSeed, carolAcct.MlsSigningPublicKey))
            using (var cAC = carolG0.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: aliceKpC.KeyPackage)]))
            using (var aliceAC = MlsGroupSession.JoinFromWelcome(cAC.WelcomeBytes!, aliceKpC))
            {
                carolVault.SaveMlsGroupSession(cAC.NextSession, t);
                aliceVault.SaveMlsGroupSession(aliceAC, t);
            }

            var carolEngine = new MessagingEngine(carolVault, relay);
            for (int i = 0; i < 36; i++)
            {
                var r = await carolEngine.EnqueueAndSendTextAsync("chat-alice", groupAC, aliceAcct.AccountId,
                    carolChain, aliceChain, IdentityAndFreshnessTests.SignedProof(carolChain, t),
                    IdentityAndFreshnessTests.SignedProof(aliceChain, t), $"carol-{i}", null, t);
                Assert.Equal(MessageDeliveryState.Sent, r.State);
            }

            byte[] badBytes = "not-an-mls-message"u8.ToArray();
            await relay.PutInboxAsync(aliceAcct.OwnDeviceId, aliceCap, RandomNumberGenerator.GetBytes(16), badBytes, new byte[48], t + 3600);
            await relay.PutInboxAsync(aliceAcct.OwnDeviceId, aliceCap, RandomNumberGenerator.GetBytes(16), badBytes, SHA384.HashData(badBytes), t + 3600);

            byte[] commitBytes;
            using (var bobSess = bobVault.LoadMlsGroupSession(groupAB)!)
            using (var updateCommit = bobSess.CreateCommit([]))
            {
                commitBytes = updateCommit.CommitPrivateMessageBytes;
                bobVault.SaveMlsGroupSession(updateCommit.NextSession, t);
            }
            await relay.PutInboxAsync(aliceAcct.OwnDeviceId, aliceCap, RandomNumberGenerator.GetBytes(16), commitBytes, SHA384.HashData(commitBytes), t + 3600);

            var bobEngine = new MessagingEngine(bobVault, relay);
            var aliceProof = IdentityAndFreshnessTests.SignedProof(aliceChain, t);
            var bobProof = IdentityAndFreshnessTests.SignedProof(bobChain, t);
            var bobSend = await bobEngine.EnqueueAndSendTextAsync("chat-alice", groupAB, aliceAcct.AccountId, bobChain, aliceChain, bobProof, aliceProof, "After commit", null, t);
            Assert.Equal(MessageDeliveryState.Sent, bobSend.State);

            var aliceEngine = new MessagingEngine(aliceVault, relay);
            relay.LoseAck = true;
            int bobCount = await aliceEngine.ReceivePendingAsync("chat-bob", groupAB, aliceChain, bobChain, aliceProof, bobProof, 0, t);
            Assert.Equal(0, bobCount);
            using (var unchanged=aliceVault.LoadMlsGroupSession(groupAB)!)
                Assert.Equal(1UL,unchanged.GroupContext.Epoch);
            Assert.Equal(0, await aliceEngine.ReceivePendingAsync("chat-bob", groupAB, aliceChain, bobChain, aliceProof, bobProof, 0, t));
            // The fixture supplies a separately verified transition. The inbox itself
            // must not process unordered handshakes or discard future epoch traffic.
            using(var prior=aliceVault.LoadMlsGroupSession(groupAB)!)
            using(var next=prior.ProcessCommit(prior.OpenPrivateMessage(commitBytes)))
                aliceVault.SaveMlsGroupSession(next,t);
            Assert.Equal(1,await aliceEngine.ReceivePendingAsync("chat-bob",groupAB,aliceChain,bobChain,aliceProof,bobProof,0,t));

            // Inject an envelope for an unknown group so device-wide ReceiveInboxAsync quarantines it too
            byte[] unknownGroupId = RandomNumberGenerator.GetBytes(32);
            using (var rogue = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, unknownGroupId, MlsCredential.Basic(bobAcct.OwnDeviceId), bobAcct.MlsSigningPrivateSeed, bobAcct.MlsSigningPublicKey))
            {
                byte[] rogueMsg = rogue.SealBucketedApplicationMessage("rogue"u8);
                await relay.PutInboxAsync(aliceAcct.OwnDeviceId, aliceCap, RandomNumberGenerator.GetBytes(16), rogueMsg, SHA384.HashData(rogueMsg), t + 3600);
            }

            var drain = await aliceEngine.ReceiveInboxAsync(
                aliceChain,
                [
                    new PeerMessagingContext("chat-bob", groupAB, bobChain, IdentityAndFreshnessTests.SignedProof(bobChain, t)),
                    new PeerMessagingContext("chat-carol", groupAC, carolChain, IdentityAndFreshnessTests.SignedProof(carolChain, t))
                ],
                IdentityAndFreshnessTests.SignedProof(aliceChain, t),
                t);
            Assert.Equal(36, drain.ProcessedCount);
            Assert.Equal(1, drain.QuarantinedCount);
            long totalQuarantined = aliceVault.RunRead(c =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM delivery_dedup WHERE status IN ('corrupt_digest', 'malformed_mls', 'unknown_group');";
                return Convert.ToInt64(cmd.ExecuteScalar());
            });
            Assert.Equal(3, totalQuarantined);
            Assert.Empty(await relay.PullInboxAsync(aliceAcct.OwnDeviceId, 0, 32));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aliceKey);
            CryptographicOperations.ZeroMemory(bobKey);
            CryptographicOperations.ZeroMemory(carolKey);
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task MultiDeviceReceipts_Edits_Withdraw_Block_And_DeleteSuppression()
    {
        string dir = Directory.CreateTempSubdirectory("yinwyr-multidev-").FullName;
        byte[] aliceKey = RandomNumberGenerator.GetBytes(32);
        byte[] bob1Key = RandomNumberGenerator.GetBytes(32);
        byte[] bob2Key = RandomNumberGenerator.GetBytes(32);

        try
        {
            long t = 1_700_000_000;
            var (aliceAcct, aliceChain, _, aliceGenesis) = CreatePersona("alice", "Alice");
            var (bob1Acct, bobChain, bobAdminPriv, bobGenesis) = CreatePersona("bob", "Bob");

            var (bob2MlsPriv, bob2MlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (bob2ArchPriv, bob2ArchPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            byte[] bob2SvcPub = RandomNumberGenerator.GetBytes(65);
            bob2SvcPub[0] = 0x04;
            byte[] bob2DevId = RandomNumberGenerator.GetBytes(16);
            var bob2Rec = new DeviceIdentityRecord(bob2DevId, "Phone", bob2SvcPub, bob2MlsPub, bob2ArchPub, t);
            byte[] addDev2 = ControlRecordCodec.SignAdminAction(bobAdminPriv, new ControlPayload(
                ControlRecordCodec.CurrentSchemaVersion, ControlRecordType.AddDevice, bob1Acct.AccountId,
                bobChain.RecoveryGeneration, bobChain.Sequence + 1, bobChain.HeadDigest, ControlRecordCodec.CurrentProtocolFloor,
                bobChain.RecoveryPublicKey, bobChain.AdminPublicKey, bobChain.Handle, bob2Rec, null, null, null, null, null, null, t, SHA256.HashData(RandomNumberGenerator.GetBytes(32))));
            bobChain.ApplySuccessor(addDev2);
            bob1Acct = bob1Acct with
            {
                ControlChainHeadDigest = bobChain.HeadDigest,
                HighWaterRecoveryGeneration = bobChain.RecoveryGeneration,
                HighWaterSequence = bobChain.Sequence
            };

            var bob2Acct = new StoredAccountState(
                bob1Acct.AccountId, bob1Acct.Handle, bob1Acct.DisplayName, bob2DevId, false,
                RandomNumberGenerator.GetBytes(32), bob2SvcPub, bob2MlsPriv, bob2MlsPub, bob2ArchPriv, bob2ArchPub,
                null, bobChain.HeadDigest, bobChain.RecoveryGeneration, bobChain.Sequence, 0, t, false, false);

            var relay = new HostileInProcessRelay();
            byte[] aliceCap = RandomNumberGenerator.GetBytes(32);
            byte[] bobCap = RandomNumberGenerator.GetBytes(32);
            relay.RegisterMailbox(aliceAcct.OwnDeviceId, aliceCap);
            relay.RegisterMailbox(bob1Acct.OwnDeviceId, bobCap);
            byte[] bob2Cap = RandomNumberGenerator.GetBytes(32);
            relay.RegisterMailbox(bob2Acct.OwnDeviceId, bob2Cap);

            byte[] groupId = PairingCeremony.DeriveCanonicalDirectGroupId(aliceAcct.AccountId, bob1Acct.AccountId);

            using var aliceVault = EncryptedVault.OpenOrCreate(Path.Combine(dir, "alice.db"), aliceKey);
            using var bob1Vault = EncryptedVault.OpenOrCreate(Path.Combine(dir, "bob1.db"), bob1Key);
            using var bob2Vault = EncryptedVault.OpenOrCreate(Path.Combine(dir, "bob2.db"), bob2Key);

            aliceVault.SaveInitialAccount(aliceAcct, [], aliceChain);
            bob1Vault.SaveInitialAccount(bob1Acct, [], bobChain);
            bob2Vault.SaveInitialAccount(bob2Acct, [], bobChain);

            PinPeer(aliceVault, bobChain, t, bobGenesis, addDev2);
            PinPeer(bob1Vault, aliceChain, t, aliceGenesis);
            PinPeer(bob2Vault, aliceChain, t, aliceGenesis);
            InstallGrant(aliceVault, aliceAcct, aliceChain, bob1Acct, bobChain, bobCap, t);
            InstallGrant(aliceVault, aliceAcct, aliceChain, bob2Acct, bobChain, bob2Cap, t);
            InstallGrant(bob1Vault, bob1Acct, bobChain, aliceAcct, aliceChain, aliceCap, t);
            InstallGrant(bob2Vault, bob2Acct, bobChain, aliceAcct, aliceChain, aliceCap, t);

            using (var kpB1 = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020, MlsCredential.Basic(bob1Acct.OwnDeviceId), bob1Acct.MlsSigningPrivateSeed, bob1Acct.MlsSigningPublicKey, (ulong)t, (ulong)(t + 100000)))
            using (var kpB2 = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020, MlsCredential.Basic(bob2Acct.OwnDeviceId), bob2Acct.MlsSigningPrivateSeed, bob2Acct.MlsSigningPublicKey, (ulong)t, (ulong)(t + 100000)))
            using (var aliceG0 = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, groupId, MlsCredential.Basic(aliceAcct.OwnDeviceId), aliceAcct.MlsSigningPrivateSeed, aliceAcct.MlsSigningPublicKey))
            using (var c = aliceG0.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: kpB1.KeyPackage), new Proposal(ProposalType.Add, AddKeyPackage: kpB2.KeyPackage)]))
            using (var b1 = MlsGroupSession.JoinFromWelcome(c.WelcomeBytes!, kpB1))
            using (var b2 = MlsGroupSession.JoinFromWelcome(c.WelcomeBytes!, kpB2))
            {
                aliceVault.SaveMlsGroupSession(c.NextSession, t);
                bob1Vault.SaveMlsGroupSession(b1, t);
                bob2Vault.SaveMlsGroupSession(b2, t);
            }

            var aliceProof = IdentityAndFreshnessTests.SignedProof(aliceChain, t);
            var bobProof = IdentityAndFreshnessTests.SignedProof(bobChain, t);

            var aliceEngine = new MessagingEngine(aliceVault, relay);
            var bob1Engine = new MessagingEngine(bob1Vault, relay);
            var bob2Engine = new MessagingEngine(bob2Vault, relay);

            var send1 = await aliceEngine.EnqueueAndSendTextAsync("chat-bob", groupId, bob1Acct.AccountId, aliceChain, bobChain, aliceProof, bobProof, "Original", null, t);
            Assert.Equal(MessageDeliveryState.Sent, send1.State);

            // Bob device 1 receives and sends receipt -> Alice must remain at Sent until Bob device 2 also acknowledges
            Assert.Equal(1, await bob1Engine.ReceivePendingAsync("chat-alice", groupId, bobChain, aliceChain, bobProof, aliceProof, 0, t));
            Assert.Equal(2, await bob1Engine.RetryPendingOutboxAsync(bobChain, aliceChain, bobProof, aliceProof, t));
            // Bob's devices have no grants for each other here, so only the copy for Bob's other device still waits.
            Assert.Equal(bob2Acct.OwnDeviceId, Assert.Single(bob1Vault.GetPendingOutboxAttempts()).TargetDeviceId);

            Assert.Equal(1, await aliceEngine.ReceivePendingAsync("chat-bob", groupId, aliceChain, bobChain, aliceProof, bobProof, 0, t));
            Assert.Equal(MessageDeliveryState.Sent, aliceVault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages.Single().Delivery);

            // Bob device 2 receives and sends receipt -> now Alice reaches Delivered
            Assert.Equal(1, await bob2Engine.ReceivePendingAsync("chat-alice", groupId, bobChain, aliceChain, bobProof, aliceProof, 0, t));
            Assert.Equal(2, await bob2Engine.RetryPendingOutboxAsync(bobChain, aliceChain, bobProof, aliceProof, t));
            Assert.Equal(1, await aliceEngine.ReceivePendingAsync("chat-bob", groupId, aliceChain, bobChain, aliceProof, bobProof, 0, t));
            Assert.Equal(MessageDeliveryState.Delivered, aliceVault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages.Single().Delivery);

            // Edit, Reaction, and Withdraw flow
            var revision = aliceVault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages.Single().Revision!.Value;
            aliceVault.SaveMessageEditDraft("chat-bob", send1.EventId, "Edited body", revision);
            Assert.Equal("Edited body", aliceVault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages.Single().EditDraft);
            Assert.Throws<InvalidOperationException>(() => bob1Vault.SaveMessageEditDraft("chat-alice", send1.EventId, "forged", revision));
            var editOutcome = await aliceEngine.EnqueueAndSendEditAsync("chat-bob", groupId, bob1Acct.AccountId, aliceChain, bobChain, aliceProof, bobProof, send1.EventId, "Edited body", t + 1, expectedRevision: revision);
            Assert.Equal(MessageDeliveryState.Sent, editOutcome.State);
            Assert.Null(aliceVault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages.Single().EditDraft);
            Assert.Throws<InvalidOperationException>(() => aliceVault.SaveMessageEditDraft("chat-bob", send1.EventId, "stale", revision));
            var reactOutcome = await aliceEngine.EnqueueAndSendReactionAsync("chat-bob", groupId, bob1Acct.AccountId, aliceChain, bobChain, aliceProof, bobProof, send1.EventId, "👍", t + 2);
            Assert.Equal(MessageDeliveryState.Sent, reactOutcome.State);

            Assert.Equal(2, await bob1Engine.ReceivePendingAsync("chat-alice", groupId, bobChain, aliceChain, bobProof, aliceProof, 0, t + 2));
            var bobMsg = bob1Vault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages.Single();
            Assert.Equal("Edited body", bobMsg.Body);
            Assert.True(bobMsg.IsEdited);
            Assert.Equal(["👍"], bobMsg.Reactions);

            // A removal made in the same second must win even if it arrives first.
            await aliceEngine.EnqueueAndSendReactionAsync("chat-bob", groupId, bob1Acct.AccountId,
                aliceChain, bobChain, aliceProof, bobProof, send1.EventId, "❤️", t + 2);
            await aliceEngine.EnqueueAndSendReactionAsync("chat-bob", groupId, bob1Acct.AccountId,
                aliceChain, bobChain, aliceProof, bobProof, send1.EventId, "", t + 2);
            relay.ReverseNextPull = true;
            Assert.Equal(1, await bob1Engine.ReceivePendingAsync("chat-alice", groupId, bobChain, aliceChain,
                bobProof, aliceProof, 0, t + 2));
            Assert.Null(bob1Vault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages.Single().Reactions);

            // Withdraw clears body & reactions
            await aliceEngine.EnqueueAndSendWithdrawAsync("chat-bob", groupId, bob1Acct.AccountId, aliceChain, bobChain, aliceProof, bobProof, send1.EventId, t + 3);
            Assert.Equal(1, await bob1Engine.ReceivePendingAsync("chat-alice", groupId, bobChain, aliceChain, bobProof, aliceProof, 0, t + 3));
            bobMsg = bob1Vault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages.Single();
            Assert.True(bobMsg.IsWithdrawn);
            Assert.Equal("Message deleted", bobMsg.Body);
            Assert.Null(bobMsg.Reactions);

            // Send second message, Bob deletes locally -> cannot be resurrected, and blocking Alice rejects inbound without receipt
            var send2 = await aliceEngine.EnqueueAndSendTextAsync("chat-bob", groupId, bob1Acct.AccountId, aliceChain, bobChain, aliceProof, bobProof, "Keep secret", null, t + 4);
            await aliceEngine.EnqueueAndSendEditAsync("chat-bob", groupId, bob1Acct.AccountId, aliceChain, bobChain, aliceProof, bobProof, send2.EventId, "Changed", t + 5);
            await aliceEngine.EnqueueAndSendReactionAsync("chat-bob", groupId, bob1Acct.AccountId, aliceChain, bobChain, aliceProof, bobProof, send2.EventId, "👍", t + 6);
            await aliceEngine.EnqueueAndSendWithdrawAsync("chat-bob", groupId, bob1Acct.AccountId, aliceChain, bobChain, aliceProof, bobProof, send2.EventId, t + 7);
            relay.ReverseNextPull = true;
            Assert.Equal(4, await bob1Engine.ReceivePendingAsync("chat-alice", groupId, bobChain, aliceChain, bobProof, aliceProof, 0, t + 7));
            var delayed = bob1Vault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages.Single(m => m.Id == send2.EventId);
            Assert.True(delayed.IsWithdrawn);
            Assert.Null(delayed.Reactions);
            Assert.True(bob1Vault.DeleteLocalMessage("chat-alice", send2.EventId, t + 8));
            Assert.Single(bob1Vault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages); // Only withdrawn send1 remains

            Assert.Equal(2, await bob1Engine.RetryPendingOutboxAsync(bobChain, aliceChain, bobProof, aliceProof, t + 8));
            Assert.DoesNotContain(bob1Vault.GetPendingOutboxAttempts(aliceAcct.AccountId), a => !a.IsSibling);
            Assert.True(bob1Vault.DeleteLocalConversation("chat-alice", t + 8));
            Assert.Empty(bob1Vault.BuildWorkspaceSnapshot(true, false).Conversations);
            var afterDelete = await aliceEngine.EnqueueAndSendTextAsync("chat-bob", groupId, bob1Acct.AccountId,
                aliceChain, bobChain, aliceProof, bobProof, "New message", null, t + 9);
            Assert.Equal(1, await bob1Engine.ReceivePendingAsync("chat-alice", groupId, bobChain, aliceChain, bobProof, aliceProof, 0, t + 9));
            Assert.Equal(afterDelete.EventId, Assert.Single(bob1Vault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages).Id);
            Assert.Equal(2, await bob1Engine.RetryPendingOutboxAsync(bobChain, aliceChain, bobProof, aliceProof, t + 9));
            int waiting = bob1Vault.GetPendingOutboxAttempts(aliceAcct.AccountId).Count;
            Assert.True(bob1Vault.SetContactTrust(aliceAcct.AccountId, FriendTrustState.Blocked, t + 10));
            var send3 = await aliceEngine.EnqueueAndSendTextAsync("chat-bob", groupId, bob1Acct.AccountId, aliceChain, bobChain, aliceProof, bobProof, "Blocked msg", null, t + 10);
            Assert.Equal(0, await bob1Engine.ReceivePendingAsync("chat-alice", groupId, bobChain, aliceChain, bobProof, aliceProof, 0, t + 10));
            Assert.Equal(waiting, bob1Vault.GetPendingOutboxAttempts(aliceAcct.AccountId).Count); // No receipt generated for blocked sender
            Assert.Single(bob1Vault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aliceKey);
            CryptographicOperations.ZeroMemory(bob1Key);
            CryptographicOperations.ZeroMemory(bob2Key);
            Directory.Delete(dir, true);
        }
    }
    // A reaction whose target is still undispatched must not be lost or delivered
    // twice: it queues behind the target locally, the receiver defers it until
    // the target arrives, and retries/duplicates do not apply it twice.
    [Fact]
    public async Task ReactionToUndispatchedTargetsQueuesBehindThemAndArrivesOnce()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-pending-reaction-");
        byte[] aliceKey = RandomNumberGenerator.GetBytes(32), bobKey = RandomNumberGenerator.GetBytes(32);
        byte[] png = Convert.FromHexString(
            "89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c489" +
            "00000010494441547801010500faff00ff0000ff050001fffa5c88d10000000049454e44ae426082");
        try
        {
            string alicePath = Path.Combine(directory.FullName, "alice.vault");
            string bobPath = Path.Combine(directory.FullName, "bob.vault");
            var (alice, aliceChain, _, aliceGenesis) = CreatePersona("alice", "Alice");
            var (bob, bobChain, _, bobGenesis) = CreatePersona("bob", "Bob");
            var relay = new HostileInProcessRelay();
            byte[] aliceCap = RandomNumberGenerator.GetBytes(32), bobCap = RandomNumberGenerator.GetBytes(32);
            relay.RegisterMailbox(alice.OwnDeviceId, aliceCap);
            relay.RegisterMailbox(bob.OwnDeviceId, bobCap);
            byte[] group = PairingCeremony.DeriveCanonicalDirectGroupId(alice.AccountId, bob.AccountId);
            long Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long t = Now();
            Task<DirectSendAuthority> Authority(CancellationToken _)
            {
                long now = Now();
                return Task.FromResult(new DirectSendAuthority(aliceChain, bobChain,
                    IdentityAndFreshnessTests.SignedProof(aliceChain, now),
                    IdentityAndFreshnessTests.SignedProof(bobChain, now)));
            }

            using var aliceVault = EncryptedVault.OpenOrCreate(alicePath, aliceKey);
            using var bobVault = EncryptedVault.OpenOrCreate(bobPath, bobKey);
            aliceVault.SaveInitialAccount(alice, [], aliceChain);
            bobVault.SaveInitialAccount(bob, [], bobChain);
            aliceVault.UpsertContact(new StoredContact(bob.AccountId, bobChain.RecoveryPublicKey, bob.Handle,
                bob.DisplayName, FriendTrustState.Verified, bobCap, null, "Bob", null, t));
            bobVault.UpsertContact(new StoredContact(alice.AccountId, aliceChain.RecoveryPublicKey, alice.Handle,
                alice.DisplayName, FriendTrustState.Verified, aliceCap, null, "Alice", null, t));
            InstallGrant(aliceVault, alice, aliceChain, bob, bobChain, bobCap, t);
            InstallGrant(bobVault, bob, bobChain, alice, aliceChain, aliceCap, t);
            PinPeer(aliceVault, bobChain, t, bobGenesis);
            PinPeer(bobVault, aliceChain, t, aliceGenesis);
            using (var package = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                MlsCredential.Basic(bob.OwnDeviceId), bob.MlsSigningPrivateSeed, bob.MlsSigningPublicKey,
                (ulong)(t - 60), (ulong)(t + 3600)))
            using (var start = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, group,
                MlsCredential.Basic(alice.OwnDeviceId), alice.MlsSigningPrivateSeed, alice.MlsSigningPublicKey))
            using (var commit = start.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: package.KeyPackage)]))
            using (var joined = MlsGroupSession.JoinFromWelcome(commit.WelcomeBytes!, package))
            {
                aliceVault.SaveMlsGroupSession(commit.NextSession, t);
                bobVault.SaveMlsGroupSession(joined, t);
            }
            aliceVault.EnsureConversation(new StoredConversation("chat-bob", bob.AccountId, group, false, false, false, t));

            var aliceEngine = new MessagingEngine(aliceVault, relay);
            var bobEngine = new MessagingEngine(bobVault, relay);
            long PendingControlCount()
            {
                return bobVault.RunRead(conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT COUNT(*) FROM pending_message_controls;";
                    return Convert.ToInt64(cmd.ExecuteScalar());
                });
            }

            // Sealed but undispatched target: the reaction is dispatched at once
            // and the receiver defers it until the target arrives.
            var aliceProof = IdentityAndFreshnessTests.SignedProof(aliceChain, t);
            var bobProof = IdentityAndFreshnessTests.SignedProof(bobChain, t);
            var text1 = await aliceEngine.EnqueueAndSendTextAsync("chat-bob", group, bob.AccountId,
                aliceChain, bobChain, aliceProof, bobProof, "first", null, t, queueOnly: true);
            Assert.Equal(MessageDeliveryState.Queued, text1.State);
            Assert.Equal(0, await bobEngine.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                bobProof, aliceProof, 0, t));
            var react1 = await aliceEngine.EnqueueAndSendReactionAsync("chat-bob", group, bob.AccountId,
                aliceChain, bobChain, aliceProof, bobProof, text1.EventId, "👍", t + 1);
            Assert.Equal(MessageDeliveryState.Sent, react1.State);
            relay.DuplicateNextPull = true;
            await bobEngine.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                bobProof, aliceProof, 0, t + 1);
            Assert.Equal(1, PendingControlCount());
            Assert.DoesNotContain(bobVault.BuildWorkspaceSnapshot(true, false).Conversations
                .SelectMany(c => c.Messages), m => m.Id == text1.EventId);
            Assert.Equal(1, await aliceEngine.RetryPendingOutboxAsync(aliceChain, bobChain,
                aliceProof, bobProof, t + 2));
            Assert.Equal(1, await bobEngine.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                bobProof, aliceProof, 0, t + 2));
            var bobText1 = bobVault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages
                .Single(m => m.Id == text1.EventId);
            Assert.Equal(["👍"], bobText1.Reactions);
            Assert.Equal(0, PendingControlCount());

            // Unsealed pending target (queued offline, no event row yet): the
            // reaction must queue behind it instead of being dropped, seal and
            // resolve locally when the target seals, then dispatch on retry.
            var queued2 = aliceVault.QueuePendingTextSend(bob.AccountId, "chat-bob", "second", null, t + 3);
            Assert.NotNull(queued2);
            Assert.Equal(MessageDeliveryState.Queued, queued2!.State);
            aliceProof = IdentityAndFreshnessTests.SignedProof(aliceChain, t + 4);
            bobProof = IdentityAndFreshnessTests.SignedProof(bobChain, t + 4);
            var react2 = await aliceEngine.EnqueueAndSendReactionAsync("chat-bob", group, bob.AccountId,
                aliceChain, bobChain, aliceProof, bobProof, queued2.EventId, "❤️", t + 4);
            Assert.Equal(MessageDeliveryState.Queued, react2.State);
            Assert.False(string.IsNullOrEmpty(react2.EventId));
            Assert.Contains(aliceVault.GetPendingOutboxAttempts(bob.AccountId),
                a => a.EventId == react2.EventId);
            Assert.Equal(0, await bobEngine.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                bobProof, aliceProof, 0, t + 4));
            var pending2 = Assert.Single(aliceVault.LoadPendingTextSends("chat-bob", bob.AccountId, includeFailed: false));
            var sealed2 = await aliceEngine.EnqueueAndSendTextAsync("chat-bob", group, bob.AccountId,
                aliceChain, bobChain, aliceProof, bobProof, pending2.Body, pending2.ReplyToId, t + 5,
                existingEventId: pending2.EventId, eventCreatedAtUnixSeconds: pending2.CreatedAtUnixSeconds,
                eventLogicalSequence: pending2.LogicalSequence);
            Assert.Equal(MessageDeliveryState.Sent, sealed2.State);
            var aliceText2 = aliceVault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages
                .Single(m => m.Id == queued2.EventId);
            Assert.Equal(["❤️"], aliceText2.Reactions);
            await aliceEngine.RetryPendingOutboxAsync(aliceChain, bobChain, aliceProof, bobProof, t + 6);
            Assert.Equal(2, await bobEngine.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                bobProof, aliceProof, 0, t + 6));
            var bobText2 = bobVault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages
                .Single(m => m.Id == queued2.EventId);
            Assert.Equal(["❤️"], bobText2.Reactions);

            // Sticker sent while an earlier text is still undispatched: both are
            // sealed locally, then retry delivers each exactly once.
            var text3 = await aliceEngine.EnqueueAndSendTextAsync("chat-bob", group, bob.AccountId,
                aliceChain, bobChain, aliceProof, bobProof, "third", null, t + 7, queueOnly: true);
            Assert.Equal(MessageDeliveryState.Queued, text3.State);
            Guid stickerId = aliceVault.SaveLocalSticker("Red", png);
            Guid stickerDraft = aliceVault.StageLocalSticker(group, "chat-bob", stickerId, default);
            var stickerOutcome = await aliceEngine.SendStagedAttachmentAsync("chat-bob", group, bob.AccountId,
                stickerDraft, null, Authority, queueOnly: true);
            Assert.Equal(MessageDeliveryState.Queued, stickerOutcome.State);
            long stickerNow = Now();
            var aliceProofNow = IdentityAndFreshnessTests.SignedProof(aliceChain, stickerNow);
            var bobProofNow = IdentityAndFreshnessTests.SignedProof(bobChain, stickerNow);
            Assert.Equal(0, await bobEngine.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                bobProofNow, aliceProofNow, 0, stickerNow));
            long retryNow = Math.Max(stickerNow, t + 7);
            var aliceRetryProof = IdentityAndFreshnessTests.SignedProof(aliceChain, retryNow);
            var bobRetryProof = IdentityAndFreshnessTests.SignedProof(bobChain, retryNow);
            await aliceEngine.RetryPendingOutboxAsync(aliceChain, bobChain, aliceRetryProof, bobRetryProof, retryNow);
            Assert.True(await bobEngine.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                bobRetryProof, aliceRetryProof, 0, retryNow) >= 2);
            var bobMessages = bobVault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages;
            Assert.Equal(4, bobMessages.Count);
            var bobSticker = Assert.Single(bobMessages, m => m.Id == stickerOutcome.EventId);
            Assert.Equal(AttachmentKind.Sticker, bobSticker.Attachment?.Kind);

            // Reaction to a pending file attachment follows the same queue.
            byte[] fileBytes = RandomNumberGenerator.GetBytes(512);
            Guid fileDraft = await aliceVault.StageFileAttachmentAsync(group, "photo.png",
                new MemoryStream(fileBytes, writable: false), default, "chat-bob");
            CryptographicOperations.ZeroMemory(fileBytes);
            var queuedSticker = aliceVault.QueuePendingAttachmentSend(bob.AccountId, "chat-bob", group, fileDraft, t + 8);
            Assert.Equal(MessageDeliveryState.Queued, queuedSticker.State);
            var reactSticker = await aliceEngine.EnqueueAndSendReactionAsync("chat-bob", group, bob.AccountId,
                aliceChain, bobChain, IdentityAndFreshnessTests.SignedProof(aliceChain, t + 9),
                IdentityAndFreshnessTests.SignedProof(bobChain, t + 9), queuedSticker.EventId, "🔥", t + 9);
            Assert.Equal(MessageDeliveryState.Queued, reactSticker.State);
            var pendingSticker = Assert.Single(aliceVault.LoadPendingAttachmentSends("chat-bob", bob.AccountId, includeFailed: false));
            var sealedSticker = await aliceEngine.SendStagedAttachmentAsync("chat-bob", group, bob.AccountId,
                pendingSticker.AttachmentId, null, Authority, queueOnly: false,
                existingEventId: pendingSticker.EventId,
                eventCreatedAtUnixSeconds: pendingSticker.CreatedAtUnixSeconds,
                eventLogicalSequence: pendingSticker.LogicalSequence);
            Assert.Equal(MessageDeliveryState.Sent, sealedSticker.State);
            var aliceSticker = aliceVault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages
                .Single(m => m.Id == queuedSticker.EventId);
            Assert.Equal(["🔥"], aliceSticker.Reactions);
            long endNow = Math.Max(Now(), t + 9);
            var aliceEndProof = IdentityAndFreshnessTests.SignedProof(aliceChain, endNow);
            var bobEndProof = IdentityAndFreshnessTests.SignedProof(bobChain, endNow);
            await aliceEngine.RetryPendingOutboxAsync(aliceChain, bobChain, aliceEndProof, bobEndProof, endNow);
            Assert.True(await bobEngine.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                bobEndProof, aliceEndProof, 0, endNow) >= 1);
            var bobSticker2 = bobVault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages
                .Single(m => m.Id == queuedSticker.EventId);
            Assert.Equal(["🔥"], bobSticker2.Reactions);

            // A Failed pending target is excluded: the reaction returns the
            // existing Failed outcome and queues nothing.
            var queuedFailed = aliceVault.QueuePendingTextSend(bob.AccountId, "chat-bob", "failed target", null, t + 10);
            Assert.NotNull(queuedFailed);
            Assert.True(aliceVault.UpdatePendingTextSendState("chat-bob", queuedFailed!.EventId,
                MessageDeliveryState.Failed, "offline too long"));
            var reactFailed = await aliceEngine.EnqueueAndSendReactionAsync("chat-bob", group, bob.AccountId,
                aliceChain, bobChain, aliceEndProof, bobEndProof, queuedFailed.EventId, "👍", Math.Max(endNow, t + 11));
            Assert.Equal(MessageDeliveryState.Failed, reactFailed.State);
            Assert.Equal("", reactFailed.EventId);
            Assert.Equal("This message is no longer available.", reactFailed.ErrorMessage);
            Assert.Empty(aliceVault.GetPendingOutboxAttempts(bob.AccountId));
            Assert.Equal(0, aliceVault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM pending_message_controls WHERE target_id=$target;";
                cmd.Parameters.AddWithValue("$target", queuedFailed.EventId);
                return Convert.ToInt64(cmd.ExecuteScalar());
            }));
            long failedNow = t + 11;
            Assert.Equal(0, await bobEngine.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                IdentityAndFreshnessTests.SignedProof(bobChain, failedNow),
                IdentityAndFreshnessTests.SignedProof(aliceChain, failedNow), 0, failedNow));

            // Two reactions to the same pending target in the same second: the
            // second bumps past the deferred first and wins locally and remotely.
            var queuedTwice = aliceVault.QueuePendingTextSend(bob.AccountId, "chat-bob", "twice", null, t + 12);
            Assert.NotNull(queuedTwice);
            aliceProof = IdentityAndFreshnessTests.SignedProof(aliceChain, t + 13);
            bobProof = IdentityAndFreshnessTests.SignedProof(bobChain, t + 13);
            var reactTwice1 = await aliceEngine.EnqueueAndSendReactionAsync("chat-bob", group, bob.AccountId,
                aliceChain, bobChain, aliceProof, bobProof, queuedTwice!.EventId, "👀", t + 13);
            var reactTwice2 = await aliceEngine.EnqueueAndSendReactionAsync("chat-bob", group, bob.AccountId,
                aliceChain, bobChain, aliceProof, bobProof, queuedTwice.EventId, "🔥", t + 13);
            Assert.Equal(MessageDeliveryState.Queued, reactTwice1.State);
            Assert.Equal(MessageDeliveryState.Queued, reactTwice2.State);
            Assert.NotEqual(reactTwice1.EventId, reactTwice2.EventId);
            var pendingTwice = Assert.Single(aliceVault.LoadPendingTextSends("chat-bob", bob.AccountId, includeFailed: false));
            var sealedTwice = await aliceEngine.EnqueueAndSendTextAsync("chat-bob", group, bob.AccountId,
                aliceChain, bobChain, aliceProof, bobProof, pendingTwice.Body, pendingTwice.ReplyToId, t + 14,
                existingEventId: pendingTwice.EventId, eventCreatedAtUnixSeconds: pendingTwice.CreatedAtUnixSeconds,
                eventLogicalSequence: pendingTwice.LogicalSequence);
            Assert.Equal(MessageDeliveryState.Sent, sealedTwice.State);
            var aliceTwice = aliceVault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages
                .Single(m => m.Id == queuedTwice.EventId);
            Assert.Equal(["🔥"], aliceTwice.Reactions);
            aliceProof = IdentityAndFreshnessTests.SignedProof(aliceChain, t + 15);
            bobProof = IdentityAndFreshnessTests.SignedProof(bobChain, t + 15);
            await aliceEngine.RetryPendingOutboxAsync(aliceChain, bobChain, aliceProof, bobProof, t + 15);
            Assert.True(await bobEngine.ReceivePendingAsync("chat-alice", group, bobChain, aliceChain,
                bobProof, aliceProof, 0, t + 15) >= 1);
            var bobTwice = bobVault.BuildWorkspaceSnapshot(true, false).Conversations[0].Messages
                .Single(m => m.Id == queuedTwice.EventId);
            Assert.Equal(["🔥"], bobTwice.Reactions);

            // Changes that wait for messages that never come don't refuse a new reaction.
            aliceVault.RunWriteTransaction((conn, tx) =>
            {
                for (int i = 0; i < 64; i++)
                    Assert.True(EncryptedVault.ApplyMessageControlInTx(conn, tx, "chat-bob", $"bound-target-{i}",
                        alice.AccountId, ApplicationEventKind.Reaction, "👍", 100 + i, $"bound-{i}", t + 16, true));
            });
            var queuedBound = aliceVault.QueuePendingTextSend(bob.AccountId, "chat-bob", "bound", null, t + 17);
            Assert.NotNull(queuedBound);
            var reactBound = await aliceEngine.EnqueueAndSendReactionAsync("chat-bob", group, bob.AccountId,
                aliceChain, bobChain, IdentityAndFreshnessTests.SignedProof(aliceChain, t + 18),
                IdentityAndFreshnessTests.SignedProof(bobChain, t + 18), queuedBound!.EventId, "👍", t + 18);
            Assert.Equal(MessageDeliveryState.Queued, reactBound.State);
            Assert.NotEqual("", reactBound.EventId);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aliceKey);
            CryptographicOperations.ZeroMemory(bobKey);
            CryptographicOperations.ZeroMemory(png);
            Directory.Delete(directory.FullName, true);
        }
    }
}
