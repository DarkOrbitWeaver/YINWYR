using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Mls;
using Xunit;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Tests;

public sealed class IdentityAndFreshnessTests
{
    internal static FreshnessDecision SignedProof(ControlChainState chain, long now, byte[]? archiveHead = null)
    {
        var (key, pub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        try
        {
            byte[] nonce = RandomNumberGenerator.GetBytes(16);
            var body = new WitnessHeadCommitment(chain.AccountId, chain.RecoveryGeneration, chain.Sequence,
                chain.HeadDigest, chain.DeletionFloor, archiveHead, nonce, now, []);
            byte[] signature = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, key,
                FreshnessEvaluator.EncodeWitnessCommitmentBody(body));
            return FreshnessEvaluator.Evaluate(chain, body with { WitnessSignature = signature },
                nonce, pub, now, now, chain.DeletionFloor);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static DeviceIdentityRecord MakeDevice(out byte[] mlsPriv, out byte[] archPriv, string label = "Laptop")
    {
        var (_, svcPub) = (Array.Empty<byte>(), RandomNumberGenerator.GetBytes(65));
        svcPub[0] = 0x04;
        (mlsPriv, byte[] mlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        (archPriv, byte[] archPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        return new DeviceIdentityRecord(
            RandomNumberGenerator.GetBytes(16),
            label,
            svcPub,
            mlsPub,
            archPub,
            1_700_000_000);
    }

    [Fact]
    public void ControlChain_Lifecycle_EquivocationFreeze_And_RecoveryReset()
    {
        var (recPriv, recPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (admin1Priv, admin1Pub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] acctId = RandomNumberGenerator.GetBytes(32);
        var dev1 = MakeDevice(out _, out _, "Primary\u202EWin");
        Assert.Equal("Primary\u202EWin", dev1.Label); // Sanitized during encoding

        byte[] genesis = ControlRecordCodec.SignGenesis(recPriv, recPub, acctId, admin1Pub, "Alice_01", dev1, 1_700_000_000);
        var chain = ControlChainState.FromGenesis(genesis);
        Assert.Equal("alice_01", chain.Handle);
        Assert.Single(chain.ActiveDevices);

        // Add 2nd device
        var dev2 = MakeDevice(out _, out _, "Phone");
        byte[] add2 = ControlRecordCodec.SignAdminAction(admin1Priv, new ControlPayload(
            1, ControlRecordType.AddDevice, acctId, chain.RecoveryGeneration, chain.Sequence + 1,
            chain.HeadDigest, 1, recPub, admin1Pub, chain.Handle, dev2, null, null, null, null, null, null, 1_700_000_010, SHA256.HashData(RandomNumberGenerator.GetBytes(32))));
        chain.ApplySuccessor(add2);
        Assert.Equal(2, chain.ActiveDevices.Count);

        // Role key reuse rejected
        var badDev = dev2 with { DeviceId = RandomNumberGenerator.GetBytes(16), MlsSigningMlDsa44PublicKey = admin1Pub };
        byte[] badAdd = ControlRecordCodec.SignAdminAction(admin1Priv, new ControlPayload(
            1, ControlRecordType.AddDevice, acctId, chain.RecoveryGeneration, chain.Sequence + 1,
            chain.HeadDigest, 1, recPub, admin1Pub, chain.Handle, badDev, null, null, null, null, null, null, 1_700_000_015, SHA256.HashData(RandomNumberGenerator.GetBytes(32))));
        Assert.Throws<InvalidDataException>(() => chain.ApplySuccessor(badAdd));

        // Transfer admin to admin2 with explicit handover acceptance
        var (admin2Priv, admin2Pub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] acceptSig = ControlRecordCodec.SignAdminHandoverAcceptance(
            admin2Priv, acctId, chain.RecoveryGeneration, chain.Sequence + 1, chain.HeadDigest);
        byte[] transfer = ControlRecordCodec.SignAdminAction(admin1Priv, new ControlPayload(
            1, ControlRecordType.TransferAdmin, acctId, chain.RecoveryGeneration, chain.Sequence + 1,
            chain.HeadDigest, 1, recPub, admin1Pub, chain.Handle, null, null, admin2Pub, acceptSig, null, null, null, 1_700_000_020));
        chain.ApplySuccessor(transfer);
        Assert.Equal(admin2Pub, chain.AdminPublicKey);

        // Old admin1 can no longer sign successors
        byte[] staleAdminRename = ControlRecordCodec.SignAdminAction(admin1Priv, new ControlPayload(
            1, ControlRecordType.RenameHandle, acctId, chain.RecoveryGeneration, chain.Sequence + 1,
            chain.HeadDigest, 1, recPub, admin1Pub, "alice_bad", null, null, null, null, null, null, null, 1_700_000_030));
        Assert.Throws<InvalidDataException>(() => chain.ApplySuccessor(staleAdminRename));

        // Only the authority at the historical parent can prove a competing sibling.
        byte[] wrongSibling = ControlRecordCodec.SignAdminAction(admin2Priv, new ControlPayload(
            1, ControlRecordType.RenameHandle, acctId, chain.RecoveryGeneration, chain.Sequence,
            ControlRecordCodec.DigestOfRecord(add2), 1, recPub, admin2Pub, "alice_fork", null, null, null, null, null, null, null, 1_700_000_025));
        Assert.Throws<InvalidDataException>(() => chain.ApplySuccessor(wrongSibling));
        Assert.False(chain.IsFrozenEquivocation);
        byte[] forkSibling = ControlRecordCodec.SignAdminAction(admin1Priv, new ControlPayload(
            1, ControlRecordType.RenameHandle, acctId, chain.RecoveryGeneration, chain.Sequence,
            ControlRecordCodec.DigestOfRecord(add2), 1, recPub, admin1Pub, "alice_fork", null, null, null, null, null, null, null, 1_700_000_025));
        Assert.Throws<InvalidDataException>(() => chain.ApplySuccessor(forkSibling));
        Assert.True(chain.IsFrozenEquivocation);

        // Clean replay + RecoveryReset on fresh chain
        var cleanChain = ControlChainState.ReplayLog([genesis, add2, transfer]);
        var (admin3Priv, admin3Pub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var dev3 = MakeDevice(out _, out _, "RecoveryPhone");
        byte[] reset = ControlRecordCodec.SignRecoveryReset(
            recPriv, recPub, acctId, nextRecoveryGeneration: 2, cleanChain.HeadDigest, admin3Pub, "alice_01", dev3, preservedDeletionFloor: Math.Max(cleanChain.DeletionFloor, cleanChain.SyncGeneration) + 1, 1_700_000_100);
        cleanChain.ApplySuccessor(reset);
        Assert.Equal(2UL, cleanChain.RecoveryGeneration);
        Assert.Equal(0UL, cleanChain.Sequence);
        Assert.Single(cleanChain.ActiveDevices);
        Assert.Equal(dev3.DeviceId, cleanChain.ActiveDevices.Single().DeviceId);
        _ = admin3Priv;
    }

    [Fact]
    public void OnlineSync_OffByDefault_ForcedOnWhileMultiDevice()
    {
        var (recPriv, recPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (adminPriv, adminPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] acctId = RandomNumberGenerator.GetBytes(32);
        var dev1 = MakeDevice(out _, out _, "Desktop");
        var dev2 = MakeDevice(out _, out _, "Phone");

        byte[] genesis = ControlRecordCodec.SignGenesis(recPriv, recPub, acctId, adminPub, "noor_01", dev1, 1_700_000_000);
        var chain = ControlChainState.FromGenesis(genesis);
        Assert.False(chain.SyncEnabled);

        byte[] enableSingle = ControlRecordCodec.SignAdminAction(adminPriv, new ControlPayload(
            1, ControlRecordType.SetSyncPolicy, acctId, chain.RecoveryGeneration, chain.Sequence + 1,
            chain.HeadDigest, 1, recPub, adminPub, "noor_01", null, null, null, null,
            SyncEnabled: true, SyncGeneration: 1, DeletionFloor: 0, 1_700_000_005));
        chain.ApplySuccessor(enableSingle);
        Assert.True(chain.SyncEnabled);

        byte[] disableSingle = ControlRecordCodec.SignAdminAction(adminPriv, new ControlPayload(
            1, ControlRecordType.SetSyncPolicy, acctId, chain.RecoveryGeneration, chain.Sequence + 1,
            chain.HeadDigest, 1, recPub, adminPub, "noor_01", null, null, null, null,
            SyncEnabled: false, SyncGeneration: 1, DeletionFloor: 0, 1_700_000_006));
        chain.ApplySuccessor(disableSingle);
        Assert.False(chain.SyncEnabled);

        byte[] add2 = ControlRecordCodec.SignAdminAction(adminPriv, new ControlPayload(
            1, ControlRecordType.AddDevice, acctId, chain.RecoveryGeneration, chain.Sequence + 1,
            chain.HeadDigest, 1, recPub, adminPub, "noor_01", dev2, null, null, null, null, null, null, 1_700_000_010,
            RandomNumberGenerator.GetBytes(32)));
        chain.ApplySuccessor(add2);
        Assert.True(chain.SyncEnabled);
        Assert.True(chain.SyncGeneration > chain.DeletionFloor);

        byte[] disableMulti = ControlRecordCodec.SignAdminAction(adminPriv, new ControlPayload(
            1, ControlRecordType.SetSyncPolicy, acctId, chain.RecoveryGeneration, chain.Sequence + 1,
            chain.HeadDigest, 1, recPub, adminPub, "noor_01", null, null, null, null,
            SyncEnabled: false, SyncGeneration: chain.SyncGeneration, DeletionFloor: chain.DeletionFloor, 1_700_000_015));
        Assert.Throws<InvalidDataException>(() => chain.ApplySuccessor(disableMulti));

        byte[] clearCloudMulti = ControlRecordCodec.SignAdminAction(adminPriv, new ControlPayload(
            1, ControlRecordType.AdvanceDeletionFloor, acctId, chain.RecoveryGeneration, chain.Sequence + 1,
            chain.HeadDigest, 1, recPub, adminPub, "noor_01", null, null, null, null,
            SyncEnabled: false, SyncGeneration: chain.SyncGeneration + 1, DeletionFloor: chain.SyncGeneration + 1, 1_700_000_016));
        Assert.Throws<InvalidDataException>(() => chain.ApplySuccessor(clearCloudMulti));

        // Revoking back to one device allows turning online sync off again.
        byte[] revoke2 = ControlRecordCodec.SignAdminAction(adminPriv, new ControlPayload(
            1, ControlRecordType.RevokeDevice, acctId, chain.RecoveryGeneration, chain.Sequence + 1,
            chain.HeadDigest, 1, recPub, adminPub, "noor_01", null, dev2.DeviceId, null, null, null, null, null, 1_700_000_020));
        chain.ApplySuccessor(revoke2);
        Assert.Single(chain.ActiveDevices);
        byte[] disableAfterRevoke = ControlRecordCodec.SignAdminAction(adminPriv, new ControlPayload(
            1, ControlRecordType.SetSyncPolicy, acctId, chain.RecoveryGeneration, chain.Sequence + 1,
            chain.HeadDigest, 1, recPub, adminPub, "noor_01", null, null, null, null,
            SyncEnabled: false, SyncGeneration: chain.SyncGeneration, DeletionFloor: chain.DeletionFloor, 1_700_000_025));
        chain.ApplySuccessor(disableAfterRevoke);
        Assert.False(chain.SyncEnabled);
    }

    [Fact]
    public void RecoveryKeyCodec_And_LocalCodePolicy_EnforceBlueprintRules()
    {
        var (recPriv, recPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] acctId = RandomNumberGenerator.GetBytes(32);

        string text = RecoveryKeyCodec.Encode(acctId, "https://api.yinwyr.example", recPub, recPriv);
        Assert.StartsWith("YINWYR-RK1-", text);
        Assert.True(RecoveryKeyCodec.TryDecode(text, "https://api.yinwyr.example", out var decoded));
        Assert.NotNull(decoded);
        Assert.Equal(acctId, decoded!.AccountId);
        Assert.Equal(recPriv, decoded.RecoverySeed);
        decoded.Dispose();

        // Wrong origin or tampered character fails closed
        Assert.False(RecoveryKeyCodec.TryDecode(text, "https://evil.example", out _));
        char flipped = text[^1] == 'A' ? 'B' : 'A';
        Assert.False(RecoveryKeyCodec.TryDecode(text[..^1] + flipped, "https://api.yinwyr.example", out _));

        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        int payloadLength = text["YINWYR-RK1-".Length..].Count(c => c != '-');
        Assert.InRange(payloadLength * 5 % 8, 1, 4);
        char alternate = alphabet[alphabet.IndexOf(text[^1]) ^ 1];
        Assert.False(RecoveryKeyCodec.TryDecode(text[..^1] + alternate, "https://api.yinwyr.example", out _));
        Assert.False(RecoveryKeyCodec.TryDecode(text + "A", "https://api.yinwyr.example", out _));

        // Optional local code rules (Blueprint Section 3)
        Assert.True(LocalCodePolicy.Validate("a b c").IsValid);
        Assert.False(LocalCodePolicy.Validate("abcd").IsValid);
        Assert.True(LocalCodePolicy.Validate("482915").IsValid);
        Assert.False(LocalCodePolicy.Validate("12345").IsValid);
        Assert.False(LocalCodePolicy.Validate("777777").IsValid);
        Assert.False(LocalCodePolicy.Validate("789012").IsValid); // wraparound ascending
        Assert.False(LocalCodePolicy.Validate("210987").IsValid); // wraparound descending
        Assert.False(LocalCodePolicy.Validate("123456789").IsValid);
        Assert.False(LocalCodePolicy.Validate("\u0661\u0662\u0663\u0664\u0665\u0666").IsValid); // Arabic-Indic ascending folded
    }

    [Fact]
    public void PairingCeremony_And_FreshnessEvaluator_EnforceTwoWayBindingAndFailClosed()
    {
        var (recPriv, recPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (adminPriv, adminPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] acctId = RandomNumberGenerator.GetBytes(32);
        var dev1 = MakeDevice(out _, out _, "Desktop");
        byte[] genesis = ControlRecordCodec.SignGenesis(recPriv, recPub, acctId, adminPub, "noor", dev1, 1_700_000_000);
        var chain = ControlChainState.FromGenesis(genesis);

        // Two-way link request & approval return
        var dev2 = MakeDevice(out byte[] mls2Priv, out _, "Android");
        using var kp2 = MlsGroupSession.CreateKeyPackage(
            MlsCipherSuite.PqHybrid0x0020,
            MlsCredential.Basic(dev2.DeviceId),
            mls2Priv,
            dev2.MlsSigningMlDsa44PublicKey,
            1_700_000_000,
            1_700_200_000);

        byte[] reqBytes = PairingCeremony.EncodeLinkRequest(new LinkRequestPayload(
            RandomNumberGenerator.GetBytes(16),
            acctId,
            "Android",
            dev2.DeviceId,
            dev2.ServiceP256PublicKey,
            dev2.MlsSigningMlDsa44PublicKey,
            dev2.ArchiveWriterMlDsa44PublicKey,
            kp2.KeyPackage.EncodeMlsMessage(),
            RandomNumberGenerator.GetBytes(16),
            1_700_000_120, SHA256.HashData(RandomNumberGenerator.GetBytes(32))));

        var parsedReq = PairingCeremony.DecodeLinkRequest(reqBytes, 1_700_000_060);
        byte[] commitment = PairingCeremony.ComputeRequestCommitment(reqBytes);
        byte[] retBytes = PairingCeremony.EncodeAndSignApprovalReturn(
            adminPriv, acctId, commitment, recPub, adminPub, chain.ComputeRosterDigest(), chain.HeadDigest, syncEnabledOnAccount: false);

        var verifiedReturn = PairingCeremony.VerifyApprovalReturn(retBytes, acctId, commitment, adminPub);
        Assert.Equal(RecoveryKeyCodec.ComputeRootFingerprint(recPub), verifiedReturn.RootFingerprint);
        Assert.Equal(parsedReq.DeviceId, dev2.DeviceId);
        Assert.Equal(32, parsedReq.MailboxCapabilityHash.Length);
        var alteredRequest = reqBytes.ToArray(); alteredRequest[^1] ^= 1;
        Assert.NotEqual(commitment, PairingCeremony.ComputeRequestCommitment(alteredRequest));

        // Expired request rejected
        Assert.Throws<InvalidDataException>(() => PairingCeremony.DecodeLinkRequest(reqBytes, 1_700_000_121));

        // Freshness evaluator
        var (witPriv, witPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] nonce = RandomNumberGenerator.GetBytes(16);
        var unsignedWit = new WitnessHeadCommitment(
            acctId, chain.RecoveryGeneration, chain.Sequence, chain.HeadDigest, 0, null, nonce, 1_700_000_050, []);
        byte[] witSig = SignaturePrimitives.Sign(
            SignatureAlgorithmKind.MlDsa44, witPriv, FreshnessEvaluator.EncodeWitnessCommitmentBody(unsignedWit));
        var wit = unsignedWit with { WitnessSignature = witSig };

        var verified = FreshnessEvaluator.Evaluate(chain, wit, nonce, witPub, 1_700_000_060, 1_700_000_000, 0);
        Assert.True(verified.IsCurrentFor(chain, 1_700_000_080));
        Assert.False(verified.IsCurrentFor(chain, 1_700_000_081));
        Assert.False(FreshnessEvaluator.Evaluate(chain, wit with { WitnessTimestampUnixSeconds = long.MinValue },
            nonce, witPub, 0, 0, 0).AllowsSensitiveOperations);
        Assert.True(FreshnessEvaluator.Evaluate(chain, wit, nonce, witPub, 1_700_000_060, 1_700_000_000, 0).AllowsSensitiveOperations);
        Assert.False(FreshnessEvaluator.Evaluate(chain, null, nonce, witPub, 1_700_000_060, 1_700_000_000, 0).AllowsSensitiveOperations);
        Assert.False(FreshnessEvaluator.Evaluate(chain, wit, nonce, witPub, 1_700_000_200, 1_700_000_000, 0).AllowsSensitiveOperations); // >30s
        Assert.False(FreshnessEvaluator.Evaluate(chain, wit, nonce, witPub, 1_700_000_060, 1_700_000_060, 0).AllowsSensitiveOperations); // clock regression
        Assert.False(FreshnessEvaluator.Evaluate(chain, wit, nonce, witPub, 1_700_000_060, 1_700_000_000, 1).AllowsSensitiveOperations); // floor regression
    }

    [Fact]
    public void WitnessedControlLogPersistsOnlyVerifiedExtensions()
    {
        const long now = 1_700_000_050;
        var (recPriv, recPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (adminPriv, adminPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var dev = MakeDevice(out byte[] mlsPriv, out byte[] archPriv);
        byte[] aid = RandomNumberGenerator.GetBytes(32);
        byte[] genesis = ControlRecordCodec.SignGenesis(recPriv, recPub, aid, adminPub, "alice", dev, now);
        var chain = ControlChainState.FromGenesis(genesis);
        var account = new StoredAccountState(aid, "alice", "Alice", dev.DeviceId, true,
            RandomNumberGenerator.GetBytes(32), dev.ServiceP256PublicKey, mlsPriv, dev.MlsSigningMlDsa44PublicKey,
            archPriv, dev.ArchiveWriterMlDsa44PublicKey, null, chain.HeadDigest, 1, 0, 0, now, false, false);
        byte[] Rename(string handle) => ControlRecordCodec.SignAdminAction(adminPriv, new ControlPayload(
            1, ControlRecordType.RenameHandle, aid, 1, 1, chain.HeadDigest, 1, recPub, adminPub,
            handle, null, null, null, null, null, null, null, now));
        byte[] rename = Rename("alice_new"), fork = Rename("alice_fork");
        var next = ControlChainState.ReplayLog([genesis, rename]);
        var competing = ControlChainState.ReplayLog([genesis, fork]);
        string dir = Directory.CreateTempSubdirectory("yinwyr-control-").FullName;
        byte[] key = RandomNumberGenerator.GetBytes(32);
        string db = Path.Combine(dir, "vault.db");
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(db, key))
            {
                vault.SaveInitialAccount(account, [genesis], chain);
                Assert.Throws<InvalidDataException>(() => vault.ApplyWitnessedControlLog([genesis, rename], SignedProof(chain, now), now));
                vault.ApplyWitnessedControlLog([genesis, rename], SignedProof(next, now), now);
                Assert.Throws<InvalidDataException>(() => vault.ApplyWitnessedControlLog([genesis, fork], SignedProof(competing, now), now));
                Assert.Throws<InvalidDataException>(() => vault.ApplyWitnessedControlLog([genesis], SignedProof(chain, now), now));
            }
            using var reopened = EncryptedVault.OpenOrCreate(db, key);
            Assert.Equal(2, reopened.LoadControlLog().Count);
            var stored = reopened.LoadAccountState()!;
            Assert.Equal("alice_new", stored.Handle);
            Assert.Equal(next.HeadDigest, stored.ControlChainHeadDigest);
            Assert.Equal(1UL, stored.HighWaterSequence);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void ReservedHandlesAndImpersonationNamesAreRejected()
    {
        foreach (string handle in new[] { "yinwyr", "YINWYR_Support", "savedmessages", "saved_messages", "support", "admin" })
            Assert.Throws<ReservedNameException>(() => HandleRules.NormalizeAndValidate(handle));
        Assert.Equal("alice", HandleRules.NormalizeAndValidate(" Alice "));
        Assert.True(HandleRules.IsReservedDisplayName("YINWYR SUPPORT"));
        Assert.True(HandleRules.IsReservedDisplayName("Y I N W Y R"));
        Assert.True(HandleRules.IsReservedDisplayName("Saved Messages"));
        Assert.False(HandleRules.IsReservedDisplayName("Alice"));
        Assert.Throws<ReservedNameException>(() => HandleRules.ValidateDisplayName("YINWYR SUPPORT", 64));
    }

    [Fact]
    public void NoRecoveryGenesisUsesUniqueRootIdentityAndRejectsRecovery()
    {
        const long now = 1_700_000_050;
        var (adminPriv1, adminPub1) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (adminPriv2, adminPub2) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (fakeRecPriv, fakeRecPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var dev1 = MakeDevice(out _, out _);
        var dev2 = MakeDevice(out _, out _);
        byte[] aid1 = RandomNumberGenerator.GetBytes(32);
        byte[] aid2 = RandomNumberGenerator.GetBytes(32);

        byte[] g1 = ControlRecordCodec.SignGenesisNoRecovery(adminPriv1, adminPub1, aid1, "alice", dev1, now);
        byte[] g2 = ControlRecordCodec.SignGenesisNoRecovery(adminPriv2, adminPub2, aid2, "bob", dev2, now);
        var c1 = ControlChainState.FromGenesis(g1);
        var c2 = ControlChainState.FromGenesis(g2);

        Assert.True(c1.NoRecovery);
        Assert.Empty(c1.RecoveryPublicKey);
        Assert.Equal(48, c1.RootIdentityMaterial.Length);
        Assert.NotEqual(
            RecoveryKeyCodec.ComputeRootFingerprint(c1.RootIdentityMaterial),
            RecoveryKeyCodec.ComputeRootFingerprint(c2.RootIdentityMaterial));

        // Successor with NoRecovery=true and empty recovery key succeeds.
        byte[] renameOk = ControlRecordCodec.SignAdminAction(adminPriv1, new ControlPayload(
            1, ControlRecordType.RenameHandle, aid1, 1, 1, c1.HeadDigest, 1, [], adminPub1,
            "alice_two", null, null, null, null, null, null, null, now, NoRecovery: true));
        c1.ApplySuccessor(renameOk);
        Assert.Equal("alice_two", c1.Handle);

        // Dropping NoRecovery on a successor is rejected.
        byte[] dropFlag = ControlRecordCodec.SignAdminAction(adminPriv1, new ControlPayload(
            1, ControlRecordType.RenameHandle, aid1, 1, 2, c1.HeadDigest, 1, fakeRecPub, adminPub1,
            "alice_bad", null, null, null, null, null, null, null, now));
        Assert.Throws<InvalidDataException>(() => c1.ApplySuccessor(dropFlag));

        // RecoveryReset is permanently refused on a NoRecovery account.
        var (newAdminPriv, newAdminPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        Assert.NotNull(newAdminPriv);
        byte[] badReset = ControlRecordCodec.SignRecoveryReset(fakeRecPriv, fakeRecPub, aid1, 2, c1.HeadDigest,
            newAdminPub, "alice_two", MakeDevice(out _, out _), 1, now);
        Assert.Throws<InvalidDataException>(() => c1.ApplySuccessor(badReset));

        // Signing a NoRecovery genesis with the wrong key fails verification.
        byte[] badGenesis = ControlRecordCodec.SignGenesisNoRecovery(adminPriv2, adminPub1, aid1, "alice", dev1, now);
        Assert.Throws<InvalidDataException>(() => ControlChainState.FromGenesis(badGenesis));
    }
}
