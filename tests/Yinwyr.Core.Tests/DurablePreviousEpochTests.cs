using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class DurablePreviousEpochTests
{
    private const long BaseTime = 1_800_000_000;

    private sealed class TestRelay : IRelayTransport
    {
        private readonly ConcurrentDictionary<string, List<RelayEnvelope>> queues = new();
        private readonly ConcurrentDictionary<string, bool> caps = new();
        private long seq;

        public bool LoseNextPutResponse { get; set; }
        public bool LoseNextAck { get; set; }
        public Action? OnBeforePull { get; set; }
        public List<byte[]> AckedIds { get; } = [];

        public void Register(byte[] deviceId, byte[] cap) =>
            caps[Convert.ToHexString(deviceId) + ":" + Convert.ToHexString(cap)] = true;

        public RelayEnvelope Inject(byte[] deviceId, byte[] deliveryId, byte[] ciphertext, byte[]? digest = null, long expiresAt = BaseTime + 600_000)
        {
            var list = queues.GetOrAdd(Convert.ToHexString(deviceId), _ => []);
            var env = new RelayEnvelope(
                deliveryId.ToArray(),
                Interlocked.Increment(ref seq),
                ciphertext.ToArray(),
                (digest ?? SHA384.HashData(ciphertext)).ToArray(),
                expiresAt);
            lock (list) list.Add(env);
            return env;
        }

        public List<RelayEnvelope> DrainRaw(byte[] deviceId)
        {
            var list = queues.GetOrAdd(Convert.ToHexString(deviceId), _ => []);
            lock (list)
            {
                var copy = list.ToList();
                list.Clear();
                return copy;
            }
        }

        public int Count(byte[] deviceId)
        {
            if (!queues.TryGetValue(Convert.ToHexString(deviceId), out var list)) return 0;
            lock (list) return list.Count;
        }

        public Task<RelayPutResult> PutInboxAsync(byte[] destinationDeviceId, byte[] writeCapability,
            byte[] deliveryId, byte[] ciphertext, byte[] digest, long expiresAtUnixSeconds, CancellationToken ct = default)
        {
            string devKey = Convert.ToHexString(destinationDeviceId);
            if (!caps.ContainsKey(devKey + ":" + Convert.ToHexString(writeCapability)))
                return Task.FromResult(new RelayPutResult(false, false, false, null));

            var list = queues.GetOrAdd(devKey, _ => []);
            lock (list)
            {
                var existing = list.FirstOrDefault(e => e.DeliveryId.AsSpan().SequenceEqual(deliveryId));
                if (existing is not null)
                {
                    bool same = existing.Digest.AsSpan().SequenceEqual(digest);
                    return Task.FromResult(new RelayPutResult(same, !same, false, null));
                }
                list.Add(new RelayEnvelope(deliveryId.ToArray(), Interlocked.Increment(ref seq),
                    ciphertext.ToArray(), digest.ToArray(), expiresAtUnixSeconds));
            }
            if (LoseNextPutResponse)
            {
                LoseNextPutResponse = false;
                throw new HttpRequestException("Simulated lost relay response.");
            }
            return Task.FromResult(new RelayPutResult(true, false, false, null));
        }

        public Task<RelayPutResult> PutSiblingInboxAsync(byte[] destinationDeviceId, byte[] writeCapability,
            byte[] deliveryId, byte[] ciphertext, byte[] digest, long expiresAtUnixSeconds, CancellationToken ct = default) =>
            PutInboxAsync(destinationDeviceId, writeCapability, deliveryId, ciphertext, digest, expiresAtUnixSeconds, ct);

        public Task<IReadOnlyList<RelayEnvelope>> PullInboxAsync(byte[] deviceId, long afterSequence, int limit, CancellationToken ct = default)
        {
            var hook = OnBeforePull;
            OnBeforePull = null;
            hook?.Invoke();

            if (!queues.TryGetValue(Convert.ToHexString(deviceId), out var list))
                return Task.FromResult<IReadOnlyList<RelayEnvelope>>([]);
            lock (list)
                return Task.FromResult<IReadOnlyList<RelayEnvelope>>(
                    list.Where(e => e.Sequence > afterSequence).OrderBy(e => e.Sequence).Take(limit).ToList());
        }

        public Task AckInboxAsync(byte[] deviceId, IReadOnlyList<byte[]> deliveryIds, CancellationToken ct = default)
        {
            lock (AckedIds)
                foreach (var id in deliveryIds) AckedIds.Add(id.ToArray());
            if (LoseNextAck)
            {
                LoseNextAck = false;
                return Task.CompletedTask;
            }
            if (!queues.TryGetValue(Convert.ToHexString(deviceId), out var list))
                return Task.CompletedTask;
            lock (list)
                list.RemoveAll(e => deliveryIds.Any(id => id.AsSpan().SequenceEqual(e.DeliveryId)));
            return Task.CompletedTask;
        }
    }

    private sealed class Persona : IDisposable
    {
        public byte[] RecoveryPriv { get; }
        public byte[] RecoveryPub { get; }
        public byte[] AdminPriv { get; private set; }
        public byte[] AdminPub { get; private set; }
        public StoredAccountState Account { get; }
        public List<byte[]> Log { get; } = [];
        public ControlChainState Chain { get; private set; }
        public byte[] Fingerprint => RecoveryKeyCodec.ComputeRootFingerprint(RecoveryPub);

        public Persona(string handle, long now = BaseTime)
        {
            (RecoveryPriv, RecoveryPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            (AdminPriv, AdminPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (mlsPriv, mlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (archPriv, archPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            byte[] svcPub = RandomNumberGenerator.GetBytes(65);
            svcPub[0] = 0x04;
            byte[] acctId = RandomNumberGenerator.GetBytes(32);
            byte[] devId = RandomNumberGenerator.GetBytes(16);
            var dev = new DeviceIdentityRecord(devId, "Primary", svcPub, mlsPub, archPub, now);
            byte[] genesis = ControlRecordCodec.SignGenesis(RecoveryPriv, RecoveryPub, acctId, AdminPub, handle, dev, now);
            Log.Add(genesis);
            Chain = ControlChainState.ReplayLog(Log);
            Account = new StoredAccountState(
                acctId, handle, handle, devId, true,
                RandomNumberGenerator.GetBytes(32), svcPub, mlsPriv, mlsPub, archPriv, archPub,
                null, Chain.HeadDigest, 1, 0, 0, now, false, false);
        }

        public StoredAccountState AddDevice(string label, long now)
        {
            var (mlsPriv, mlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (archPriv, archPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            byte[] svcPub = RandomNumberGenerator.GetBytes(65);
            svcPub[0] = 0x04;
            byte[] devId = RandomNumberGenerator.GetBytes(16);
            var dev = new DeviceIdentityRecord(devId, label, svcPub, mlsPub, archPub, now);
            var payload = new ControlPayload(
                ControlRecordCodec.CurrentSchemaVersion, ControlRecordType.AddDevice,
                Chain.AccountId, Chain.RecoveryGeneration, Chain.Sequence + 1, Chain.HeadDigest,
                Chain.ProtocolFloor, Chain.RecoveryPublicKey, Chain.AdminPublicKey, Chain.Handle,
                dev, null, null, null, null, null, null, now, SHA256.HashData(RandomNumberGenerator.GetBytes(32)));
            byte[] rec = ControlRecordCodec.SignAdminAction(AdminPriv, payload);
            Log.Add(rec);
            Chain = ControlChainState.ReplayLog(Log);
            return new StoredAccountState(
                Chain.AccountId, Chain.Handle, Chain.Handle, devId, false,
                RandomNumberGenerator.GetBytes(32), svcPub, mlsPriv, mlsPub, archPriv, archPub,
                null, Chain.HeadDigest, Chain.RecoveryGeneration, Chain.Sequence, Chain.DeletionFloor, now, false, false);
        }

        public byte[] RevokeDevice(byte[] deviceId, long now)
        {
            var payload = new ControlPayload(
                ControlRecordCodec.CurrentSchemaVersion, ControlRecordType.RevokeDevice,
                Chain.AccountId, Chain.RecoveryGeneration, Chain.Sequence + 1, Chain.HeadDigest,
                Chain.ProtocolFloor, Chain.RecoveryPublicKey, Chain.AdminPublicKey, Chain.Handle,
                null, deviceId, null, null, null, null, null, now);
            byte[] rec = ControlRecordCodec.SignAdminAction(AdminPriv, payload);
            Log.Add(rec);
            Chain = ControlChainState.ReplayLog(Log);
            return rec;
        }

        public void Rename(string newHandle, long now)
        {
            var payload = new ControlPayload(
                ControlRecordCodec.CurrentSchemaVersion, ControlRecordType.RenameHandle,
                Chain.AccountId, Chain.RecoveryGeneration, Chain.Sequence + 1, Chain.HeadDigest,
                Chain.ProtocolFloor, Chain.RecoveryPublicKey, Chain.AdminPublicKey, newHandle,
                null, null, null, null, null, null, null, now);
            Log.Add(ControlRecordCodec.SignAdminAction(AdminPriv, payload));
            Chain = ControlChainState.ReplayLog(Log);
        }

        public void Recover(long now)
        {
            var (newAdminPriv, newAdminPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (_, mlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (_, archPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            byte[] svcPub = RandomNumberGenerator.GetBytes(65);
            svcPub[0] = 0x04;
            var replacement = new DeviceIdentityRecord(RandomNumberGenerator.GetBytes(16), "Recovered", svcPub, mlsPub, archPub, now);
            byte[] reset = ControlRecordCodec.SignRecoveryReset(
                RecoveryPriv, RecoveryPub, Chain.AccountId, Chain.RecoveryGeneration + 1,
                Chain.HeadDigest, newAdminPub, Chain.Handle, replacement, Math.Max(Chain.DeletionFloor, Chain.SyncGeneration) + 1, now);
            CryptographicOperations.ZeroMemory(AdminPriv);
            AdminPriv = newAdminPriv;
            AdminPub = newAdminPub;
            Log.Add(reset);
            Chain = ControlChainState.ReplayLog(Log);
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(RecoveryPriv);
            CryptographicOperations.ZeroMemory(AdminPriv);
        }
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("yinwyr-prev-").FullName;
        public string File(string name) => System.IO.Path.Combine(Path, name);
        public void Dispose()
        {
            if (Directory.Exists(Path)) Directory.Delete(Path, recursive: true);
        }
    }

    private static FreshnessDecision Proof(ControlChainState chain, long witnessTs, long? localNow = null)
    {
        var (key, pub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        try
        {
            byte[] nonce = RandomNumberGenerator.GetBytes(16);
            var body = new WitnessHeadCommitment(chain.AccountId, chain.RecoveryGeneration, chain.Sequence,
                chain.HeadDigest, chain.DeletionFloor, null, nonce, witnessTs, []);
            byte[] sig = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, key,
                FreshnessEvaluator.EncodeWitnessCommitmentBody(body));
            return FreshnessEvaluator.Evaluate(chain, body with { WitnessSignature = sig },
                nonce, pub, localNow ?? witnessTs, witnessTs, chain.DeletionFloor);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void InstallGrant(EncryptedVault vault, StoredAccountState own, ControlChainState ownChain,
        StoredAccountState issuer, ControlChainState issuerChain, byte[] cap, long now)
    {
        byte[] signed = MailboxCapabilityGrant.Sign(issuer.MlsSigningPrivateSeed,
            new MailboxCapabilityGrant(issuer.AccountId, issuer.OwnDeviceId, own.AccountId,
                RandomNumberGenerator.GetBytes(16), 1, issuerChain.RecoveryGeneration, cap, ownChain.RecoveryGeneration));
        try
        {
            vault.ApplyVerifiedMailboxGrant(signed, ownChain, issuerChain,
                Proof(ownChain, now), Proof(issuerChain, now), now);
        }
        finally { CryptographicOperations.ZeroMemory(signed); }
    }

    private static (byte[] GroupId, byte[] AliceCap, byte[] BobCap) SetupDirectPair(
        EncryptedVault aliceVault, Persona alice,
        EncryptedVault bobVault, Persona bob,
        TestRelay relay, long now = BaseTime, bool initAccounts = true, bool createConversations = true)
    {
        if (initAccounts)
        {
            aliceVault.SaveInitialAccount(alice.Account, alice.Log, alice.Chain);
            bobVault.SaveInitialAccount(bob.Account, bob.Log, bob.Chain);
        }
        Assert.True(aliceVault.SaveWitnessedPeerDirectory(bob.Fingerprint, bob.Log, Proof(bob.Chain, now), now, allowNewPin: true));
        Assert.True(bobVault.SaveWitnessedPeerDirectory(alice.Fingerprint, alice.Log, Proof(alice.Chain, now), now, allowNewPin: true));

        byte[] aliceCap = RandomNumberGenerator.GetBytes(32);
        byte[] bobCap = RandomNumberGenerator.GetBytes(32);
        relay.Register(alice.Account.OwnDeviceId, aliceCap);
        relay.Register(bob.Account.OwnDeviceId, bobCap);
        InstallGrant(aliceVault, alice.Account, alice.Chain, bob.Account, bob.Chain, bobCap, now);
        InstallGrant(bobVault, bob.Account, bob.Chain, alice.Account, alice.Chain, aliceCap, now);

        byte[] gid = PairingCeremony.DeriveCanonicalDirectGroupId(
            alice.Account.AccountId, bob.Account.AccountId, alice.Chain.RecoveryGeneration, bob.Chain.RecoveryGeneration);
        using var bobKp = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
            MlsCredential.Basic(bob.Account.OwnDeviceId), bob.Account.MlsSigningPrivateSeed, bob.Account.MlsSigningPublicKey,
            (ulong)now, (ulong)(now + 1_000_000));
        using var g0 = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, gid,
            MlsCredential.Basic(alice.Account.OwnDeviceId), alice.Account.MlsSigningPrivateSeed, alice.Account.MlsSigningPublicKey);
        using var add = g0.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: bobKp.KeyPackage)], forcePath: true);
        using var bobG1 = MlsGroupSession.JoinFromWelcome(add.WelcomeBytes!, bobKp);

        aliceVault.SaveMlsGroupSession(add.NextSession, now);
        bobVault.SaveMlsGroupSession(bobG1, now);
        if (createConversations)
        {
            string chatId = Convert.ToHexString(gid);
            aliceVault.EnsureConversation(new StoredConversation(chatId, bob.Account.AccountId, gid, false, false, false, now));
            bobVault.EnsureConversation(new StoredConversation(chatId, alice.Account.AccountId, gid, false, false, false, now));
        }
        return (gid, aliceCap, bobCap);
    }

    private static OrderedCommit AdvanceBothOrdered(
        EncryptedVault aliceVault, Persona alice,
        EncryptedVault bobVault, Persona bob,
        byte[] gid, long now)
    {
        using var aliceParent = aliceVault.LoadMlsGroupSession(gid)!;
        using var commit = aliceParent.CreateCommit([], forcePath: true, nowUnixSeconds: (ulong)now);
        var winner = OrderedCommit.Create(commit.CommitPrivateMessageBytes);
        aliceVault.CommitOrderedAdvance(aliceParent, commit.NextSession, alice.Chain, bob.Chain,
            winner, Proof(alice.Chain, now), Proof(bob.Chain, now), now);

        using var bobParent = bobVault.LoadMlsGroupSession(gid)!;
        using var bobNext = bobParent.ProcessCommit(bobParent.OpenPrivateMessage(winner.Bytes), nowUnixSeconds: (ulong)now);
        bobVault.CommitOrderedAdvance(bobParent, bobNext, bob.Chain, alice.Chain,
            winner, Proof(bob.Chain, now), Proof(alice.Chain, now), now);
        return winner;
    }

    private static byte[]? ReadBlob(EncryptedVault vault, string table, byte[] gid) =>
        vault.RunRead(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT state_blob FROM {table} WHERE group_id_hex = $g;";
            cmd.Parameters.AddWithValue("$g", Convert.ToHexString(gid));
            return cmd.ExecuteScalar() as byte[];
        });

    private static string? ReadDedupStatus(EncryptedVault vault, byte[] deliveryId) =>
        vault.RunRead(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = "SELECT status FROM delivery_dedup WHERE delivery_id_hex = $d;";
            cmd.Parameters.AddWithValue("$d", Convert.ToHexString(deliveryId));
            return cmd.ExecuteScalar() as string;
        });

    private static long CountRows(EncryptedVault vault, string sql) =>
        vault.RunRead(c =>
        {
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            return Convert.ToInt64(cmd.ExecuteScalar());
        });

    private static void ExecSql(EncryptedVault vault, string sql) =>
        vault.RunWriteTransaction((c, tx) =>
        {
            using var cmd = c.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        });

    private static byte[] EncodeRawAppEvent(string eventId, byte[] gid, byte[] accountId, byte[] deviceId,
        long seq, long rawKind, string body, long createdAt)
    {
        var entries = new (byte[], byte[])[]
        {
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeText(eventId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(gid)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeBytes(accountId)),
            (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeBytes(deviceId)),
            (CborCanonicalWriter.EncodeInt(5), CborCanonicalWriter.EncodeInt(seq)),
            (CborCanonicalWriter.EncodeInt(6), CborCanonicalWriter.EncodeInt(rawKind)),
            (CborCanonicalWriter.EncodeInt(7), CborCanonicalWriter.EncodeText(body)),
            (CborCanonicalWriter.EncodeInt(9), CborCanonicalWriter.EncodeInt(createdAt)),
        };
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap(entries);
        return w.ToArray();
    }

    // Rewrites either the signing key or the secret tree inside an exported snapshot for adversarial tests.
    private static byte[] RewriteSnapshot(byte[] snapshot, byte[]? replacementSigPriv = null,
        Action<MlsCipherSuite, SecretTree>? mutateSecretTree = null, byte[]? legacyParentKey = null)
    {
        var r = new TlsReader(snapshot);
        ushort suiteId = r.ReadUint16();
        byte policy = r.ReadUint8();
        var suite = MlsCipherSuite.FromId(suiteId, allowControlSuites: policy == (byte)MlsSecurityPolicy.RfcVectorConformance);
        uint ownLeaf = r.ReadUint32();
        var ctx = r.ReadVector(65_536);
        var tree = r.ReadVector(4_194_304);
        var sigPriv = r.ReadVector(1024);
        var initSec = r.ReadVector(128);
        var interim = r.ReadVector(128);
        var senderData = r.ReadVector(128);
        var confKey = r.ReadVector(128);
        var memKey = r.ReadVector(128);
        var expSec = r.ReadVector(128);
        var resPsk = r.ReadVector(128);
        var auth = r.ReadVector(128);
        var stBytes = r.ReadVector(1_048_576);
        var tail = r.RemainingSpan;

        byte[] newStBytes;
        if (mutateSecretTree is not null)
        {
            using var st = SecretTree.DeserializeState(suite, stBytes);
            mutateSecretTree(suite, st);
            newStBytes = st.SerializeState();
        }
        else
        {
            newStBytes = stBytes.ToArray();
        }

        using var w = new TlsWriter(snapshot.Length + 1024);
        w.WriteUint16(suiteId);
        w.WriteUint8(policy);
        w.WriteUint32(ownLeaf);
        w.WriteVector(ctx);
        w.WriteVector(tree);
        w.WriteVector(replacementSigPriv ?? sigPriv);
        w.WriteVector(initSec);
        w.WriteVector(interim);
        w.WriteVector(senderData);
        w.WriteVector(confKey);
        w.WriteVector(memKey);
        w.WriteVector(expSec);
        w.WriteVector(resPsk);
        w.WriteVector(auth);
        w.WriteVector(newStBytes);
        if (legacyParentKey is null)
        {
            w.WriteBytes(tail);
        }
        else
        {
            var nodes = new TlsReader(tail);
            uint count = nodes.ReadUint32();
            w.WriteUint32(count + 1);
            // Node 3 is the old root of a four-leaf tree, outside the current two-leaf tree.
            w.WriteUint32(3);
            w.WriteVector(legacyParentKey);
            w.WriteBytes(nodes.RemainingSpan);
        }
        return w.ToArray();
    }

    private static List<byte[]> ExtractForbiddenParentSecrets(byte[] parentSnapshot)
    {
        var r = new TlsReader(parentSnapshot);
        ushort suiteId = r.ReadUint16();
        _ = r.ReadUint8();
        var suite = MlsCipherSuite.FromId(suiteId, allowControlSuites: false);
        uint ownLeaf = r.ReadUint32();
        _ = r.ReadVector(65_536);
        _ = r.ReadVector(4_194_304);
        var forbidden = new List<byte[]>
        {
            r.ReadVector(1024).ToArray(), // leafSignaturePrivateKey
            r.ReadVector(128).ToArray(),  // initSecret
        };
        _ = r.ReadVector(128); // interimTranscriptHash (public)
        _ = r.ReadVector(128); // senderDataSecret (required for MLSSenderData)
        forbidden.Add(r.ReadVector(128).ToArray()); // confirmationKey
        forbidden.Add(r.ReadVector(128).ToArray()); // membershipKey
        forbidden.Add(r.ReadVector(128).ToArray()); // exporterSecret
        forbidden.Add(r.ReadVector(128).ToArray()); // resumptionPsk
        forbidden.Add(r.ReadVector(128).ToArray()); // epochAuthenticator
        using var st = SecretTree.DeserializeState(suite, r.ReadVector(1_048_576));
        for (uint i = 0; i < (uint)st.LeafCount; i++)
        {
            forbidden.Add(st.GetChain(i, ContentType.Proposal).ExportState().ChainSecret);
            if (i == ownLeaf)
                forbidden.Add(st.GetChain(i, ContentType.Application).ExportState().ChainSecret);
        }
        uint nodeCount = r.ReadUint32();
        for (uint i = 0; i < nodeCount; i++)
        {
            _ = r.ReadUint32();
            forbidden.Add(r.ReadVector(256).ToArray());
        }
        return forbidden;
    }

    [Fact]
    public async Task DelayedReceive_AcrossVaultReopen_OutOfOrder_SealsCurrentEpochReceipt_AndExcludesForbiddenSecrets()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        using var bob = new Persona("bob");
        var relay = new TestRelay();
        byte[] aKey = RandomNumberGenerator.GetBytes(32);
        byte[] bKey = RandomNumberGenerator.GetBytes(32);
        string aPath = dir.File("alice.vault");
        string bPath = dir.File("bob.vault");
        byte[] gid;
        string chatId;
        List<RelayEnvelope> delayed;
        string queuedEventId, uncertainEventId;

        using (var av = EncryptedVault.OpenOrCreate(aPath, aKey))
        using (var bv = EncryptedVault.OpenOrCreate(bPath, bKey))
        {
            (gid, _, _) = SetupDirectPair(av, alice, bv, bob, relay);
            chatId = Convert.ToHexString(gid);
            var ae = new MessagingEngine(av, relay);
            var ap = Proof(alice.Chain, BaseTime);
            var bp = Proof(bob.Chain, BaseTime);

            Assert.Equal(MessageDeliveryState.Sent, (await ae.EnqueueAndSendTextAsync(chatId, gid, bob.Account.AccountId, alice.Chain, bob.Chain, ap, bp, "m0", null, BaseTime)).State);
            Assert.Equal(MessageDeliveryState.Sent, (await ae.EnqueueAndSendTextAsync(chatId, gid, bob.Account.AccountId, alice.Chain, bob.Chain, ap, bp, "m1", null, BaseTime + 1)).State);
            Assert.Equal(MessageDeliveryState.Sent, (await ae.EnqueueAndSendTextAsync(chatId, gid, bob.Account.AccountId, alice.Chain, bob.Chain, ap, bp, "m2", null, BaseTime + 2)).State);

            relay.LoseNextPutResponse = true;
            var unc = await ae.EnqueueAndSendTextAsync(chatId, gid, bob.Account.AccountId, alice.Chain, bob.Chain, ap, bp, "m3-uncertain", null, BaseTime + 3);
            Assert.Equal(MessageDeliveryState.Uncertain, unc.State);
            uncertainEventId = unc.EventId;

            var q = await ae.EnqueueAndSendTextAsync(chatId, gid, bob.Account.AccountId, alice.Chain, bob.Chain, ap, bp, "m4-queued", null, BaseTime + 4, queueOnly: true);
            Assert.Equal(MessageDeliveryState.Queued, q.State);
            queuedEventId = q.EventId;

            delayed = relay.DrainRaw(bob.Account.OwnDeviceId);
            Assert.Equal(4, delayed.Count);

            byte[] bobParentSnapshot = ReadBlob(bv, "mls_groups", gid)!;
            AdvanceBothOrdered(av, alice, bv, bob, gid, BaseTime + 10);

            // Verify retained state excludes all forbidden secrets and is much smaller than a full snapshot.
            byte[] retained = ReadBlob(bv, "mls_previous_epochs", gid)!;
            Assert.NotNull(retained);
            Assert.True(retained.Length < bobParentSnapshot.Length / 2);
            foreach (byte[] secret in ExtractForbiddenParentSecrets(bobParentSnapshot))
            {
                Assert.True(secret.Length >= 16);
                Assert.Equal(-1, retained.AsSpan().IndexOf(secret));
            }

            // Old-epoch queued outbox expires; uncertain remains uncertain; nothing is re-released.
            var aMsgs = av.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages;
            Assert.Equal(MessageDeliveryState.Expired, aMsgs.Single(m => m.Id == queuedEventId).Delivery);
            Assert.Equal(MessageDeliveryState.Uncertain, aMsgs.Single(m => m.Id == uncertainEventId).Delivery);
            Assert.Empty(av.GetPendingOutboxAttempts());

            // A late non-terminal dispatch outcome cannot resurrect an expired/uncertain old-epoch attempt.
            string uncAttemptId = av.RunRead(c =>
            {
                using var cmd = c.CreateCommand();
                cmd.CommandText = "SELECT attempt_id FROM outbox_attempts WHERE event_id = $e;";
                cmd.Parameters.AddWithValue("$e", uncertainEventId);
                return (string)cmd.ExecuteScalar()!;
            });
            av.UpdateOutboxAndDeliveryState(uncAttemptId, uncertainEventId, "Sealed", MessageDeliveryState.Queued, 2, BaseTime + 20);
            av.UpdateOutboxAndDeliveryState(uncAttemptId, uncertainEventId, "Expired", MessageDeliveryState.Expired, 2, BaseTime + 20);
            Assert.Empty(av.GetPendingOutboxAttempts());
            Assert.Equal(MessageDeliveryState.Uncertain,
                av.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages.Single(m => m.Id == uncertainEventId).Delivery);
        }

        // Reopen Bob and deliver m2 first (skipping m0 and m1).
        relay.Inject(bob.Account.OwnDeviceId, delayed[2].DeliveryId, delayed[2].Ciphertext);
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            var be = new MessagingEngine(bv, relay);
            var drain = await be.ReceiveInboxAsync(bob.Chain,
                [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, BaseTime + 20))],
                Proof(bob.Chain, BaseTime + 20), BaseTime + 20);
            Assert.Equal(1, drain.ProcessedCount);
            Assert.Equal(1, drain.GapCount);
            Assert.Equal(2, bv.GetGroupSavedReceiveKeyCount(gid));
            Assert.Equal(2, bv.GetTotalSavedReceiveKeyCount());

            var gap = Assert.Single(bv.GetReceiveGaps(gid));
            Assert.Equal(ReceiveGapKind.MissingGenerations, gap.Kind);
            Assert.Equal(1UL, gap.Epoch);
            Assert.Equal(0u, gap.FromGeneration);
            Assert.Equal(1u, gap.ToGeneration);
            Assert.Equal(2, gap.MissingCount);
            Assert.True(gap.IsAuthenticated);
            Assert.False(gap.RequiresRejoin);

            // Receipt must be sealed under the current epoch (2), never epoch 1.
            var receiptAttempt = Assert.Single(bv.GetPendingOutboxAttempts());
            Assert.True(PrivateMessage.TryPeekGroupId(receiptAttempt.SealedBytes, out _, out ulong receiptEpoch));
            Assert.Equal(2UL, receiptEpoch);
            Assert.Equal("ok", bv.VerifyIntegrity());
        }

        // Reopen Bob again and deliver m0, m1, and m3-uncertain, plus a fresh epoch-2 message.
        relay.Inject(bob.Account.OwnDeviceId, delayed[0].DeliveryId, delayed[0].Ciphertext);
        relay.Inject(bob.Account.OwnDeviceId, delayed[1].DeliveryId, delayed[1].Ciphertext);
        relay.Inject(bob.Account.OwnDeviceId, delayed[3].DeliveryId, delayed[3].Ciphertext);
        using (var av = EncryptedVault.OpenExisting(aPath, aKey))
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            long t = BaseTime + 30;
            var ae = new MessagingEngine(av, relay);
            var be = new MessagingEngine(bv, relay);
            Assert.Equal(MessageDeliveryState.Sent, (await ae.EnqueueAndSendTextAsync(chatId, gid, bob.Account.AccountId,
                alice.Chain, bob.Chain, Proof(alice.Chain, t), Proof(bob.Chain, t), "fresh-e2", null, t)).State);

            Assert.Equal(4, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
                Proof(bob.Chain, t), Proof(alice.Chain, t), 0, t));
            Assert.Equal(0, bv.GetGroupSavedReceiveKeyCount(gid));
            Assert.Empty(bv.GetReceiveGaps(gid, includeResolved: false));
            Assert.Contains(bv.GetReceiveGaps(gid, includeResolved: true), g => g.Kind == ReceiveGapKind.MissingGenerations && g.IsResolved);

            var bobBodies = bv.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages.Select(m => m.Body).ToArray();
            Assert.Equal(["m0", "m1", "m2", "m3-uncertain", "fresh-e2"], bobBodies);

            // Dispatch all 5 epoch-2 receipts to Alice; all 5 (including previously uncertain m3) become Delivered.
            Assert.Equal(5, await be.RetryPendingOutboxAsync(bob.Chain, alice.Chain, Proof(bob.Chain, t), Proof(alice.Chain, t), t));
            Assert.Equal(5, await ae.ReceivePendingAsync(chatId, gid, alice.Chain, bob.Chain, Proof(alice.Chain, t), Proof(bob.Chain, t), 0, t));
            var aMsgs = av.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages;
            Assert.Equal(MessageDeliveryState.Delivered, aMsgs.Single(m => m.Body == "m0").Delivery);
            Assert.Equal(MessageDeliveryState.Delivered, aMsgs.Single(m => m.Body == "m2").Delivery);
            Assert.Equal(MessageDeliveryState.Delivered, aMsgs.Single(m => m.Id == uncertainEventId).Delivery);
            Assert.Equal(MessageDeliveryState.Delivered, aMsgs.Single(m => m.Body == "fresh-e2").Delivery);
            Assert.Equal(MessageDeliveryState.Expired, aMsgs.Single(m => m.Id == queuedEventId).Delivery);
            int deliveredWithSealedBytes = av.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM outbox_attempts WHERE status='Delivered' AND length(sealed_bytes) > 0;";
                return Convert.ToInt32(cmd.ExecuteScalar());
            });
            Assert.Equal(0, deliveredWithSealedBytes);
        }
    }

    [Fact]
    public async Task Replay_SameAndDifferentDeliveryIds_And_TamperingOrInvalidSignature_DoNotConsumeKeys()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        using var bob = new Persona("bob");
        var relay = new TestRelay();
        byte[] aKey = RandomNumberGenerator.GetBytes(32);
        byte[] bKey = RandomNumberGenerator.GetBytes(32);
        string bPath = dir.File("bob.vault");
        byte[] gid;
        string chatId;
        byte[] genuine0, genuine1, invalidSig0, bobReflected, oldProposal, oldCommit;

        using (var av = EncryptedVault.OpenOrCreate(dir.File("alice.vault"), aKey))
        using (var bv = EncryptedVault.OpenOrCreate(bPath, bKey))
        {
            (gid, _, _) = SetupDirectPair(av, alice, bv, bob, relay);
            chatId = Convert.ToHexString(gid);

            using (var aSess = av.LoadMlsGroupSession(gid)!)
            {
                byte[] aSnap = aSess.ExportSnapshot();
                var (wrongPriv, _) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
                using var forgedSigner = MlsGroupSession.ImportSnapshot(RewriteSnapshot(aSnap, replacementSigPriv: wrongPriv));
                var evt0 = new AuthenticatedAppEvent("evt-0", gid, alice.Account.AccountId, alice.Account.OwnDeviceId,
                    1, ApplicationEventKind.TextMessage, "genuine-0", null, BaseTime, null, null);
                invalidSig0 = forgedSigner.SealBucketedApplicationMessage(evt0.Encode());
                genuine0 = aSess.SealBucketedApplicationMessage(evt0.Encode());

                var evt1 = evt0 with { EventId = "evt-1", LogicalSequence = 2, BodyText = "genuine-1" };
                genuine1 = aSess.SealBucketedApplicationMessage(evt1.Encode());

                using var propClone = MlsGroupSession.ImportSnapshot(aSnap);
                oldProposal = propClone.SealProposalMessage(new Proposal(ProposalType.Remove, RemoveLeaf: 1));
                using var commitClone = MlsGroupSession.ImportSnapshot(aSnap);
                using var c = commitClone.CreateCommit([], forcePath: true);
                oldCommit = c.CommitPrivateMessageBytes;
                av.SaveMlsGroupSession(aSess, BaseTime);
            }

            using (var bSess = bv.LoadMlsGroupSession(gid)!)
            {
                var selfEvt = new AuthenticatedAppEvent("self-0", gid, bob.Account.AccountId, bob.Account.OwnDeviceId,
                    1, ApplicationEventKind.TextMessage, "reflected", null, BaseTime, null, null);
                bobReflected = bSess.SealBucketedApplicationMessage(selfEvt.Encode());
                bv.SaveMlsGroupSession(bSess, BaseTime);
            }

            AdvanceBothOrdered(av, alice, bv, bob, gid, BaseTime + 10);
        }

        byte[] idBadDigest = RandomNumberGenerator.GetBytes(16);
        byte[] idTamperedCt = RandomNumberGenerator.GetBytes(16);
        byte[] idTamperedSample = RandomNumberGenerator.GetBytes(16);
        byte[] idBadSig = RandomNumberGenerator.GetBytes(16);
        byte[] idSelf = RandomNumberGenerator.GetBytes(16);
        byte[] idProp = RandomNumberGenerator.GetBytes(16);
        byte[] idCommit = RandomNumberGenerator.GetBytes(16);

        byte[] tamperedTail = genuine0.ToArray();
        tamperedTail[^1] ^= 0x01;
        byte[] tamperedMid = genuine0.ToArray();
        tamperedMid[50] ^= 0x80;

        relay.Inject(bob.Account.OwnDeviceId, idBadDigest, tamperedTail, SHA384.HashData(genuine0));
        relay.Inject(bob.Account.OwnDeviceId, idTamperedCt, tamperedTail);
        relay.Inject(bob.Account.OwnDeviceId, idTamperedSample, tamperedMid);
        relay.Inject(bob.Account.OwnDeviceId, idBadSig, invalidSig0);
        relay.Inject(bob.Account.OwnDeviceId, idSelf, bobReflected);
        relay.Inject(bob.Account.OwnDeviceId, idProp, oldProposal);
        relay.Inject(bob.Account.OwnDeviceId, idCommit, oldCommit);

        byte[] idGenuine0 = RandomNumberGenerator.GetBytes(16);
        byte[] prevAfterAccept;
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            byte[] prevBefore = ReadBlob(bv, "mls_previous_epochs", gid)!;
            byte[] activeBefore = ReadBlob(bv, "mls_groups", gid)!;
            long t = BaseTime + 20;
            var be = new MessagingEngine(bv, relay);
            var drain = await be.ReceiveInboxAsync(bob.Chain,
                [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, t))],
                Proof(bob.Chain, t), t);
            Assert.Equal(0, drain.ProcessedCount);
            Assert.Equal(7, drain.QuarantinedCount);
            Assert.Equal(prevBefore, ReadBlob(bv, "mls_previous_epochs", gid));
            Assert.Equal(activeBefore, ReadBlob(bv, "mls_groups", gid));
            Assert.Equal("corrupt_digest", ReadDedupStatus(bv, idBadDigest));
            Assert.Equal("unreadable_mls", ReadDedupStatus(bv, idTamperedCt));
            Assert.Equal("unreadable_mls", ReadDedupStatus(bv, idTamperedSample));
            Assert.Equal("unreadable_mls", ReadDedupStatus(bv, idBadSig));
            Assert.Equal("unreadable_mls", ReadDedupStatus(bv, idSelf));
            Assert.Equal("old_epoch_handshake", ReadDedupStatus(bv, idProp));
            Assert.Equal("old_epoch_handshake", ReadDedupStatus(bv, idCommit));
            Assert.Empty(bv.GetPendingOutboxAttempts());

            // Genuine generation 0 must still decrypt cleanly because no invalid input consumed it.
            relay.Inject(bob.Account.OwnDeviceId, idGenuine0, genuine0);
            Assert.Equal(1, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
                Proof(bob.Chain, t), Proof(alice.Chain, t), 0, t));
            prevAfterAccept = ReadBlob(bv, "mls_previous_epochs", gid)!;
            Assert.NotEqual(prevBefore, prevAfterAccept);
            Assert.Single(bv.GetPendingOutboxAttempts());
        }

        // Reopen and replay with same delivery ID, conflicting same delivery ID, and a new delivery ID.
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            long t = BaseTime + 30;
            var be = new MessagingEngine(bv, relay);
            byte[] idReplayNew = RandomNumberGenerator.GetBytes(16);
            relay.Inject(bob.Account.OwnDeviceId, idGenuine0, genuine0);
            relay.Inject(bob.Account.OwnDeviceId, idGenuine0, genuine1); // same ID, different digest
            relay.Inject(bob.Account.OwnDeviceId, idReplayNew, genuine0); // new ID, already consumed gen 0

            var drain = await be.ReceiveInboxAsync(bob.Chain,
                [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, t))],
                Proof(bob.Chain, t), t);
            Assert.Equal(0, drain.ProcessedCount);
            Assert.Equal(2, drain.QuarantinedCount);
            Assert.Equal("processed", ReadDedupStatus(bv, idGenuine0));
            Assert.Equal("replayed_mls", ReadDedupStatus(bv, idReplayNew));
            Assert.Equal(prevAfterAccept, ReadBlob(bv, "mls_previous_epochs", gid));
            Assert.Single(bv.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages);
            Assert.Single(bv.GetPendingOutboxAttempts());
            Assert.Equal(0, relay.Count(bob.Account.OwnDeviceId));

            ExecSql(bv, $"""
                WITH RECURSIVE ids(n) AS (
                    SELECT 1 UNION ALL SELECT n + 1 FROM ids WHERE n < {EncryptedVault.MaxDeliveryDedupEntries}
                )
                INSERT INTO delivery_dedup(delivery_id_hex, group_id_hex, received_at)
                SELECT 'fixture-' || n, '', 0 FROM ids;
                """);
            bv.RecordQuarantinedEnvelope(RandomNumberGenerator.GetBytes(16), null, new byte[48], 1, "fixture", t);
            Assert.Equal(EncryptedVault.MaxDeliveryDedupEntries, CountRows(bv, "SELECT COUNT(*) FROM delivery_dedup;"));
            Assert.Null(ReadDedupStatus(bv, idGenuine0));

            // Evicting a relay ID cannot resurrect a consumed MLS generation.
            relay.Inject(bob.Account.OwnDeviceId, idGenuine0, genuine0);
            Assert.Equal(0, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
                Proof(bob.Chain, t), Proof(alice.Chain, t), 0, t));
            Assert.Equal("replayed_mls", ReadDedupStatus(bv, idGenuine0));
            Assert.Equal(prevAfterAccept, ReadBlob(bv, "mls_previous_epochs", gid));
            Assert.Single(bv.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages);
        }
    }

    [Fact]
    public async Task AllEventVariants_And_UnsupportedEvents_FromPreviousEpoch_ConsumeKeyOnce_AndStayBounded()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        using var bob = new Persona("bob");
        var relay = new TestRelay();
        using var av = EncryptedVault.OpenOrCreate(dir.File("a.vault"), RandomNumberGenerator.GetBytes(32));
        using var bv = EncryptedVault.OpenOrCreate(dir.File("b.vault"), RandomNumberGenerator.GetBytes(32));
        var (gid, _, _) = SetupDirectPair(av, alice, bv, bob, relay);
        string chatId = Convert.ToHexString(gid);
        var ae = new MessagingEngine(av, relay);
        var be = new MessagingEngine(bv, relay);

        // Deliver two baseline messages in epoch 1; hold Bob's epoch-1 receipt for m1 until after Alice advances.
        var m1 = await ae.EnqueueAndSendTextAsync(chatId, gid, bob.Account.AccountId, alice.Chain, bob.Chain,
            Proof(alice.Chain, BaseTime), Proof(bob.Chain, BaseTime), "hello", null, BaseTime);
        var m2 = await ae.EnqueueAndSendTextAsync(chatId, gid, bob.Account.AccountId, alice.Chain, bob.Chain,
            Proof(alice.Chain, BaseTime), Proof(bob.Chain, BaseTime), "delete-me", null, BaseTime + 1);
        Assert.Equal(2, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
            Proof(bob.Chain, BaseTime), Proof(alice.Chain, BaseTime), 0, BaseTime));
        Assert.Equal(2, await be.RetryPendingOutboxAsync(bob.Chain, alice.Chain,
            Proof(bob.Chain, BaseTime), Proof(alice.Chain, BaseTime), BaseTime));
        var delayedReceipts = relay.DrainRaw(alice.Account.OwnDeviceId);
        Assert.True(bv.DeleteLocalMessage(chatId, m2.EventId, BaseTime + 2));

        // Alice seals edit, reaction, withdraw, stale edit, suppressed re-send, duplicate event_id,
        // known unsupported kind (HistoryKeyGrant), unknown kind (99), and 64-bit overflow kind in epoch 1.
        byte[] editCt, reactCt, withdrawCt, staleEditCt, suppressedCt, dupEventCt, knownUnsupCt, unknownKindCt, overflowKindCt, wrongAuthorCt;
        using (var aSess = av.LoadMlsGroupSession(gid)!)
        {
            editCt = aSess.SealBucketedApplicationMessage(new AuthenticatedAppEvent("e-edit", gid, alice.Account.AccountId,
                alice.Account.OwnDeviceId, 10, ApplicationEventKind.EditMessage, "edited", m1.EventId, BaseTime + 5, null, null).Encode());
            reactCt = aSess.SealBucketedApplicationMessage(new AuthenticatedAppEvent("e-react", gid, alice.Account.AccountId,
                alice.Account.OwnDeviceId, 11, ApplicationEventKind.Reaction, "ok", m1.EventId, BaseTime + 6, null, null).Encode());
            withdrawCt = aSess.SealBucketedApplicationMessage(new AuthenticatedAppEvent("e-wd", gid, alice.Account.AccountId,
                alice.Account.OwnDeviceId, 12, ApplicationEventKind.WithdrawMessage, "", m1.EventId, BaseTime + 7, null, null).Encode());
            staleEditCt = aSess.SealBucketedApplicationMessage(new AuthenticatedAppEvent("e-stale", gid, alice.Account.AccountId,
                alice.Account.OwnDeviceId, 13, ApplicationEventKind.EditMessage, "resurrect", m1.EventId, BaseTime + 8, null, null).Encode());
            suppressedCt = aSess.SealBucketedApplicationMessage(new AuthenticatedAppEvent(m2.EventId, gid, alice.Account.AccountId,
                alice.Account.OwnDeviceId, 14, ApplicationEventKind.TextMessage, "delete-me", null, BaseTime + 1, null, null).Encode());
            dupEventCt = aSess.SealBucketedApplicationMessage(new AuthenticatedAppEvent(m1.EventId, gid, alice.Account.AccountId,
                alice.Account.OwnDeviceId, 15, ApplicationEventKind.TextMessage, "hello", null, BaseTime, null, null).Encode());
            knownUnsupCt = aSess.SealBucketedApplicationMessage(new AuthenticatedAppEvent("e-grant", gid, alice.Account.AccountId,
                alice.Account.OwnDeviceId, 16, ApplicationEventKind.HistoryKeyGrant, "", null, BaseTime + 9, null, new byte[32]).Encode());
            unknownKindCt = aSess.SealBucketedApplicationMessage(EncodeRawAppEvent("e-99", gid, alice.Account.AccountId,
                alice.Account.OwnDeviceId, 17, 99, "future", BaseTime + 9));
            overflowKindCt = aSess.SealBucketedApplicationMessage(EncodeRawAppEvent("e-ovf", gid, alice.Account.AccountId,
                alice.Account.OwnDeviceId, 18, (long)int.MaxValue + 5, "", BaseTime + 9));
            wrongAuthorCt = aSess.SealBucketedApplicationMessage(EncodeRawAppEvent("e-mismatched", gid, bob.Account.AccountId,
                bob.Account.OwnDeviceId, 19, (int)ApplicationEventKind.TextMessage, "invalid author", BaseTime + 9));
            av.SaveMlsGroupSession(aSess, BaseTime + 9);
        }

        AdvanceBothOrdered(av, alice, bv, bob, gid, BaseTime + 10);
        long t = BaseTime + 20;

        // Delayed epoch-1 receipts delivered to Alice leave Alice's active epoch-2 snapshot untouched.
        byte[] aliceActiveBefore = ReadBlob(av, "mls_groups", gid)!;
        foreach (var rc in delayedReceipts)
            relay.Inject(alice.Account.OwnDeviceId, rc.DeliveryId, rc.Ciphertext);
        Assert.Equal(2, await ae.ReceivePendingAsync(chatId, gid, alice.Chain, bob.Chain,
            Proof(alice.Chain, t), Proof(bob.Chain, t), 0, t));
        Assert.Equal(aliceActiveBefore, ReadBlob(av, "mls_groups", gid));
        Assert.Equal(MessageDeliveryState.Delivered,
            av.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages.Single(m => m.Id == m1.EventId).Delivery);

        // Deliver non-text variants to Bob; none may alter Bob's active epoch-2 snapshot or emit a receipt.
        byte[] bobActiveBefore = ReadBlob(bv, "mls_groups", gid)!;
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), editCt);
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), reactCt);
        Assert.Equal(2, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
            Proof(bob.Chain, t), Proof(alice.Chain, t), 0, t));
        var midMsg = bv.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages.Single();
        Assert.Equal("edited", midMsg.Body);
        Assert.Equal(["ok"], midMsg.Reactions);

        byte[] idStale = RandomNumberGenerator.GetBytes(16);
        byte[] idSup = RandomNumberGenerator.GetBytes(16);
        byte[] idDup = RandomNumberGenerator.GetBytes(16);
        byte[] idKnown = RandomNumberGenerator.GetBytes(16);
        byte[] idUnknown = RandomNumberGenerator.GetBytes(16);
        byte[] idOvf = RandomNumberGenerator.GetBytes(16);
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), withdrawCt);
        relay.Inject(bob.Account.OwnDeviceId, idStale, staleEditCt);
        relay.Inject(bob.Account.OwnDeviceId, idSup, suppressedCt);
        relay.Inject(bob.Account.OwnDeviceId, idDup, dupEventCt);
        relay.Inject(bob.Account.OwnDeviceId, idKnown, knownUnsupCt);
        relay.Inject(bob.Account.OwnDeviceId, idUnknown, unknownKindCt);
        relay.Inject(bob.Account.OwnDeviceId, idOvf, overflowKindCt);
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), wrongAuthorCt);

        var drain = await be.ReceiveInboxAsync(bob.Chain,
            [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, t))],
            Proof(bob.Chain, t), t);
        Assert.Equal(1, drain.ProcessedCount); // withdraw
        Assert.Equal(4, drain.UnsupportedCount);
        Assert.Equal(4, drain.QuarantinedCount);
        Assert.Equal(bobActiveBefore, ReadBlob(bv, "mls_groups", gid));
        Assert.Empty(bv.GetPendingOutboxAttempts());

        var finalMsg = bv.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages.Single();
        Assert.True(finalMsg.IsWithdrawn);
        Assert.Equal("ignored_edit", ReadDedupStatus(bv, idStale));
        Assert.Equal("suppressed", ReadDedupStatus(bv, idSup));
        Assert.Equal("duplicate_event", ReadDedupStatus(bv, idDup));
        Assert.Equal("unsupported_event", ReadDedupStatus(bv, idKnown));
        Assert.Equal("unsupported_event", ReadDedupStatus(bv, idUnknown));
        Assert.Equal("unsupported_event", ReadDedupStatus(bv, idOvf));

        var unsup = bv.GetUnsupportedEvents(gid);
        Assert.Equal(4, unsup.Count);
        Assert.Contains(unsup, u => u.EventId is null && u.EventKind is null && u.Reason == "malformed_event");
        Assert.Contains(unsup, u => u.EventId is null && u.EventKind is null && u.Reason == "mismatched_event_identity");
        Assert.Contains(unsup, u => u.EventId == "e-grant" && u.EventKind == (int)ApplicationEventKind.HistoryKeyGrant && u.Epoch == 1);
        Assert.Contains(unsup, u => u.EventId == "e-99" && u.EventKind == 99 && u.Epoch == 1);

        // Replaying consumed edit, stale edit, suppressed, and unsupported ciphertexts under new IDs fails as replay.
        byte[] r1 = RandomNumberGenerator.GetBytes(16);
        byte[] r2 = RandomNumberGenerator.GetBytes(16);
        byte[] r3 = RandomNumberGenerator.GetBytes(16);
        byte[] r4 = RandomNumberGenerator.GetBytes(16);
        byte[] r5 = RandomNumberGenerator.GetBytes(16);
        byte[] r6 = RandomNumberGenerator.GetBytes(16);
        relay.Inject(bob.Account.OwnDeviceId, r1, knownUnsupCt);
        relay.Inject(bob.Account.OwnDeviceId, r2, unknownKindCt);
        relay.Inject(bob.Account.OwnDeviceId, r3, staleEditCt);
        relay.Inject(bob.Account.OwnDeviceId, r4, suppressedCt);
        relay.Inject(bob.Account.OwnDeviceId, r5, overflowKindCt);
        relay.Inject(bob.Account.OwnDeviceId, r6, wrongAuthorCt);
        var replayDrain = await be.ReceiveInboxAsync(bob.Chain,
            [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, t))],
            Proof(bob.Chain, t), t);
        Assert.Equal(0, replayDrain.UnsupportedCount);
        Assert.Equal(6, replayDrain.QuarantinedCount);
        foreach (var id in new[] { r1, r2, r3, r4, r5, r6 })
            Assert.Equal("replayed_mls", ReadDedupStatus(bv, id));
        Assert.Equal(4, bv.GetUnsupportedEvents(gid).Count);

        // Verify unsupported_events is strictly bounded per group.
        using (var aSess2 = av.LoadMlsGroupSession(gid)!)
        {
            for (int i = 0; i < EncryptedVault.MaxUnsupportedEventsPerGroup + 10; i++)
            {
                byte[] ct = aSess2.SealApplicationMessage(EncodeRawAppEvent($"u-{i}", gid, alice.Account.AccountId,
                    alice.Account.OwnDeviceId, 100 + i, 120, "", t));
                relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), ct);
            }
            av.SaveMlsGroupSession(aSess2, t);
        }
        await be.ReceiveInboxAsync(bob.Chain,
            [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, t))],
            Proof(bob.Chain, t), t);
        Assert.Equal(EncryptedVault.MaxUnsupportedEventsPerGroup, bv.GetUnsupportedEvents(gid).Count);

        // Verify BuildGapStatusNote surfaces unsupported_events on the conversation DeliveryNote (RA-P3-01).
        var snapshot = bv.BuildWorkspaceSnapshot(isOnline: true, hasMissingProof: false, activeChatId: chatId);
        var conv = snapshot.Conversations.Single(c => c.Id == chatId);
        Assert.NotNull(conv.StatusNote);
        Assert.Contains("unsupported message", conv.StatusNote, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TransactionalInterruption_RollsBackAdvanceAndReceive_WithoutAck_AndRecoversOnRetry()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        using var bob = new Persona("bob");
        var relay = new TestRelay();
        byte[] aKey = RandomNumberGenerator.GetBytes(32);
        byte[] bKey = RandomNumberGenerator.GetBytes(32);
        string aPath = dir.File("a.vault");
        string bPath = dir.File("b.vault");
        byte[] gid;
        string chatId;
        byte[] msg1Ct, editCt, unsupCt;
        OrderedCommit winner12;

        using (var av = EncryptedVault.OpenOrCreate(aPath, aKey))
        using (var bv = EncryptedVault.OpenOrCreate(bPath, bKey))
        {
            // Omit conversation row on Bob so we also verify EnsureConversation rolls back on failure.
            (gid, _, _) = SetupDirectPair(av, alice, bv, bob, relay, createConversations: false);
            chatId = Convert.ToHexString(gid);

            using (var aSess = av.LoadMlsGroupSession(gid)!)
            {
                _ = aSess.SealBucketedApplicationMessage(new AuthenticatedAppEvent("skip-0", gid, alice.Account.AccountId,
                    alice.Account.OwnDeviceId, 0, ApplicationEventKind.TextMessage, "skip", null, BaseTime, null, null).Encode());
                msg1Ct = aSess.SealBucketedApplicationMessage(new AuthenticatedAppEvent("m-1", gid, alice.Account.AccountId,
                    alice.Account.OwnDeviceId, 1, ApplicationEventKind.TextMessage, "durable", null, BaseTime + 1, null, null).Encode());
                editCt = aSess.SealBucketedApplicationMessage(new AuthenticatedAppEvent("e-1", gid, alice.Account.AccountId,
                    alice.Account.OwnDeviceId, 2, ApplicationEventKind.EditMessage, "durable-v2", "m-1", BaseTime + 2, null, null).Encode());
                unsupCt = aSess.SealBucketedApplicationMessage(EncodeRawAppEvent("u-1", gid, alice.Account.AccountId,
                    alice.Account.OwnDeviceId, 3, 77, "", BaseTime + 3));
                av.SaveMlsGroupSession(aSess, BaseTime + 3);
            }

            using var aParent = av.LoadMlsGroupSession(gid)!;
            using var commit = aParent.CreateCommit([], forcePath: true, nowUnixSeconds: BaseTime + 10);
            winner12 = OrderedCommit.Create(commit.CommitPrivateMessageBytes);
            av.CommitOrderedAdvance(aParent, commit.NextSession, alice.Chain, bob.Chain,
                winner12, Proof(alice.Chain, BaseTime + 10), Proof(bob.Chain, BaseTime + 10), BaseTime + 10);
        }

        // Interrupt CommitOrderedAdvance on Bob via both RAISE(ABORT) and RAISE(ROLLBACK).
        foreach (string triggerSql in new[]
        {
            "CREATE TEMP TRIGGER fail_adv BEFORE INSERT ON mls_previous_epochs BEGIN SELECT RAISE(ABORT, 'abort prev'); END;",
            "CREATE TEMP TRIGGER fail_adv BEFORE INSERT ON group_order_checkpoints BEGIN SELECT RAISE(ROLLBACK, 'rollback cp'); END;"
        })
        {
            using var bv = EncryptedVault.OpenExisting(bPath, bKey);
            byte[] before = ReadBlob(bv, "mls_groups", gid)!;
            using var bParent = bv.LoadMlsGroupSession(gid)!;
            using var bNext = bParent.ProcessCommit(bParent.OpenPrivateMessage(winner12.Bytes), nowUnixSeconds: BaseTime + 10);
            ExecSql(bv, triggerSql);
            Assert.Throws<SqliteException>(() => bv.CommitOrderedAdvance(bParent, bNext, bob.Chain, alice.Chain,
                winner12, Proof(bob.Chain, BaseTime + 10), Proof(alice.Chain, BaseTime + 10), BaseTime + 10));
            Assert.Equal(before, ReadBlob(bv, "mls_groups", gid));
            Assert.False(bv.HasPreviousReceiveState(gid));
            Assert.Equal(0, CountRows(bv, "SELECT COUNT(*) FROM group_order_checkpoints;"));
        }

        // Now complete 1 -> 2 after reopen.
        byte[] prevBeforeReceive, activeBeforeReceive;
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            using var bParent = bv.LoadMlsGroupSession(gid)!;
            using var bNext = bParent.ProcessCommit(bParent.OpenPrivateMessage(winner12.Bytes), nowUnixSeconds: BaseTime + 10);
            bv.CommitOrderedAdvance(bParent, bNext, bob.Chain, alice.Chain,
                winner12, Proof(bob.Chain, BaseTime + 10), Proof(alice.Chain, BaseTime + 10), BaseTime + 10);
            prevBeforeReceive = ReadBlob(bv, "mls_previous_epochs", gid)!;
            activeBeforeReceive = ReadBlob(bv, "mls_groups", gid)!;
        }

        // Interrupt delayed TextMessage receive at four distinct points inside the commit transaction.
        byte[] msg1Id = RandomNumberGenerator.GetBytes(16);
        relay.Inject(bob.Account.OwnDeviceId, msg1Id, msg1Ct);
        foreach (string triggerSql in new[]
        {
            "CREATE TEMP TRIGGER fail_rx BEFORE INSERT ON outbox_attempts BEGIN SELECT RAISE(ABORT, 'abort outbox'); END;",
            "CREATE TEMP TRIGGER fail_rx BEFORE UPDATE ON mls_previous_epochs BEGIN SELECT RAISE(ABORT, 'abort prev'); END;",
            "CREATE TEMP TRIGGER fail_rx BEFORE UPDATE ON mls_groups BEGIN SELECT RAISE(ABORT, 'abort active'); END;",
            "CREATE TEMP TRIGGER fail_rx BEFORE INSERT ON receive_gaps BEGIN SELECT RAISE(ROLLBACK, 'rollback gap'); END;"
        })
        {
            using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
            {
                // Keep timestamp equal to retained_at (BaseTime + 10) so the trigger fires on the commit update itself.
                ExecSql(bv, triggerSql);
                var be = new MessagingEngine(bv, relay);
                await Assert.ThrowsAsync<SqliteException>(() => be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
                    Proof(bob.Chain, BaseTime + 10), Proof(alice.Chain, BaseTime + 10), 0, BaseTime + 10));
            }

            Assert.Empty(relay.AckedIds);
            Assert.Equal(1, relay.Count(bob.Account.OwnDeviceId));

            using (var reopened = EncryptedVault.OpenExisting(bPath, bKey))
            {
                Assert.Equal(prevBeforeReceive, ReadBlob(reopened, "mls_previous_epochs", gid));
                Assert.Equal(activeBeforeReceive, ReadBlob(reopened, "mls_groups", gid));
                Assert.Equal(0, CountRows(reopened, "SELECT COUNT(*) FROM events;"));
                Assert.Equal(0, CountRows(reopened, "SELECT COUNT(*) FROM outbox_attempts;"));
                Assert.Equal(0, CountRows(reopened, "SELECT COUNT(*) FROM delivery_dedup;"));
                Assert.Equal(0, CountRows(reopened, "SELECT COUNT(*) FROM conversations;"));
                Assert.Equal(0, CountRows(reopened, "SELECT COUNT(*) FROM receive_gaps;"));
                Assert.Equal(0, reopened.GetGroupSavedReceiveKeyCount(gid));
            }
        }

        // Retry without trigger succeeds cleanly and acknowledges.
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            var be = new MessagingEngine(bv, relay);
            Assert.Equal(1, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
                Proof(bob.Chain, BaseTime + 10), Proof(alice.Chain, BaseTime + 10), 0, BaseTime + 10));
            Assert.Equal(0, relay.Count(bob.Account.OwnDeviceId));
            Assert.Equal("durable", bv.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages.Single().Body);
            Assert.Equal(1, bv.GetGroupSavedReceiveKeyCount(gid));
        }

        // Interrupt delayed EditMessage and UnsupportedEvent on mls_previous_epochs update.
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), editCt);
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            ExecSql(bv, "CREATE TEMP TRIGGER fail_ed BEFORE UPDATE ON mls_previous_epochs BEGIN SELECT RAISE(ABORT, 'abort edit'); END;");
            await Assert.ThrowsAsync<SqliteException>(() => new MessagingEngine(bv, relay).ReceivePendingAsync(
                chatId, gid, bob.Chain, alice.Chain, Proof(bob.Chain, BaseTime + 10), Proof(alice.Chain, BaseTime + 10), 0, BaseTime + 10));
        }
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            Assert.Equal("durable", bv.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages.Single().Body);
            Assert.Equal(1, await new MessagingEngine(bv, relay).ReceivePendingAsync(
                chatId, gid, bob.Chain, alice.Chain, Proof(bob.Chain, BaseTime + 10), Proof(alice.Chain, BaseTime + 10), 0, BaseTime + 10));
            Assert.Equal("durable-v2", bv.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages.Single().Body);
        }

        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), unsupCt);
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            ExecSql(bv, "CREATE TEMP TRIGGER fail_u BEFORE UPDATE ON mls_previous_epochs BEGIN SELECT RAISE(ABORT, 'abort unsup'); END;");
            await Assert.ThrowsAsync<SqliteException>(() => new MessagingEngine(bv, relay).ReceivePendingAsync(
                chatId, gid, bob.Chain, alice.Chain, Proof(bob.Chain, BaseTime + 10), Proof(alice.Chain, BaseTime + 10), 0, BaseTime + 10));
        }
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            Assert.Empty(bv.GetUnsupportedEvents(gid));
            Assert.Equal(1, relay.Count(bob.Account.OwnDeviceId));
            var d = await new MessagingEngine(bv, relay).ReceiveInboxAsync(bob.Chain,
                [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, BaseTime + 10))],
                Proof(bob.Chain, BaseTime + 10), BaseTime + 10);
            Assert.Equal(1, d.UnsupportedCount);
            Assert.Single(bv.GetUnsupportedEvents(gid));
            Assert.Equal(0, relay.Count(bob.Account.OwnDeviceId));
        }

        // Interrupt a 2 -> 3 advance and verify epoch-1 retained state and pending_group_advances stay intact.
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            byte[] prev1 = ReadBlob(bv, "mls_previous_epochs", gid)!;
            using var b2 = bv.LoadMlsGroupSession(gid)!;
            using var c23 = b2.CreateCommit([], forcePath: true, nowUnixSeconds: BaseTime + 15);
            var w23 = OrderedCommit.Create(c23.CommitPrivateMessageBytes);
            bv.StageGroupAdvance(b2, c23.NextSession, bob.Chain, alice.Chain, w23);
            ExecSql(bv, "CREATE TEMP TRIGGER fail_23 BEFORE INSERT ON group_order_checkpoints BEGIN SELECT RAISE(ABORT, 'abort 23'); END;");
            Assert.Throws<SqliteException>(() => bv.CommitOrderedAdvance(b2, c23.NextSession, bob.Chain, alice.Chain,
                w23, Proof(bob.Chain, BaseTime + 15), Proof(alice.Chain, BaseTime + 15), BaseTime + 15));
            Assert.Equal(prev1, ReadBlob(bv, "mls_previous_epochs", gid));
            Assert.True(bv.HasPendingGroupAdvance(gid));
            using var still2 = bv.LoadMlsGroupSession(gid)!;
            Assert.Equal(2UL, still2.GroupContext.Epoch);
        }
    }

    [Fact]
    public async Task Expiry_ClockRollback_WitnessSkew_SecondAdvance_And_StaleParentCapture()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        using var bob = new Persona("bob");
        var relay = new TestRelay();
        byte[] bKey = RandomNumberGenerator.GetBytes(32);
        string bPath = dir.File("b.vault");

        using var av = EncryptedVault.OpenOrCreate(dir.File("a.vault"), RandomNumberGenerator.GetBytes(32));
        byte[] gid;
        string chatId;
        byte[] m0, m1Skip, m2, m3;
        long tRetain = BaseTime + 100;

        using (var bv = EncryptedVault.OpenOrCreate(bPath, bKey))
        {
            (gid, _, _) = SetupDirectPair(av, alice, bv, bob, relay);
            chatId = Convert.ToHexString(gid);
            using (var aSess = av.LoadMlsGroupSession(gid)!)
            {
                byte[] Seal(string id, long seq) => aSess.SealBucketedApplicationMessage(
                    new AuthenticatedAppEvent(id, gid, alice.Account.AccountId, alice.Account.OwnDeviceId,
                        seq, ApplicationEventKind.TextMessage, id, null, BaseTime, null, null).Encode());
                m0 = Seal("m0", 0);
                m1Skip = Seal("m1", 1);
                m2 = Seal("m2", 2);
                m3 = Seal("m3", 3);
                av.SaveMlsGroupSession(aSess, BaseTime);
            }
            AdvanceBothOrdered(av, alice, bv, bob, gid, tRetain);

            // Receive m0 at tRetain + 1000, advancing durable last_seen_at.
            relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), m0);
            Assert.Equal(1, await new MessagingEngine(bv, relay).ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
                Proof(bob.Chain, tRetain + 1000), Proof(alice.Chain, tRetain + 1000), 0, tRetain + 1000));
        }

        // Reopen and attempt clock rollback both before retained_at and between retained_at and last_seen_at.
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), m2);
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            var be = new MessagingEngine(bv, relay);
            foreach (long rolledBack in new[] { tRetain - 1, tRetain + 500 })
            {
                var d = await be.ReceiveInboxAsync(bob.Chain,
                    [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, rolledBack))],
                    Proof(bob.Chain, rolledBack), rolledBack);
                Assert.Equal(0, d.ProcessedCount);
                Assert.Equal(1, d.DeferredCount);
                Assert.Equal(1, relay.Count(bob.Account.OwnDeviceId));
            }

            // One second before the 24h boundary still succeeds (skipping m1).
            long justBefore = tRetain + 86_399;
            Assert.Equal(1, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
                Proof(bob.Chain, justBefore), Proof(alice.Chain, justBefore), 0, justBefore));
            Assert.Equal(1, bv.GetGroupSavedReceiveKeyCount(gid));

            // At exact 24h boundary, retained state is purged and m1 is quarantined with explicit gaps.
            long atExpiry = tRetain + 86_400;
            byte[] m1Id = RandomNumberGenerator.GetBytes(16);
            relay.Inject(bob.Account.OwnDeviceId, m1Id, m1Skip);
            var expDrain = await be.ReceiveInboxAsync(bob.Chain,
                [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, atExpiry))],
                Proof(bob.Chain, atExpiry), atExpiry);
            Assert.Equal(0, expDrain.ProcessedCount);
            Assert.Equal(1, expDrain.QuarantinedCount);
            Assert.Equal("expired_previous_epoch", ReadDedupStatus(bv, m1Id));
            Assert.False(bv.HasPreviousReceiveState(gid));
            Assert.Equal(0, bv.GetGroupSavedReceiveKeyCount(gid));

            var gaps = bv.GetReceiveGaps(gid);
            Assert.Contains(gaps, g => g.Kind == ReceiveGapKind.UnrecoverableSkippedKeys && g.Epoch == 1 && g.MissingCount == 1 && g.IsAuthenticated);
            Assert.Contains(gaps, g => g.Kind == ReceiveGapKind.ExpiredPreviousEpoch && g.Epoch == 1 && !g.IsAuthenticated);
            Assert.NotNull(bv.BuildWorkspaceSnapshot(true, false).Conversations.Single().StatusNote);
        }

        // Rolling the clock back after purge cannot resurrect epoch 1.
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            byte[] m3Id = RandomNumberGenerator.GetBytes(16);
            relay.Inject(bob.Account.OwnDeviceId, m3Id, m3);
            Assert.Equal(0, await new MessagingEngine(bv, relay).ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
                Proof(bob.Chain, tRetain + 2000), Proof(alice.Chain, tRetain + 2000), 0, tRetain + 2000));
            Assert.Equal("unavailable_epoch", ReadDedupStatus(bv, m3Id));
        }

        // Second advance + stale caller-held parent + witness-timestamp expiry + rollback-on-advance.
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            long t2 = tRetain + 90_000;
            byte[] e2Consumed, e2Skipped, e2Late, e3Late;
            using (var a2 = av.LoadMlsGroupSession(gid)!)
            {
                byte[] Seal(string id, long seq) => a2.SealBucketedApplicationMessage(
                    new AuthenticatedAppEvent(id, gid, alice.Account.AccountId, alice.Account.OwnDeviceId,
                        seq, ApplicationEventKind.TextMessage, id, null, t2, null, null).Encode());
                e2Consumed = Seal("e2-0", 0);
                e2Skipped = Seal("e2-1", 1);
                e2Late = Seal("e2-2", 2);
                av.SaveMlsGroupSession(a2, t2);
            }

            // Hold a stale copy of Bob's epoch-2 session before receiving e2Consumed.
            using var staleBob2 = bv.LoadMlsGroupSession(gid)!;
            relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e2Consumed);
            Assert.Equal(1, await new MessagingEngine(bv, relay).ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
                Proof(bob.Chain, t2), Proof(alice.Chain, t2), 0, t2));

            // Advance 2 -> 3 passing staleBob2; CommitOrderedAdvance must capture from durable mls_groups.
            using (var a2 = av.LoadMlsGroupSession(gid)!)
            using (var c23 = a2.CreateCommit([], forcePath: true, nowUnixSeconds: (ulong)(t2 + 10)))
            {
                var w23 = OrderedCommit.Create(c23.CommitPrivateMessageBytes);
                av.CommitOrderedAdvance(a2, c23.NextSession, alice.Chain, bob.Chain,
                    w23, Proof(alice.Chain, t2 + 10), Proof(bob.Chain, t2 + 10), t2 + 10);
                using var b3 = staleBob2.ProcessCommit(staleBob2.OpenPrivateMessage(w23.Bytes), nowUnixSeconds: (ulong)(t2 + 10));
                bv.CommitOrderedAdvance(staleBob2, b3, bob.Chain, alice.Chain,
                    w23, Proof(bob.Chain, t2 + 10), Proof(alice.Chain, t2 + 10), t2 + 10);
            }

            // Replaying e2Consumed with a fresh delivery ID must fail (not resurrected by staleBob2).
            byte[] replayId = RandomNumberGenerator.GetBytes(16);
            relay.Inject(bob.Account.OwnDeviceId, replayId, e2Consumed);
            relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e2Late);
            Assert.Equal(1, await new MessagingEngine(bv, relay).ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
                Proof(bob.Chain, t2 + 20), Proof(alice.Chain, t2 + 20), 0, t2 + 20));
            Assert.Equal("replayed_mls", ReadDedupStatus(bv, replayId));
            Assert.Equal(1, bv.GetGroupSavedReceiveKeyCount(gid)); // e2Skipped still saved

            using (var a3 = av.LoadMlsGroupSession(gid)!)
            {
                e3Late = a3.SealBucketedApplicationMessage(new AuthenticatedAppEvent("e3-0", gid, alice.Account.AccountId,
                    alice.Account.OwnDeviceId, 0, ApplicationEventKind.TextMessage, "e3-0", null, t2 + 20, null, null).Encode());
                av.SaveMlsGroupSession(a3, t2 + 20);
            }

            // Advance 3 -> 4 replaces epoch 2 with epoch 3 and records epoch 2's dropped skipped key.
            long t3 = t2 + 30;
            AdvanceBothOrdered(av, alice, bv, bob, gid, t3);
            Assert.Equal(1, CountRows(bv, "SELECT COUNT(*) FROM mls_previous_epochs;"));
            Assert.Equal(1, CountRows(bv, "SELECT COUNT(*) FROM group_order_checkpoints;"));
            Assert.Equal(3, CountRows(bv, "SELECT parent_epoch FROM group_order_checkpoints;"));
            Assert.Contains(bv.GetReceiveGaps(gid), g => g.Kind == ReceiveGapKind.UnrecoverableSkippedKeys && g.Epoch == 2 && g.MissingCount == 1);

            byte[] e2OldId = RandomNumberGenerator.GetBytes(16);
            relay.Inject(bob.Account.OwnDeviceId, e2OldId, e2Skipped);
            relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e3Late);
            Assert.Equal(1, await new MessagingEngine(bv, relay).ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
                Proof(bob.Chain, t3 + 5), Proof(alice.Chain, t3 + 5), 0, t3 + 5));
            Assert.Equal("unavailable_epoch", ReadDedupStatus(bv, e2OldId));
            var r4 = Assert.Single(bv.GetPendingOutboxAttempts());
            Assert.True(PrivateMessage.TryPeekGroupId(r4.SealedBytes, out _, out ulong r4Epoch));
            Assert.Equal(4UL, r4Epoch);

            // Witness timestamp at t3 + 86400 expires epoch 3 even when local clock is 10s behind (within 30s window).
            long localBehind = t3 + 86_390;
            long witnessExpired = t3 + 86_400;
            await new MessagingEngine(bv, relay).ReceiveInboxAsync(bob.Chain,
                [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, witnessExpired, localBehind))],
                Proof(bob.Chain, witnessExpired, localBehind), localBehind);
            Assert.False(bv.HasPreviousReceiveState(gid));

            // Advancing 4 -> 5 with a rolled-back local clock (< durable updated_at) refuses to retain epoch 4.
            long rolledAdvance = t3 - 10;
            AdvanceBothOrdered(av, alice, bv, bob, gid, rolledAdvance);
            Assert.False(bv.HasPreviousReceiveState(gid));
            ExecSql(bv, """
                INSERT INTO group_order_checkpoints
                SELECT group_id_hex, parent_epoch - 1, parent_digest, transition_digest, request_id
                FROM group_order_checkpoints;
                """);
        }
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            Assert.Equal(1, CountRows(bv, "SELECT COUNT(*) FROM group_order_checkpoints;"));
            Assert.Equal(4, CountRows(bv, "SELECT parent_epoch FROM group_order_checkpoints;"));
        }
    }

    [Fact]
    public async Task Admission_WelcomeJoin_Removal_Revocation_Reset_And_AuthorityChanges()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        using var bob = new Persona("bob");
        using var carol = new Persona("carol");
        var relay = new TestRelay();
        byte[] aKey = RandomNumberGenerator.GetBytes(32);
        byte[] b1Key = RandomNumberGenerator.GetBytes(32);
        byte[] b2Key = RandomNumberGenerator.GetBytes(32);
        string aPath = dir.File("a.vault");
        string b1Path = dir.File("b1.vault");
        string b2Path = dir.File("b2.vault");

        using var av = EncryptedVault.OpenOrCreate(aPath, aKey);
        using var b1v = EncryptedVault.OpenOrCreate(b1Path, b1Key);
        using var cv = EncryptedVault.OpenOrCreate(dir.File("c.vault"), RandomNumberGenerator.GetBytes(32));
        var (gidAB, _, _) = SetupDirectPair(av, alice, b1v, bob, relay);
        cv.SaveInitialAccount(carol.Account, carol.Log, carol.Chain);
        var (gidAC, _, _) = SetupDirectPair(av, alice, cv, carol, relay, initAccounts: false);
        string chatAB = Convert.ToHexString(gidAB);

        // Give Alice a retained previous epoch for Carol so we can prove Bob's revocation/reset doesn't touch Carol.
        AdvanceBothOrdered(av, alice, cv, carol, gidAC, BaseTime + 5);
        Assert.True(av.HasPreviousReceiveState(gidAC));

        // Alice sends an in-flight epoch-1 message before Bob2 is linked.
        byte[] inFlightE1;
        using (var a1 = av.LoadMlsGroupSession(gidAB)!)
        {
            inFlightE1 = a1.SealBucketedApplicationMessage(new AuthenticatedAppEvent("inflight-1", gidAB,
                alice.Account.AccountId, alice.Account.OwnDeviceId, 1, ApplicationEventKind.TextMessage,
                "before-link", null, BaseTime + 6, null, null).Encode());
            av.SaveMlsGroupSession(a1, BaseTime + 6);
        }
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), inFlightE1);

        // Bob links Bob2; Bob1 updates control log and Alice updates peer directory (no removal -> keep Carol).
        long tLink = BaseTime + 10;
        var bob2Acct = bob.AddDevice("Phone", tLink);
        b1v.ApplyWitnessedControlLog(bob.Log, Proof(bob.Chain, tLink), tLink);
        Assert.True(av.SaveWitnessedPeerDirectory(bob.Fingerprint, bob.Log, Proof(bob.Chain, tLink), tLink, allowNewPin: false));

        // Later steps could make the in-flight message unreadable, so it is stored while Bob2 is still missing.
        // Nothing may be sealed for the incomplete group, so its receipt waits.
        var drain = await new MessagingEngine(b1v, relay).ReceiveInboxAsync(bob.Chain,
            [new PeerMessagingContext(chatAB, gidAB, alice.Chain, Proof(alice.Chain, tLink))],
            Proof(bob.Chain, tLink), tLink);
        Assert.Equal(1, drain.ProcessedCount);
        Assert.Equal(0, drain.QuarantinedCount);
        Assert.Equal(0, drain.DeferredCount);
        Assert.Equal("before-link", b1v.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages.Single().Body);
        Assert.Empty(b1v.GetPendingOutboxAttempts(alice.Account.AccountId));
        Assert.Single(b1v.ReadReceiptsWithoutAttempts(chatAB));

        // Admit Bob2 via ordered Add commit (epoch 1 -> 2).
        using var bob2Kp = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
            MlsCredential.Basic(bob2Acct.OwnDeviceId), bob2Acct.MlsSigningPrivateSeed, bob2Acct.MlsSigningPublicKey,
            (ulong)tLink, (ulong)(tLink + 100_000));
        byte[] welcomeBytes;
        using (var b1Parent = b1v.LoadMlsGroupSession(gidAB)!)
        using (var addCommit = b1Parent.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: bob2Kp.KeyPackage)],
            forcePath: true, nowUnixSeconds: (ulong)tLink))
        {
            welcomeBytes = addCommit.WelcomeBytes!;
            var winner = OrderedCommit.Create(addCommit.CommitPrivateMessageBytes);
            b1v.CommitOrderedAdvance(b1Parent, addCommit.NextSession, bob.Chain, alice.Chain,
                winner, Proof(bob.Chain, tLink), Proof(alice.Chain, tLink), tLink, [bob2Kp.Reference]);
            using var aParent = av.LoadMlsGroupSession(gidAB)!;
            using var aNext = aParent.ProcessCommit(aParent.OpenPrivateMessage(winner.Bytes), nowUnixSeconds: (ulong)tLink);
            av.CommitOrderedAdvance(aParent, aNext, alice.Chain, bob.Chain,
                winner, Proof(alice.Chain, tLink), Proof(bob.Chain, tLink), tLink, [bob2Kp.Reference]);
        }

        // Bob1 seals the waiting receipt in epoch 2, for Alice and for Bob2.
        Assert.True(b1v.HasPreviousReceiveState(gidAB));
        Assert.Equal(2, await new MessagingEngine(b1v, relay).RetryPendingOutboxAsync(bob.Chain, alice.Chain,
            Proof(bob.Chain, tLink + 1), Proof(alice.Chain, tLink + 1), tLink + 1));
        Assert.Empty(b1v.ReadReceiptsWithoutAttempts(chatAB));
        Assert.True(PrivateMessage.TryPeekGroupId(Assert.Single(relay.DrainRaw(alice.Account.OwnDeviceId)).Ciphertext, out _, out ulong receiptEpoch));
        Assert.Equal(2UL, receiptEpoch);

        // Bob2 joins via Welcome and must NOT receive previous-epoch history access.
        using var b2v = EncryptedVault.OpenOrCreate(b2Path, b2Key);
        b2v.SaveInitialAccount(bob2Acct, bob.Log, bob.Chain);
        Assert.True(b2v.SaveWitnessedPeerDirectory(alice.Fingerprint, alice.Log, Proof(alice.Chain, tLink), tLink, allowNewPin: true));
        byte[] req = "req"u8.ToArray(), resp = "resp"u8.ToArray();
        b2v.StageDirectRequest(alice.Account.AccountId, req, bob2Kp);
        using (var b2Joined = MlsGroupSession.JoinFromWelcome(welcomeBytes, bob2Kp))
            b2v.CommitDirectSetup(bob.Chain, alice.Chain, req, resp, bob2Kp.Reference, b2Joined, isCreator: false, tLink, orderedAdmission: true);
        Assert.False(b2v.HasPreviousReceiveState(gidAB));
        byte[] b2OldId = RandomNumberGenerator.GetBytes(16);
        relay.Inject(bob2Acct.OwnDeviceId, b2OldId, inFlightE1);
        Assert.Equal(0, await new MessagingEngine(b2v, relay).ReceivePendingAsync(chatAB, gidAB, bob.Chain, alice.Chain,
            Proof(bob.Chain, tLink + 1), Proof(alice.Chain, tLink + 1), 0, tLink + 1));
        Assert.Equal("unavailable_epoch", ReadDedupStatus(b2v, b2OldId));

        // Both Bob1 and Bob2 seal epoch-2 messages before Bob2 is revoked.
        byte[] bob1E2, bob2E2;
        using (var b1s = b1v.LoadMlsGroupSession(gidAB)!)
        {
            bob1E2 = b1s.SealBucketedApplicationMessage(new AuthenticatedAppEvent("b1-e2", gidAB,
                bob.Account.AccountId, bob.Account.OwnDeviceId, 1, ApplicationEventKind.TextMessage, "from-b1", null, tLink + 2, null, null).Encode());
            b1v.SaveMlsGroupSession(b1s, tLink + 2);
        }
        using (var b2s = b2v.LoadMlsGroupSession(gidAB)!)
        {
            bob2E2 = b2s.SealBucketedApplicationMessage(new AuthenticatedAppEvent("b2-e2", gidAB,
                bob.Account.AccountId, bob2Acct.OwnDeviceId, 1, ApplicationEventKind.TextMessage, "from-b2", null, tLink + 2, null, null).Encode());
            b2v.SaveMlsGroupSession(b2s, tLink + 2);
        }

        // Handle rename does NOT invalidate retained previous-epoch state.
        long tRename = tLink + 5;
        bob.Rename("bob_new", tRename);
        b1v.ApplyWitnessedControlLog(bob.Log, Proof(bob.Chain, tRename), tRename);
        Assert.True(av.SaveWitnessedPeerDirectory(bob.Fingerprint, bob.Log, Proof(bob.Chain, tRename), tRename, allowNewPin: false));
        Assert.True(b1v.HasPreviousReceiveState(gidAB));
        Assert.True(av.HasPreviousReceiveState(gidAB));

        // Revoke Bob2: immediately clears retained previous epoch on Alice (for Bob only, not Carol) and Bob1.
        long tRev = tLink + 10;
        bob.RevokeDevice(bob2Acct.OwnDeviceId, tRev);
        Assert.True(av.SaveWitnessedPeerDirectory(bob.Fingerprint, bob.Log, Proof(bob.Chain, tRev), tRev, allowNewPin: false));
        b1v.ApplyWitnessedControlLog(bob.Log, Proof(bob.Chain, tRev), tRev);
        Assert.False(av.HasPreviousReceiveState(gidAB));
        Assert.True(av.HasPreviousReceiveState(gidAC));
        Assert.False(b1v.HasPreviousReceiveState(gidAB));

        // Before the removal commit, epoch-2 traffic from revoked Bob2 is rejected without advancing state.
        byte[] preRemId = RandomNumberGenerator.GetBytes(16);
        relay.Inject(alice.Account.OwnDeviceId, preRemId, bob2E2);
        byte[] aliceBefore = ReadBlob(av, "mls_groups", gidAB)!;
        Assert.Equal(0, await new MessagingEngine(av, relay).ReceivePendingAsync(chatAB, gidAB, alice.Chain, bob.Chain,
            Proof(alice.Chain, tRev), Proof(bob.Chain, tRev), 0, tRev));
        Assert.Equal("unauthorized_sender", ReadDedupStatus(av, preRemId));
        Assert.Equal(aliceBefore, ReadBlob(av, "mls_groups", gidAB));

        // Ordered removal commit (3 leaves -> 2 leaves, shrinking ratchet tree) must NOT retain epoch 2.
        using (var aParent = av.LoadMlsGroupSession(gidAB)!)
        {
            uint bob2Leaf = 2;
            Assert.Equal(bob2Acct.OwnDeviceId, aParent.Tree.GetLeaf((int)bob2Leaf)!.Credential.Identity);
            using var rem = aParent.CreateCommit([new Proposal(ProposalType.Remove, RemoveLeaf: bob2Leaf)],
                forcePath: true, nowUnixSeconds: (ulong)tRev);
            var wRem = OrderedCommit.Create(rem.CommitPrivateMessageBytes);
            av.CommitOrderedAdvance(aParent, rem.NextSession, alice.Chain, bob.Chain,
                wRem, Proof(alice.Chain, tRev), Proof(bob.Chain, tRev), tRev, allowPreviousReceiveRetention: false);
            using var b1Parent = b1v.LoadMlsGroupSession(gidAB)!;
            using var b1Next = b1Parent.ProcessCommit(b1Parent.OpenPrivateMessage(wRem.Bytes), nowUnixSeconds: (ulong)tRev);
            // Even if caller passes allowPreviousReceiveRetention: true, removal must never retain epoch 2.
            b1v.CommitOrderedAdvance(b1Parent, b1Next, bob.Chain, alice.Chain,
                wRem, Proof(bob.Chain, tRev), Proof(alice.Chain, tRev), tRev, allowPreviousReceiveRetention: true);
        }
        Assert.False(av.HasPreviousReceiveState(gidAB));
        Assert.False(b1v.HasPreviousReceiveState(gidAB));

        // Re-importing the shrunk 2-leaf snapshot succeeds (stale trimmed parent keys were pruned).
        using (var a3 = av.LoadMlsGroupSession(gidAB)!) Assert.Equal(3UL, a3.GroupContext.Epoch);
        using (var b3 = b1v.LoadMlsGroupSession(gidAB)!) Assert.Equal(3UL, b3.GroupContext.Epoch);

        // Delayed epoch-2 message from Bob1 (still active, but across a removal boundary) is rejected.
        byte[] postRemId = RandomNumberGenerator.GetBytes(16);
        relay.Inject(alice.Account.OwnDeviceId, postRemId, bob1E2);
        Assert.Equal(0, await new MessagingEngine(av, relay).ReceivePendingAsync(chatAB, gidAB, alice.Chain, bob.Chain,
            Proof(alice.Chain, tRev + 1), Proof(bob.Chain, tRev + 1), 0, tRev + 1));
        Assert.Equal("unavailable_epoch", ReadDedupStatus(av, postRemId));

        // Fresh epoch-3 message succeeds.
        Assert.Equal(MessageDeliveryState.Sent, (await new MessagingEngine(av, relay).EnqueueAndSendTextAsync(
            chatAB, gidAB, bob.Account.AccountId, alice.Chain, bob.Chain,
            Proof(alice.Chain, tRev + 2), Proof(bob.Chain, tRev + 2), "after-remove", null, tRev + 2)).State);
        Assert.Equal(1, await new MessagingEngine(b1v, relay).ReceivePendingAsync(chatAB, gidAB, bob.Chain, alice.Chain,
            Proof(bob.Chain, tRev + 2), Proof(alice.Chain, tRev + 2), 0, tRev + 2));

        // Peer recovery reset clears Bob's retained + active state and records dropped skipped keys, sparing Carol.
        long t4 = tRev + 10;
        AdvanceBothOrdered(av, alice, b1v, bob, gidAB, t4);
        Assert.True(av.HasPreviousReceiveState(gidAB));
        using (var a4 = av.LoadMlsGroupSession(gidAB)!)
        {
            using var mutated = MlsGroupSession.ImportSnapshot(RewriteSnapshot(a4.ExportSnapshot(),
                mutateSecretTree: (_, st) => st.GetChain(1, ContentType.Application).ConsumeReceiverKey(3)));
            av.SaveMlsGroupSession(mutated, t4);
        }
        // Remove conversations row to verify canonical group ID fallback on reset.
        ExecSql(av, $"DELETE FROM conversations WHERE group_id_hex = '{chatAB}';");
        long tReset = t4 + 10;
        bob.Recover(tReset);
        Assert.False(av.SaveWitnessedPeerDirectory(bob.Fingerprint, bob.Log, Proof(bob.Chain, tReset), tReset, allowNewPin: false));
        Assert.False(av.HasPreviousReceiveState(gidAB));
        Assert.False(av.HasMlsGroupSession(gidAB));
        Assert.Contains(av.GetReceiveGaps(gidAB), g => g.Kind == ReceiveGapKind.UnrecoverableSkippedKeys && g.MissingCount == 3);
        Assert.True(av.HasPreviousReceiveState(gidAC));

        // Own recovery reset on Bob1 clears retained state and retires the installation.
        b1v.ApplyWitnessedControlLog(bob.Log, Proof(bob.Chain, tReset), tReset);
        Assert.False(b1v.HasPreviousReceiveState(gidAB));
        Assert.True(b1v.LoadAccountState()!.IsRetired);

        // Blocking Carol clears Carol's retained previous epoch on Alice.
        Assert.True(av.SetContactTrust(carol.Account.AccountId, FriendTrustState.Blocked, tReset + 1));
        Assert.False(av.HasPreviousReceiveState(gidAC));
    }

    [Fact]
    public async Task PendingRevocation_FrozenAccount_OwnerGroup_SnapshotReplace_PendingAdvance_And_RemoveReadd()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        using var bob = new Persona("bob");
        var relay = new TestRelay();
        byte[] bKey = RandomNumberGenerator.GetBytes(32);
        string bPath = dir.File("b.vault");

        using var av = EncryptedVault.OpenOrCreate(dir.File("a.vault"), RandomNumberGenerator.GetBytes(32));
        byte[] gid;
        string chatId;
        using (var bv = EncryptedVault.OpenOrCreate(bPath, bKey))
        {
            (gid, _, _) = SetupDirectPair(av, alice, bv, bob, relay);
            chatId = Convert.ToHexString(gid);
            byte[] e1Msg;
            using (var a1 = av.LoadMlsGroupSession(gid)!)
            {
                e1Msg = a1.SealBucketedApplicationMessage(new AuthenticatedAppEvent("p-1", gid,
                    alice.Account.AccountId, alice.Account.OwnDeviceId, 1, ApplicationEventKind.TextMessage,
                    "pending", null, BaseTime, null, null).Encode());
                av.SaveMlsGroupSession(a1, BaseTime);
            }
            AdvanceBothOrdered(av, alice, bv, bob, gid, BaseTime + 10);
            Assert.True(bv.HasPreviousReceiveState(gid));

            // Staging a pending ordered advance preserves retained state and defers both old and current messages.
            using (var b2 = bv.LoadMlsGroupSession(gid)!)
            using (var c23 = b2.CreateCommit([], forcePath: true, nowUnixSeconds: BaseTime + 12))
            {
                bv.StageGroupAdvance(b2, c23.NextSession, bob.Chain, alice.Chain, OrderedCommit.Create(c23.CommitPrivateMessageBytes));
            }
            Assert.True(bv.HasPreviousReceiveState(gid));
            relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e1Msg);
            var d = await new MessagingEngine(bv, relay).ReceiveInboxAsync(bob.Chain,
                [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, BaseTime + 12))],
                Proof(bob.Chain, BaseTime + 12), BaseTime + 12);
            Assert.Equal(0, d.ProcessedCount);
            Assert.Equal(1, d.DeferredCount);
            Assert.Equal(1, relay.Count(bob.Account.OwnDeviceId));

            // SaveMlsGroupSession rejects epoch regression and clears retained state when advancing directly.
            using (var a2 = av.LoadMlsGroupSession(gid)!)
            using (var c = a2.CreateCommit([], forcePath: true, nowUnixSeconds: BaseTime + 15))
            {
                av.SaveMlsGroupSession(c.NextSession, BaseTime + 15);
                Assert.False(av.HasPreviousReceiveState(gid));
                Assert.Throws<InvalidOperationException>(() => av.SaveMlsGroupSession(a2, BaseTime + 16));
            }

            // SavePendingRevocation clears retained state immediately.
            bv.SavePendingRevocation(RandomNumberGenerator.GetBytes(16), [1, 2, 3]);
            Assert.False(bv.HasPreviousReceiveState(gid));

            // Re-establish retained state via 2 -> 3, then set is_frozen = 1 and reopen -> purged on open.
            using var pending = bv.LoadPendingGroupAdvance(gid)!;
            using var b2p = bv.LoadMlsGroupSession(gid)!;
            using var b3 = MlsGroupSession.ImportSnapshot(pending.NextSnapshot);
            bv.CommitOrderedAdvance(b2p, b3, bob.Chain, alice.Chain, pending.Candidate,
                Proof(bob.Chain, BaseTime + 20), Proof(alice.Chain, BaseTime + 20), BaseTime + 20);
            Assert.True(bv.HasPreviousReceiveState(gid));
            ExecSql(bv, "UPDATE account_meta SET is_frozen = 1 WHERE id = 1;");
        }
        using (var reopened = EncryptedVault.OpenExisting(bPath, bKey))
            Assert.False(reopened.HasPreviousReceiveState(gid));

        // Owner group (peer == null) does not retain previous-epoch receive state.
        byte[] ownerGid = OwnerGroupAdmission.GroupId(alice.Chain);
        using (var og0 = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, ownerGid,
            MlsCredential.Basic(alice.Account.OwnDeviceId), alice.Account.MlsSigningPrivateSeed, alice.Account.MlsSigningPublicKey))
        {
            var a2Acct = alice.AddDevice("Laptop", BaseTime + 30);
            av.ApplyWitnessedControlLog(alice.Log, Proof(alice.Chain, BaseTime + 30), BaseTime + 30);
            using var kp = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                MlsCredential.Basic(a2Acct.OwnDeviceId), a2Acct.MlsSigningPrivateSeed, a2Acct.MlsSigningPublicKey, 0, ulong.MaxValue);
            using var add = og0.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: kp.KeyPackage)], forcePath: true);
            av.SaveMlsGroupSession(add.NextSession, BaseTime + 30);
            using var upd = add.NextSession.CreateCommit([], forcePath: true);
            av.CommitOrderedAdvance(add.NextSession, upd.NextSession, alice.Chain, null,
                OrderedCommit.Create(upd.CommitPrivateMessageBytes), Proof(alice.Chain, BaseTime + 31), null, BaseTime + 31);
            Assert.False(av.HasPreviousReceiveState(ownerGid));

            // Remove + re-add of the same identity/signature key in the same leaf slot must not retain parent state.
            using var freshKp = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                MlsCredential.Basic(a2Acct.OwnDeviceId), a2Acct.MlsSigningPrivateSeed, a2Acct.MlsSigningPublicKey, 0, ulong.MaxValue);
            using var swap = upd.NextSession.CreateCommit([
                new Proposal(ProposalType.Remove, RemoveLeaf: 1),
                new Proposal(ProposalType.Add, AddKeyPackage: freshKp.KeyPackage)
            ], forcePath: true);
            Assert.Null(swap.NextSession.CapturePreviousReceiveState(upd.NextSession, BaseTime + 32));
        }
    }

    [Fact]
    public async Task LazyLoad_CorruptRetainedState_ForkSplicing_And_LegacySchemaMigration()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        using var bob = new Persona("bob");
        var relay = new TestRelay();
        byte[] bKey = RandomNumberGenerator.GetBytes(32);
        string bPath = dir.File("b.vault");

        using var av = EncryptedVault.OpenOrCreate(dir.File("a.vault"), RandomNumberGenerator.GetBytes(32));
        byte[] gid;
        string chatId;
        byte[] e1Msg, e1Prop, e2Msg;

        using (var bv = EncryptedVault.OpenOrCreate(bPath, bKey))
        {
            (gid, _, _) = SetupDirectPair(av, alice, bv, bob, relay);
            chatId = Convert.ToHexString(gid);
            using (var a1 = av.LoadMlsGroupSession(gid)!)
            {
                using var pClone = MlsGroupSession.ImportSnapshot(a1.ExportSnapshot());
                e1Prop = pClone.SealProposalMessage(new Proposal(ProposalType.Remove, RemoveLeaf: 1));
                e1Msg = a1.SealBucketedApplicationMessage(new AuthenticatedAppEvent("e1-0", gid,
                    alice.Account.AccountId, alice.Account.OwnDeviceId, 0, ApplicationEventKind.TextMessage,
                    "e1", null, BaseTime, null, null).Encode());
                for (int i = 1; i <= 3; i++)
                    _ = a1.SealApplicationMessage("skip"u8);
                av.SaveMlsGroupSession(a1, BaseTime);
            }
            // Give Bob 3 saved skipped keys in epoch 1 before advancing.
            using (var b1 = bv.LoadMlsGroupSession(gid)!)
            {
                using var b1Skipped = MlsGroupSession.ImportSnapshot(RewriteSnapshot(b1.ExportSnapshot(),
                    mutateSecretTree: (_, st) => st.GetChain(0, ContentType.Application).ConsumeReceiverKey(3)));
                bv.SaveMlsGroupSession(b1Skipped, BaseTime);
            }

            // Also verify fork splicing rejection at protocol level (two distinct commits from same parent).
            using (var b1 = bv.LoadMlsGroupSession(gid)!)
            using (var forkA = b1.CreateCommit([], forcePath: true))
            using (var forkB = b1.CreateCommit([], forcePath: true))
            {
                byte[] retainedA = forkA.NextSession.CapturePreviousReceiveState(b1, BaseTime + 5)!;
                Assert.Throws<InvalidDataException>(() => forkB.NextSession.AttachPreviousReceiveState(retainedA, BaseTime + 5, BaseTime + 5));
            }

            AdvanceBothOrdered(av, alice, bv, bob, gid, BaseTime + 10);
            Assert.Equal(3, bv.GetGroupSavedReceiveKeyCount(gid));

            using (var a2 = av.LoadMlsGroupSession(gid)!)
            {
                e2Msg = a2.SealBucketedApplicationMessage(new AuthenticatedAppEvent("e2-0", gid,
                    alice.Account.AccountId, alice.Account.OwnDeviceId, 0, ApplicationEventKind.TextMessage,
                    "current", null, BaseTime + 11, null, null).Encode());
                av.SaveMlsGroupSession(a2, BaseTime + 11);
            }

            // Corrupt the retained state_blob without changing its length or metadata.
            byte[] corrupt = ReadBlob(bv, "mls_previous_epochs", gid)!;
            corrupt[0] ^= 0xFF;
            bv.RunWriteTransaction((c, tx) =>
            {
                using var cmd = c.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE mls_previous_epochs SET state_blob = $b WHERE group_id_hex = $g;";
                cmd.Parameters.AddWithValue("$b", corrupt);
                cmd.Parameters.AddWithValue("$g", chatId);
                cmd.ExecuteNonQuery();
            });
        }

        // Reopen, receive epoch-2 message, epoch-1 handshake, and epoch-0 message: corrupt blob must NOT be loaded.
        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            Assert.True(bv.HasPreviousReceiveState(gid));
            byte[] fakeE0 = new PrivateMessage(gid, 0, ContentType.Application, [], new byte[28], new byte[64]).EncodeMlsMessage();
            relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e2Msg);
            relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e1Prop);
            relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), fakeE0);

            long t = BaseTime + 15;
            var d = await new MessagingEngine(bv, relay).ReceiveInboxAsync(bob.Chain,
                [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, t))],
                Proof(bob.Chain, t), t);
            Assert.Equal(1, d.ProcessedCount);
            Assert.Equal(2, d.QuarantinedCount);
            Assert.True(bv.HasPreviousReceiveState(gid)); // still untouched (lazy load)
            // Unauthenticated epoch-0 gap must not raise a visible conversation banner.
            Assert.Null(bv.BuildWorkspaceSnapshot(true, false).Conversations.Single().StatusNote);

            // Now deliver an epoch-1 application message -> loads, detects corruption, purges, preserves count = 3.
            byte[] e1Id = RandomNumberGenerator.GetBytes(16);
            relay.Inject(bob.Account.OwnDeviceId, e1Id, e1Msg);
            var d2 = await new MessagingEngine(bv, relay).ReceiveInboxAsync(bob.Chain,
                [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, t))],
                Proof(bob.Chain, t), t);
            Assert.Equal(0, d2.ProcessedCount);
            Assert.Equal(1, d2.QuarantinedCount);
            Assert.Equal("corrupt_previous_epoch", ReadDedupStatus(bv, e1Id));
            Assert.False(bv.HasPreviousReceiveState(gid));
            var corruptGap = Assert.Single(bv.GetReceiveGaps(gid), g => g.Kind == ReceiveGapKind.CorruptPreviousEpoch);
            Assert.Equal(3, corruptGap.MissingCount);
            Assert.True(corruptGap.IsAuthenticated);
            Assert.NotNull(bv.BuildWorkspaceSnapshot(true, false).Conversations.Single().StatusNote);

            // Tampered mls_groups.saved_key_count fails closed on load.
            ExecSql(bv, $"UPDATE mls_groups SET saved_key_count = 7 WHERE group_id_hex = '{chatId}';");
            Assert.Throws<InvalidDataException>(() => bv.LoadMlsGroupSession(gid));
        }

        // Tampered mls_previous_epochs.saved_key_count (0 while blob contains 2) is purged on attach.
        using (var bv2 = EncryptedVault.OpenOrCreate(dir.File("b2.vault"), bKey))
        using (var av2 = EncryptedVault.OpenOrCreate(dir.File("a2.vault"), RandomNumberGenerator.GetBytes(32)))
        {
            var (gid2, _, _) = SetupDirectPair(av2, alice, bv2, bob, new TestRelay());
            using (var s = bv2.LoadMlsGroupSession(gid2)!)
            using (var s2 = MlsGroupSession.ImportSnapshot(RewriteSnapshot(s.ExportSnapshot(),
                mutateSecretTree: (_, st) => st.GetChain(0, ContentType.Application).ConsumeReceiverKey(2))))
                bv2.SaveMlsGroupSession(s2, BaseTime);
            AdvanceBothOrdered(av2, alice, bv2, bob, gid2, BaseTime + 5);
            ExecSql(bv2, $"UPDATE mls_previous_epochs SET saved_key_count = 0 WHERE group_id_hex = '{Convert.ToHexString(gid2)}';");
            using var loaded = bv2.LoadMlsGroupSession(gid2)!;
            Assert.Equal(PreviousReceiveLoadStatus.Invalid,
                bv2.TryAttachPreviousReceiveState(loaded, BaseTime + 6, BaseTime + 6, out _));
            Assert.False(bv2.HasPreviousReceiveState(gid2));
        }

        // Legacy SQLCipher vault without saved_key_count backfills accurately on open.
        string legacyPath = dir.File("legacy.vault");
        byte[] legacyKey = RandomNumberGenerator.GetBytes(32);
        byte[] legacyGid = RandomNumberGenerator.GetBytes(32);
        byte[] obsoleteParentKey = RandomNumberGenerator.GetBytes(32);
        byte[] legacyBlob;
        using (var s = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, legacyGid,
            MlsCredential.Basic(bob.Account.OwnDeviceId), bob.Account.MlsSigningPrivateSeed, bob.Account.MlsSigningPublicKey))
        {
            using var kp = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                MlsCredential.Basic(alice.Account.OwnDeviceId), alice.Account.MlsSigningPrivateSeed, alice.Account.MlsSigningPublicKey, 0, ulong.MaxValue);
            using var add = s.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: kp.KeyPackage)]);
            legacyBlob = RewriteSnapshot(add.NextSession.ExportSnapshot(),
                mutateSecretTree: (_, st) => st.GetChain(1, ContentType.Application).ConsumeReceiverKey(4),
                legacyParentKey: obsoleteParentKey);
        }
        using (var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = legacyPath, Pooling = false }.ConnectionString))
        {
            conn.Open();
            using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA cipher = 'sqlcipher'; PRAGMA legacy = 4;";
            pragma.ExecuteNonQuery();
            byte[] keyLit = System.Text.Encoding.ASCII.GetBytes($"x'{Convert.ToHexString(legacyKey)}'");
            Assert.Equal(SQLitePCL.raw.SQLITE_OK, SQLitePCL.raw.sqlite3_key(conn.Handle!, keyLit));
            using var create = conn.CreateCommand();
            create.CommandText = """
                CREATE TABLE mls_groups (
                    group_id_hex TEXT PRIMARY KEY,
                    epoch INTEGER NOT NULL,
                    state_blob BLOB NOT NULL,
                    sent_since_update INTEGER NOT NULL DEFAULT 0,
                    last_update_at INTEGER NOT NULL,
                    updated_at INTEGER NOT NULL
                );
                INSERT INTO mls_groups VALUES ($g, 1, $b, 0, 100, 100);
                """;
            create.Parameters.AddWithValue("$g", Convert.ToHexString(legacyGid));
            create.Parameters.AddWithValue("$b", legacyBlob);
            create.ExecuteNonQuery();
        }
        using (var migrated = EncryptedVault.OpenExisting(legacyPath, legacyKey))
        {
            Assert.Equal(4, migrated.GetTotalSavedReceiveKeyCount());
            using var loaded = migrated.LoadMlsGroupSession(legacyGid)!;
            Assert.Equal(4, loaded.ActiveSavedReceiveKeyCount);
            byte[] persisted = ReadBlob(migrated, "mls_groups", legacyGid)!;
            Assert.True(persisted.AsSpan().IndexOf(obsoleteParentKey) < 0);
            Assert.Equal(persisted, loaded.ExportSnapshot());
        }
    }

    [Fact]
    public void WitnessedPeerRetirement_InvalidatesGroupAndPersistsTerminalHead()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        using var bob = new Persona("bob");
        using var av = EncryptedVault.OpenOrCreate(dir.File("a.vault"), RandomNumberGenerator.GetBytes(32));
        using var bv = EncryptedVault.OpenOrCreate(dir.File("b.vault"), RandomNumberGenerator.GetBytes(32));
        var (gid, _, _) = SetupDirectPair(av, alice, bv, bob, new TestRelay());
        AdvanceBothOrdered(av, alice, bv, bob, gid, BaseTime + 1);
        Assert.True(av.HasPreviousReceiveState(gid));

        long now = BaseTime + 2;
        var active = bob.Chain;
        byte[][] activeLog = bob.Log.ToArray();
        var retired = new ControlPayload(
            ControlRecordCodec.CurrentSchemaVersion, ControlRecordType.RetireAccount,
            active.AccountId, active.RecoveryGeneration, active.Sequence + 1, active.HeadDigest,
            active.ProtocolFloor, active.RecoveryPublicKey, active.AdminPublicKey, active.Handle,
            null, null, null, null, null, null, null, now);
        bob.Log.Add(ControlRecordCodec.SignAdminAction(bob.AdminPriv, retired));
        var terminal = ControlChainState.ReplayLog(bob.Log);
        Assert.Throws<CryptographicException>(() => av.SaveWitnessedPeerDirectory(
            bob.Fingerprint, bob.Log, Proof(active, now), now, allowNewPin: false));
        Assert.True(av.HasPreviousReceiveState(gid));
        Assert.False(av.SaveWitnessedPeerDirectory(
            bob.Fingerprint, bob.Log, Proof(terminal, now), now, allowNewPin: false));
        Assert.False(av.HasPreviousReceiveState(gid));
        Assert.False(av.HasMlsGroupSession(gid));
        Assert.Equal(terminal.HeadDigest, av.ReadPeerCheckpoint(terminal.AccountId)!.HeadDigest);
        Assert.Throws<InvalidDataException>(() => av.SaveWitnessedPeerDirectory(
            bob.Fingerprint, activeLog, Proof(active, now), now, allowNewPin: true));
    }

    [Fact]
    public async Task PreAdvanceDrain_ReachesTargetAfterDeferredMailboxPages()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        using var bob = new Persona("bob");
        var relay = new TestRelay();
        using var av = EncryptedVault.OpenOrCreate(dir.File("a.vault"), RandomNumberGenerator.GetBytes(32));
        using var bv = EncryptedVault.OpenOrCreate(dir.File("b.vault"), RandomNumberGenerator.GetBytes(32));
        var (gid, _, _) = SetupDirectPair(av, alice, bv, bob, relay);

        using var unrelated = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, RandomNumberGenerator.GetBytes(32),
            MlsCredential.Basic(alice.Account.OwnDeviceId), alice.Account.MlsSigningPrivateSeed, alice.Account.MlsSigningPublicKey);
        byte[] deferred = unrelated.SealApplicationMessage("another chat"u8.ToArray());
        int deferredCount = MessagingEngine.MaxPagesPerDrain * MessagingEngine.PullBatchLimit + 1;
        for (int i = 0; i < deferredCount; i++)
            relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), deferred);

        string chatId = Convert.ToHexString(gid);
        await new MessagingEngine(av, relay).EnqueueAndSendTextAsync(chatId, gid, bob.Account.AccountId,
            alice.Chain, bob.Chain, Proof(alice.Chain, BaseTime), Proof(bob.Chain, BaseTime), "after the backlog", null, BaseTime);
        var result = await new MessagingEngine(bv, relay).DrainDirectEpochAsync(chatId, gid,
            bob.Chain, alice.Chain, Proof(bob.Chain, BaseTime), Proof(alice.Chain, BaseTime), BaseTime, CancellationToken.None);

        Assert.False(result.ExhaustedScanBudget);
        Assert.Equal(1, result.ProcessedCount);
        Assert.Equal(deferredCount, result.DeferredCount);
        Assert.Equal(deferredCount, relay.Count(bob.Account.OwnDeviceId));
    }

    [Fact]
    public async Task ForwardSkip128_CrossEpoch512_And_GapEvictionPriority()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        using var bob = new Persona("bob");
        var relay = new TestRelay();
        byte[] bKey = RandomNumberGenerator.GetBytes(32);
        string bPath = dir.File("b.vault");

        using var av = EncryptedVault.OpenOrCreate(dir.File("a.vault"), RandomNumberGenerator.GetBytes(32));
        using var bv = EncryptedVault.OpenOrCreate(bPath, bKey);
        var (gid, _, _) = SetupDirectPair(av, alice, bv, bob, relay);
        string chatId = Convert.ToHexString(gid);
        var be = new MessagingEngine(bv, relay);

        static byte[] SealAt(MlsGroupSession s, byte[] gid, Persona p, string id, long t) =>
            s.SealApplicationMessage(new AuthenticatedAppEvent(id, gid, p.Account.AccountId, p.Account.OwnDeviceId,
                t, ApplicationEventKind.TextMessage, id, null, t, null, null).Encode());

        // Fast-forward sender ratchet to seal specific generations without signing 500 throwaway payloads.
        static byte[] SealAfterAdvancingSender(ref MlsGroupSession sender, uint targetGen, byte[] gid, Persona p, string id, long t)
        {
            byte[] snap = RewriteSnapshot(sender.ExportSnapshot(), mutateSecretTree: (_, st) =>
            {
                var chain = st.GetChain(0, ContentType.Application);
                while (chain.NextGeneration < targetGen)
                {
                    var (_, k, n) = chain.NextSenderKey();
                    CryptographicOperations.ZeroMemory(k);
                    CryptographicOperations.ZeroMemory(n);
                }
            });
            sender.Dispose();
            sender = MlsGroupSession.ImportSnapshot(snap);
            return SealAt(sender, gid, p, id, t);
        }

        byte[] e1g0, e1g129, e1g258, e1g387, e1g389;
        var a1 = av.LoadMlsGroupSession(gid)!;
        try
        {
            e1g0 = SealAfterAdvancingSender(ref a1, 0, gid, alice, "e1-0", BaseTime);
            e1g129 = SealAfterAdvancingSender(ref a1, 129, gid, alice, "e1-129", BaseTime);
            e1g258 = SealAfterAdvancingSender(ref a1, 258, gid, alice, "e1-258", BaseTime);
            e1g387 = SealAfterAdvancingSender(ref a1, 387, gid, alice, "e1-387", BaseTime);
            e1g389 = SealAfterAdvancingSender(ref a1, 389, gid, alice, "e1-389", BaseTime);
            av.SaveMlsGroupSession(a1, BaseTime);
        }
        finally { a1.Dispose(); }

        // A skip beyond the budget is deferred without deriving keys or claiming sender authentication.
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e1g129);
        var skipDrain = await be.ReceiveInboxAsync(bob.Chain,
            [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, BaseTime))],
            Proof(bob.Chain, BaseTime), BaseTime);
        Assert.Equal(0, skipDrain.ProcessedCount);
        Assert.Equal(1, skipDrain.DeferredCount);
        Assert.Equal(0, bv.GetGroupSavedReceiveKeyCount(gid));
        Assert.False(bv.RequiresGroupRejoin(gid));
        var fsGap = Assert.Single(bv.GetReceiveGaps(gid), g => g.Kind == ReceiveGapKind.ForwardSkipExceeded);
        Assert.Equal(0u, fsGap.FromGeneration);
        Assert.Equal(128u, fsGap.ToGeneration);
        Assert.Equal(129, fsGap.MissingCount);
        Assert.False(fsGap.IsAuthenticated);
        Assert.Null(bv.BuildWorkspaceSnapshot(true, false).Conversations.Single().StatusNote);

        // Once gen 0 arrives (nextGen = 1), gen 129 is within 128 (129 - 1 = 128) and resolves ForwardSkipExceeded.
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e1g0);
        Assert.Equal(2, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
            Proof(bob.Chain, BaseTime), Proof(alice.Chain, BaseTime), 0, BaseTime));
        Assert.False(bv.RequiresGroupRejoin(gid));
        Assert.Equal(128, bv.GetGroupSavedReceiveKeyCount(gid));

        // Fill epoch 1 to 384 saved keys (128 + 128 + 128), then advance to epoch 2.
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e1g258);
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e1g387);
        Assert.Equal(2, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
            Proof(bob.Chain, BaseTime), Proof(alice.Chain, BaseTime), 0, BaseTime));
        Assert.Equal(384, bv.GetGroupSavedReceiveKeyCount(gid));

        long t2 = BaseTime + 10;
        AdvanceBothOrdered(av, alice, bv, bob, gid, t2);
        Assert.Equal(384, bv.GetGroupSavedReceiveKeyCount(gid));

        byte[] e2g0, e2g128, e2g129, e2g130, e2g132;
        var a2 = av.LoadMlsGroupSession(gid)!;
        try
        {
            e2g0 = SealAfterAdvancingSender(ref a2, 0, gid, alice, "e2-0", t2);
            e2g128 = SealAfterAdvancingSender(ref a2, 128, gid, alice, "e2-128", t2);
            e2g129 = SealAfterAdvancingSender(ref a2, 129, gid, alice, "e2-129", t2);
            e2g130 = SealAfterAdvancingSender(ref a2, 130, gid, alice, "e2-130", t2);
            e2g132 = SealAfterAdvancingSender(ref a2, 132, gid, alice, "e2-132", t2);
            av.SaveMlsGroupSession(a2, t2);
        }
        finally { a2.Dispose(); }

        // 384 (retained, unloaded) + 128 (active) == 512 succeeds.
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e2g128);
        Assert.Equal(1, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
            Proof(bob.Chain, t2), Proof(alice.Chain, t2), 0, t2));
        Assert.Equal(512, bv.GetGroupSavedReceiveKeyCount(gid));

        // Epoch-2 gen 130 (gap 1 -> 513) and epoch-1 gen 389 (gap 1 -> 513) are both deferred.
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e2g130);
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e1g389);
        var fullDrain = await be.ReceiveInboxAsync(bob.Chain,
            [new PeerMessagingContext(chatId, gid, alice.Chain, Proof(alice.Chain, t2))],
            Proof(bob.Chain, t2), t2);
        Assert.Equal(0, fullDrain.ProcessedCount);
        Assert.Equal(2, fullDrain.DeferredCount);
        Assert.Equal(512, bv.GetGroupSavedReceiveKeyCount(gid));
        Assert.Contains(bv.GetReceiveGaps(gid), g => g.Kind == ReceiveGapKind.SkippedKeyBudgetExhausted && g.Epoch == 2);
        Assert.Contains(bv.GetReceiveGaps(gid), g => g.Kind == ReceiveGapKind.SkippedKeyBudgetExhausted && g.Epoch == 1);

        // In-order epoch-2 gen 129 (gap 0) still succeeds at 512, then unblocks gen 130 (also gap 0).
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e2g129);
        Assert.Equal(2, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
            Proof(bob.Chain, t2), Proof(alice.Chain, t2), 0, t2));
        Assert.Equal(512, bv.GetGroupSavedReceiveKeyCount(gid));

        // Consuming saved epoch-2 gen 0 drops count to 511, freeing 1 slot for epoch-1 gen 389.
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e2g0);
        Assert.Equal(2, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
            Proof(bob.Chain, t2), Proof(alice.Chain, t2), 0, t2));
        Assert.Equal(512, bv.GetGroupSavedReceiveKeyCount(gid));

        // Epoch-2 gen 132 (gap 1) blocks until epoch 1 expires 24h later and frees 385 retained keys.
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e2g132);
        Assert.Equal(0, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
            Proof(bob.Chain, t2), Proof(alice.Chain, t2), 0, t2));
        long tExp = t2 + 86_400;
        Assert.Equal(1, await be.ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
            Proof(bob.Chain, tExp), Proof(alice.Chain, tExp), 0, tExp));
        Assert.Equal(128, bv.GetGroupSavedReceiveKeyCount(gid));
        Assert.Contains(bv.GetReceiveGaps(gid), g => g.Kind == ReceiveGapKind.UnrecoverableSkippedKeys && g.Epoch == 1 && g.MissingCount == 385);

        // Flooding 100 unauthenticated gaps stays capped at 64 and cannot evict the authenticated loss record.
        for (ulong ep = 100; ep < 200; ep++)
            bv.RecordReceiveGap(gid, ep, null, ReceiveGapKind.UnavailableEpoch, null, null, 1, false, false, tExp + (long)ep);
        var allGaps = bv.GetReceiveGaps(gid, includeResolved: true);
        Assert.Equal(EncryptedVault.MaxReceiveGapsPerGroup, allGaps.Count);
        Assert.Contains(allGaps, g => g.Kind == ReceiveGapKind.UnrecoverableSkippedKeys && g.Epoch == 1 && g.IsAuthenticated);
    }

    [Fact]
    public async Task Global4096SavedKeyBound_AcrossActiveAndRetainedGroups_SurvivesReopen()
    {
        using var dir = new TempDir();
        using var bob = new Persona("bob");
        using var alice = new Persona("alice");
        using var dave = new Persona("dave");
        var relay = new TestRelay();
        byte[] bKey = RandomNumberGenerator.GetBytes(32);
        string bPath = dir.File("b.vault");

        static void Fill512(SecretTree st, uint leaf)
        {
            var chain = st.GetChain(leaf, ContentType.Application);
            foreach (uint g in new uint[] { 128, 257, 386, 515 })
            {
                var (k, n) = chain.ConsumeReceiverKey(g);
                CryptographicOperations.ZeroMemory(k);
                CryptographicOperations.ZeroMemory(n);
            }
        }

        using var av = EncryptedVault.OpenOrCreate(dir.File("a.vault"), RandomNumberGenerator.GetBytes(32));
        using var dv = EncryptedVault.OpenOrCreate(dir.File("d.vault"), RandomNumberGenerator.GetBytes(32));
        byte[] gidAB, gidDB;
        byte[] aliceE1g0, daveG0, daveG2, daveG10;

        using (var bv = EncryptedVault.OpenOrCreate(bPath, bKey))
        {
            (gidAB, _, _) = SetupDirectPair(av, alice, bv, bob, relay);
            dv.SaveInitialAccount(dave.Account, dave.Log, dave.Chain);
            (gidDB, _, _) = SetupDirectPair(dv, dave, bv, bob, relay, initAccounts: false);

            // 7 background groups with 512 active saved keys each = 3584.
            for (int i = 0; i < 7; i++)
            {
                byte[] bgId = RandomNumberGenerator.GetBytes(32);
                using var g0 = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, bgId,
                    MlsCredential.Basic(bob.Account.OwnDeviceId), bob.Account.MlsSigningPrivateSeed, bob.Account.MlsSigningPublicKey);
                using var kp = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                    MlsCredential.Basic(alice.Account.OwnDeviceId), alice.Account.MlsSigningPrivateSeed, alice.Account.MlsSigningPublicKey, 0, ulong.MaxValue);
                using var add = g0.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: kp.KeyPackage)]);
                using var filled = MlsGroupSession.ImportSnapshot(RewriteSnapshot(add.NextSession.ExportSnapshot(),
                    mutateSecretTree: (_, st) => Fill512(st, 1)));
                bv.SaveMlsGroupSession(filled, BaseTime);
            }

            // Group 8 (Alice-Bob): seal gen 0, fill 512 skipped keys in epoch 1, then advance to epoch 2 so 512 live in mls_previous_epochs.
            using (var a1 = av.LoadMlsGroupSession(gidAB)!)
            {
                aliceE1g0 = a1.SealApplicationMessage(new AuthenticatedAppEvent("a-0", gidAB,
                    alice.Account.AccountId, alice.Account.OwnDeviceId, 0, ApplicationEventKind.TextMessage,
                    "saved-0", null, BaseTime, null, null).Encode());
                av.SaveMlsGroupSession(a1, BaseTime);
            }
            using (var b1 = bv.LoadMlsGroupSession(gidAB)!)
            using (var b1Filled = MlsGroupSession.ImportSnapshot(RewriteSnapshot(b1.ExportSnapshot(),
                mutateSecretTree: (_, st) => Fill512(st, 0))))
                bv.SaveMlsGroupSession(b1Filled, BaseTime);
            AdvanceBothOrdered(av, alice, bv, bob, gidAB, BaseTime + 10);

            Assert.Equal(EncryptedVault.MaxSavedKeysGlobal, bv.GetTotalSavedReceiveKeyCount());

            // Direct SaveMlsGroupSession adding even 1 key over 4096 is rejected.
            using (var extra0 = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, RandomNumberGenerator.GetBytes(32),
                MlsCredential.Basic(bob.Account.OwnDeviceId), bob.Account.MlsSigningPrivateSeed, bob.Account.MlsSigningPublicKey))
            using (var kp = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                MlsCredential.Basic(alice.Account.OwnDeviceId), alice.Account.MlsSigningPrivateSeed, alice.Account.MlsSigningPublicKey, 0, ulong.MaxValue))
            using (var add = extra0.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: kp.KeyPackage)]))
            using (var one = MlsGroupSession.ImportSnapshot(RewriteSnapshot(add.NextSession.ExportSnapshot(),
                mutateSecretTree: (_, st) => st.GetChain(1, ContentType.Application).ConsumeReceiverKey(1))))
                Assert.Throws<CryptographicException>(() => bv.SaveMlsGroupSession(one, BaseTime + 10));

            using (var d1 = dv.LoadMlsGroupSession(gidDB)!)
            {
                byte[] SealD(string id) => d1.SealApplicationMessage(new AuthenticatedAppEvent(id, gidDB,
                    dave.Account.AccountId, dave.Account.OwnDeviceId, 1, ApplicationEventKind.TextMessage,
                    id, null, BaseTime + 10, null, null).Encode());
                daveG0 = SealD("d0");
                _ = SealD("d1");
                daveG2 = SealD("d2");
                for (int i = 3; i < 10; i++) _ = SealD($"d{i}");
                daveG10 = SealD("d10");
                dv.SaveMlsGroupSession(d1, BaseTime + 10);
            }
        }

        using (var bv = EncryptedVault.OpenExisting(bPath, bKey))
        {
            Assert.Equal(4096, bv.GetTotalSavedReceiveKeyCount());
            string chatAB = Convert.ToHexString(gidAB);
            string chatDB = Convert.ToHexString(gidDB);
            var be = new MessagingEngine(bv, relay);
            long t = BaseTime + 20;

            // In-order d0 (gap 0) succeeds at 4096; d2 (gap 1 -> 4097) is deferred.
            relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), daveG0);
            relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), daveG2);
            var d = await be.ReceiveInboxAsync(bob.Chain,
                [new PeerMessagingContext(chatDB, gidDB, dave.Chain, Proof(dave.Chain, t))],
                Proof(bob.Chain, t), t);
            Assert.Equal(1, d.ProcessedCount);
            Assert.Equal(1, d.DeferredCount);
            Assert.Equal(4096, bv.GetTotalSavedReceiveKeyCount());

            // Consuming 1 retained previous-epoch key in Alice's group frees 1 global slot for Dave's d2.
            relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), aliceE1g0);
            Assert.Equal(1, await be.ReceivePendingAsync(chatAB, gidAB, bob.Chain, alice.Chain,
                Proof(bob.Chain, t), Proof(alice.Chain, t), 0, t));
            Assert.Equal(4095, bv.GetTotalSavedReceiveKeyCount());
            Assert.Equal(1, await be.ReceivePendingAsync(chatDB, gidDB, bob.Chain, dave.Chain,
                Proof(bob.Chain, t), Proof(dave.Chain, t), 0, t));
            Assert.Equal(4096, bv.GetTotalSavedReceiveKeyCount());

            // d10 (gap 7) waits until Alice's retained epoch expires and releases 511 keys.
            relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), daveG10);
            Assert.Equal(0, await be.ReceivePendingAsync(chatDB, gidDB, bob.Chain, dave.Chain,
                Proof(bob.Chain, t), Proof(dave.Chain, t), 0, t));
            long tExp = BaseTime + 10 + 86_400;
            Assert.Equal(1, await be.ReceivePendingAsync(chatDB, gidDB, bob.Chain, dave.Chain,
                Proof(bob.Chain, tExp), Proof(dave.Chain, tExp), 0, tExp));
            Assert.Equal(3584 + 1 + 7, bv.GetTotalSavedReceiveKeyCount());
        }
    }

    [Fact]
    public async Task ConcurrentSessionTokenConflict_InFlightAuthorityChange_And_HandshakeGapBlock()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        using var bob = new Persona("bob");
        var relay = new TestRelay();
        using var av = EncryptedVault.OpenOrCreate(dir.File("a.vault"), RandomNumberGenerator.GetBytes(32));
        using var bv = EncryptedVault.OpenOrCreate(dir.File("b.vault"), RandomNumberGenerator.GetBytes(32));
        var (gid, _, _) = SetupDirectPair(av, alice, bv, bob, relay);
        string chatId = Convert.ToHexString(gid);

        byte[] e1a, e1b;
        using (var a1 = av.LoadMlsGroupSession(gid)!)
        {
            e1a = a1.SealApplicationMessage(new AuthenticatedAppEvent("c-a", gid, alice.Account.AccountId,
                alice.Account.OwnDeviceId, 1, ApplicationEventKind.EditMessage, "a", "missing", BaseTime, null, null).Encode());
            e1b = a1.SealApplicationMessage(new AuthenticatedAppEvent("c-b", gid, alice.Account.AccountId,
                alice.Account.OwnDeviceId, 2, ApplicationEventKind.EditMessage, "b", "missing", BaseTime, null, null).Encode());
            av.SaveMlsGroupSession(a1, BaseTime);
        }
        long t = BaseTime + 10;
        AdvanceBothOrdered(av, alice, bv, bob, gid, t);

        // Two callers load the same previous-epoch state concurrently (bypassing MessagingGate).
        using var l1 = bv.LoadMlsGroupSessionWithDigest(gid)!;
        using var l2 = bv.LoadMlsGroupSessionWithDigest(gid)!;
        Assert.Equal(PreviousReceiveLoadStatus.Attached, bv.TryAttachPreviousReceiveState(l1.Session, t, t, out byte[]? p1));
        Assert.Equal(PreviousReceiveLoadStatus.Attached, bv.TryAttachPreviousReceiveState(l2.Session, t, t, out byte[]? p2));
        l1.PreviousDigest = p1;
        l2.PreviousDigest = p2;

        var o1 = l1.Session.TryOpenPrivateMessageForReceive(e1a, t, 512);
        var o2 = l2.Session.TryOpenPrivateMessageForReceive(e1b, t, 512);
        Assert.Equal(MlsOpenStatus.Opened, o1.Status);
        Assert.Equal(MlsOpenStatus.Opened, o2.Status);

        var guard = new DirectAuthorityGuard(bob.Account.AccountId, bob.Chain.HeadDigest,
            alice.Account.AccountId, alice.Chain.HeadDigest, alice.Chain.RecoveryPublicKey, t, t);
        bv.CommitMessageChange(RandomNumberGenerator.GetBytes(16), SHA384.HashData(e1a), 1, chatId,
            alice.Account.AccountId, ApplicationEventKind.EditMessage, "missing", "a", t, "edit-a", t, l1.Session, o1.Metadata, t, guard, l1.Token);
        // Stale token l2 must fail instead of overwriting l1's consumed generation 0.
        Assert.Throws<InvalidOperationException>(() =>
            bv.CommitMessageChange(RandomNumberGenerator.GetBytes(16), SHA384.HashData(e1b), 2, chatId,
                alice.Account.AccountId, ApplicationEventKind.EditMessage, "missing", "b", t, "edit-b", t, l2.Session, o2.Metadata, t, guard, l2.Token));

        // In-flight peer authority change during PullInboxAsync defers the envelope without accepting or acking.
        var staleAliceChain = alice.Chain;
        var staleAliceProof = Proof(staleAliceChain, t);
        relay.Inject(bob.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), e1b);
        relay.OnBeforePull = () =>
        {
            alice.Rename("alice_v2", t + 1);
            Assert.True(bv.SaveWitnessedPeerDirectory(alice.Fingerprint, alice.Log, Proof(alice.Chain, t + 1), t + 1, allowNewPin: false));
        };
        var drain = await new MessagingEngine(bv, relay).ReceiveInboxAsync(bob.Chain,
            [new PeerMessagingContext(chatId, gid, staleAliceChain, staleAliceProof)],
            Proof(bob.Chain, t), t);
        Assert.Equal(0, drain.ProcessedCount);
        Assert.Equal(1, drain.DeferredCount);
        Assert.Equal(1, relay.Count(bob.Account.OwnDeviceId));

        // Blocking handshake gap prevents sending and reports explicit rejoin requirement.
        bv.RecordReceiveGap(gid, 2, 0, ReceiveGapKind.HandshakeGap, 0, 200, 201,
            requiresRejoin: true, isAuthenticated: true, t + 2);
        Assert.True(bv.RequiresGroupRejoin(gid));
        var send = await new MessagingEngine(bv, relay).EnqueueAndSendTextAsync(chatId, gid, alice.Account.AccountId,
            bob.Chain, alice.Chain, Proof(bob.Chain, t + 2), Proof(alice.Chain, t + 2), "blocked", null, t + 2);
        Assert.Equal(MessageDeliveryState.WaitingProof, send.State);
        Assert.Contains("Reconnect chat", bv.BuildWorkspaceSnapshot(true, false).Conversations.Single().StatusNote!);

        // Advancing the epoch clears requires_rejoin while keeping the historical gap record visible.
        av.ApplyWitnessedControlLog(alice.Log, Proof(alice.Chain, t + 2), t + 2);
        AdvanceBothOrdered(av, alice, bv, bob, gid, t + 3);
        Assert.False(bv.RequiresGroupRejoin(gid));
        Assert.Contains(bv.GetReceiveGaps(gid), g => g.Kind == ReceiveGapKind.HandshakeGap && !g.RequiresRejoin && !g.IsResolved);
    }

    [Fact]
    public async Task OwnDeviceRevocation_SiblingDelayedReceive_LifecyclePurge_And_SenderExhaustion()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        using var bob = new Persona("bob");
        var relay = new TestRelay();
        long t0 = BaseTime;
        var bob2Acct = bob.AddDevice("Phone", t0);

        using var av = EncryptedVault.OpenOrCreate(dir.File("a.vault"), RandomNumberGenerator.GetBytes(32));
        using var b1v = EncryptedVault.OpenOrCreate(dir.File("b1.vault"), RandomNumberGenerator.GetBytes(32));
        using var b2v = EncryptedVault.OpenOrCreate(dir.File("b2.vault"), RandomNumberGenerator.GetBytes(32));
        av.SaveInitialAccount(alice.Account, alice.Log, alice.Chain);
        var b1Stored = bob.Account with { ControlChainHeadDigest = bob.Chain.HeadDigest, HighWaterSequence = bob.Chain.Sequence };
        b1v.SaveInitialAccount(b1Stored, bob.Log, bob.Chain);
        b2v.SaveInitialAccount(bob2Acct, bob.Log, bob.Chain);

        Assert.True(av.SaveWitnessedPeerDirectory(bob.Fingerprint, bob.Log, Proof(bob.Chain, t0), t0, true));
        Assert.True(b1v.SaveWitnessedPeerDirectory(alice.Fingerprint, alice.Log, Proof(alice.Chain, t0), t0, true));
        Assert.True(b2v.SaveWitnessedPeerDirectory(alice.Fingerprint, alice.Log, Proof(alice.Chain, t0), t0, true));

        byte[] aCap = RandomNumberGenerator.GetBytes(32);
        byte[] b1Cap = RandomNumberGenerator.GetBytes(32);
        byte[] b2Cap = RandomNumberGenerator.GetBytes(32);
        relay.Register(alice.Account.OwnDeviceId, aCap);
        relay.Register(b1Stored.OwnDeviceId, b1Cap);
        relay.Register(bob2Acct.OwnDeviceId, b2Cap);
        InstallGrant(av, alice.Account, alice.Chain, b1Stored, bob.Chain, b1Cap, t0);
        InstallGrant(av, alice.Account, alice.Chain, bob2Acct, bob.Chain, b2Cap, t0);
        InstallGrant(b1v, b1Stored, bob.Chain, alice.Account, alice.Chain, aCap, t0);
        InstallGrant(b2v, bob2Acct, bob.Chain, alice.Account, alice.Chain, aCap, t0);

        byte[] gid = PairingCeremony.DeriveCanonicalDirectGroupId(alice.Account.AccountId, bob.Account.AccountId, 1, 1);
        string chatId = Convert.ToHexString(gid);
        using (var kp1 = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
            MlsCredential.Basic(b1Stored.OwnDeviceId), b1Stored.MlsSigningPrivateSeed, b1Stored.MlsSigningPublicKey, 0, ulong.MaxValue))
        using (var kp2 = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
            MlsCredential.Basic(bob2Acct.OwnDeviceId), bob2Acct.MlsSigningPrivateSeed, bob2Acct.MlsSigningPublicKey, 0, ulong.MaxValue))
        using (var g0 = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, gid,
            MlsCredential.Basic(alice.Account.OwnDeviceId), alice.Account.MlsSigningPrivateSeed, alice.Account.MlsSigningPublicKey))
        using (var add = g0.CreateCommit([
            new Proposal(ProposalType.Add, AddKeyPackage: kp1.KeyPackage),
            new Proposal(ProposalType.Add, AddKeyPackage: kp2.KeyPackage)
        ], forcePath: true))
        using (var j1 = MlsGroupSession.JoinFromWelcome(add.WelcomeBytes!, kp1))
        using (var j2 = MlsGroupSession.JoinFromWelcome(add.WelcomeBytes!, kp2))
        {
            av.SaveMlsGroupSession(add.NextSession, t0);
            b1v.SaveMlsGroupSession(j1, t0);
            b2v.SaveMlsGroupSession(j2, t0);
        }

        // Bob2 seals a sibling-fanout message in epoch 1 before all 3 advance to epoch 2.
        byte[] siblingE1;
        using (var b2s = b2v.LoadMlsGroupSession(gid)!)
        {
            siblingE1 = b2s.SealBucketedApplicationMessage(new AuthenticatedAppEvent("sib-1", gid,
                bob.Account.AccountId, bob2Acct.OwnDeviceId, 1, ApplicationEventKind.TextMessage,
                "from-phone", null, t0 + 1, null, null).Encode());
            b2v.SaveMlsGroupSession(b2s, t0 + 1);
        }

        long t1 = t0 + 10;
        var w = AdvanceBothOrdered(av, alice, b1v, bob, gid, t1);
        using (var b2p = b2v.LoadMlsGroupSession(gid)!)
        using (var b2n = b2p.ProcessCommit(b2p.OpenPrivateMessage(w.Bytes), nowUnixSeconds: (ulong)t1))
            b2v.CommitOrderedAdvance(b2p, b2n, bob.Chain, alice.Chain, w, Proof(bob.Chain, t1), Proof(alice.Chain, t1), t1);
        Assert.True(b2v.HasPreviousReceiveState(gid));

        // Bob1 receives delayed sibling epoch-1 message: Synced, not unread, receipt sealed in epoch 2 with IsSibling = true.
        relay.Inject(b1Stored.OwnDeviceId, RandomNumberGenerator.GetBytes(16), siblingE1);
        Assert.Equal(1, await new MessagingEngine(b1v, relay).ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
            Proof(bob.Chain, t1 + 1), Proof(alice.Chain, t1 + 1), 0, t1 + 1));
        var msg = b1v.BuildWorkspaceSnapshot(true, false).Conversations.Single().Messages.Single();
        Assert.Equal(MessageDeliveryState.Synced, msg.Delivery);
        Assert.False(msg.IsUnread);
        var receipts = b1v.GetPendingOutboxAttempts();
        Assert.Equal(2, receipts.Count);
        var sibReceipt = Assert.Single(receipts, a => a.IsSibling);
        Assert.Equal(alice.Account.OwnDeviceId, Assert.Single(receipts, a => !a.IsSibling).TargetDeviceId);
        Assert.True(PrivateMessage.TryPeekGroupId(sibReceipt.SealedBytes, out _, out ulong srEpoch));
        Assert.Equal(2UL, srEpoch);

        // AdvanceHighWaterFloors purges expired retained state on Alice.
        Assert.True(av.HasPreviousReceiveState(gid));
        av.AdvanceHighWaterFloors(alice.Chain.RecoveryGeneration, alice.Chain.Sequence,
            alice.Chain.DeletionFloor, t1 + 86_400, alice.Chain.HeadDigest);
        Assert.False(av.HasPreviousReceiveState(gid));

        // EnqueueAndSendTextAsync purges expired retained state on Bob1.
        Assert.True(b1v.HasPreviousReceiveState(gid));
        long tExp = t1 + 86_400;
        var sent = await new MessagingEngine(b1v, relay).EnqueueAndSendTextAsync(chatId, gid, alice.Account.AccountId,
            bob.Chain, alice.Chain, Proof(bob.Chain, tExp), Proof(alice.Chain, tExp), "hi-later", null, tExp);
        Assert.Equal(MessageDeliveryState.Sent, sent.State);
        Assert.False(b1v.HasPreviousReceiveState(gid));

        // Own-device revocation on Bob2 retires Bob2 and deletes its retained previous-epoch state.
        long tRev = t1 + 20;
        bob.RevokeDevice(bob2Acct.OwnDeviceId, tRev);
        b2v.ApplyWitnessedControlLog(bob.Log, Proof(bob.Chain, tRev), tRev);
        Assert.False(b2v.HasPreviousReceiveState(gid));
        Assert.True(b2v.LoadAccountState()!.IsRetired);
        Assert.Equal(0, await new MessagingEngine(b2v, relay).ReceivePendingAsync(chatId, gid, bob.Chain, alice.Chain,
            Proof(bob.Chain, tRev), Proof(alice.Chain, tRev), 0, tRev));

        // Own-sender generation exhaustion prevents sending and defers incoming text (cannot seal receipt) without loss.
        using var alice2 = new Persona("alice2");
        using var carol = new Persona("carol");
        using var a2v = EncryptedVault.OpenOrCreate(dir.File("a2.vault"), RandomNumberGenerator.GetBytes(32));
        using var cv = EncryptedVault.OpenOrCreate(dir.File("c.vault"), RandomNumberGenerator.GetBytes(32));
        var (gid2, _, _) = SetupDirectPair(a2v, alice2, cv, carol, relay);
        string chat2 = Convert.ToHexString(gid2);
        byte[] incoming;
        using (var a2s = a2v.LoadMlsGroupSession(gid2)!)
        {
            incoming = a2s.SealApplicationMessage(new AuthenticatedAppEvent("inc-1", gid2,
                alice2.Account.AccountId, alice2.Account.OwnDeviceId, 0, ApplicationEventKind.TextMessage,
                "wait-for-epoch", null, t0, null, null).Encode());
        }
        using (var cs = cv.LoadMlsGroupSession(gid2)!)
        {
            using var exhausted = MlsGroupSession.ImportSnapshot(RewriteSnapshot(cs.ExportSnapshot(),
                mutateSecretTree: (suite, st) =>
                {
                    var cur = st.GetChain(cs.OwnLeafIndex, ContentType.Application);
                    st.ReplaceChain(cs.OwnLeafIndex, ContentType.Application, cur,
                        new LeafRatchetChain(suite, RandomNumberGenerator.GetBytes(suite.HashSize), uint.MaxValue));
                }));
            cv.SaveMlsGroupSession(exhausted, t0);
        }
        var ce = new MessagingEngine(cv, relay);
        var blockedSend = await ce.EnqueueAndSendTextAsync(chat2, gid2, alice2.Account.AccountId,
            carol.Chain, alice2.Chain, Proof(carol.Chain, t0), Proof(alice2.Chain, t0), "nope", null, t0);
        Assert.Equal(MessageDeliveryState.WaitingProof, blockedSend.State);
        Assert.True(cv.RequiresGroupRejoin(gid2));

        relay.Inject(carol.Account.OwnDeviceId, RandomNumberGenerator.GetBytes(16), incoming);
        var def = await ce.ReceiveInboxAsync(carol.Chain,
            [new PeerMessagingContext(chat2, gid2, alice2.Chain, Proof(alice2.Chain, t0))],
            Proof(carol.Chain, t0), t0);
        Assert.Equal(0, def.ProcessedCount);
        Assert.Equal(1, def.DeferredCount);
        Assert.Equal(1, relay.Count(carol.Account.OwnDeviceId));
    }

    [Fact]
    public void OwnerUnsupportedEvent_ConsumesKeyOnce_And_ImportSnapshot_RejectsHugeCounts()
    {
        using var dir = new TempDir();
        using var alice = new Persona("alice");
        var a2 = alice.AddDevice("Tablet", BaseTime);
        using var av = EncryptedVault.OpenOrCreate(dir.File("a.vault"), RandomNumberGenerator.GetBytes(32));
        var a1 = alice.Account with { ControlChainHeadDigest = alice.Chain.HeadDigest, HighWaterSequence = alice.Chain.Sequence };
        av.SaveInitialAccount(a1, alice.Log, alice.Chain);

        byte[] ownerGid = OwnerGroupAdmission.GroupId(alice.Chain);
        using var kp = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
            MlsCredential.Basic(a2.OwnDeviceId), a2.MlsSigningPrivateSeed, a2.MlsSigningPublicKey, 0, ulong.MaxValue);
        using var g0 = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, ownerGid,
            MlsCredential.Basic(a1.OwnDeviceId), a1.MlsSigningPrivateSeed, a1.MlsSigningPublicKey);
        using var add = g0.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: kp.KeyPackage)], forcePath: true);
        using var a2Sess = MlsGroupSession.JoinFromWelcome(add.WelcomeBytes!, kp);
        av.SaveMlsGroupSession(add.NextSession, BaseTime);

        byte[] ct = a2Sess.SealApplicationMessage(EncodeRawAppEvent("own-u1", ownerGid,
            alice.Account.AccountId, a2.OwnDeviceId, 1, 88, "", BaseTime));
        using (var loaded = av.LoadMlsGroupSessionWithDigest(ownerGid)!)
        {
            var open = loaded.Session.TryOpenPrivateMessageForReceive(ct, null, 512);
            Assert.Equal(MlsOpenStatus.Opened, open.Status);
            Assert.True(av.CommitOwnerUnsupportedEvent(alice.Chain, Proof(alice.Chain, BaseTime),
                a1.OwnDeviceId, a2.OwnDeviceId, RandomNumberGenerator.GetBytes(16), SHA384.HashData(ct), 1,
                "own-u1", 88, "unsupported_owner_event", loaded.Session, open.Metadata, BaseTime, loaded.Token));
        }
        Assert.Single(av.GetUnsupportedEvents(ownerGid));
        using (var reopened = av.LoadMlsGroupSession(ownerGid)!)
        {
            var replay = reopened.TryOpenPrivateMessageForReceive(ct, null, 512);
            Assert.Equal(MlsOpenStatus.RatchetRejected, replay.Status);
            Assert.Equal(MlsRatchetFailureKind.ReplayOrConsumed, replay.RatchetFailure!.Value.Kind);
        }

        // ImportSnapshot must reject huge nodeKeyCount with InvalidDataException (not Overflow/OOM).
        byte[] snap = add.NextSession.ExportSnapshot();
        var r = new TlsReader(snap);
        int totalLen = snap.Length;
        _ = r.ReadUint16(); _ = r.ReadUint8(); _ = r.ReadUint32();
        for (int i = 0; i < 12; i++) _ = r.ReadVector(4_194_304);
        int nodeCountOffset = totalLen - r.Remaining;
        byte[] badSnap = snap.ToArray();
        badSnap[nodeCountOffset] = 0x7F;
        badSnap[nodeCountOffset + 1] = 0xFF;
        badSnap[nodeCountOffset + 2] = 0xFF;
        badSnap[nodeCountOffset + 3] = 0xFF;
        Assert.Throws<InvalidDataException>(() => MlsGroupSession.ImportSnapshot(badSnap));
    }
}