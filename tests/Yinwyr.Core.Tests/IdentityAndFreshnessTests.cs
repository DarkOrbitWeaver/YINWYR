using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Mls;
using Xunit;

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
            chain.HeadDigest, 1, recPub, admin1Pub, chain.Handle, dev2, null, null, null, null, null, null, 1_700_000_010));
        chain.ApplySuccessor(add2);
        Assert.Equal(2, chain.ActiveDevices.Count);

        // Role key reuse rejected
        var badDev = dev2 with { DeviceId = RandomNumberGenerator.GetBytes(16), MlsSigningMlDsa44PublicKey = admin1Pub };
        byte[] badAdd = ControlRecordCodec.SignAdminAction(admin1Priv, new ControlPayload(
            1, ControlRecordType.AddDevice, acctId, chain.RecoveryGeneration, chain.Sequence + 1,
            chain.HeadDigest, 1, recPub, admin1Pub, chain.Handle, badDev, null, null, null, null, null, null, 1_700_000_015));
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

        // Competing sibling at (gen=1, seq=2) freezes chain for equivocation
        byte[] forkSibling = ControlRecordCodec.SignAdminAction(admin2Priv, new ControlPayload(
            1, ControlRecordType.RenameHandle, acctId, chain.RecoveryGeneration, chain.Sequence,
            ControlRecordCodec.DigestOfRecord(add2), 1, recPub, admin2Pub, "alice_fork", null, null, null, null, null, null, null, 1_700_000_025));
        // Signed by admin2 at seq 2 freezes chain on replay detection
        Assert.Throws<InvalidDataException>(() => chain.ApplySuccessor(forkSibling));
        Assert.True(chain.IsFrozenEquivocation);

        // Clean replay + RecoveryReset on fresh chain
        var cleanChain = ControlChainState.ReplayLog([genesis, add2, transfer]);
        var (admin3Priv, admin3Pub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var dev3 = MakeDevice(out _, out _, "RecoveryPhone");
        byte[] reset = ControlRecordCodec.SignRecoveryReset(
            recPriv, recPub, acctId, nextRecoveryGeneration: 2, cleanChain.HeadDigest, admin3Pub, "alice_01", dev3, preservedDeletionFloor: 0, 1_700_000_100);
        cleanChain.ApplySuccessor(reset);
        Assert.Equal(2UL, cleanChain.RecoveryGeneration);
        Assert.Equal(0UL, cleanChain.Sequence);
        Assert.Single(cleanChain.ActiveDevices);
        Assert.Equal(dev3.DeviceId, cleanChain.ActiveDevices.Single().DeviceId);
        _ = admin3Priv;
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
            1_700_000_120));

        var parsedReq = PairingCeremony.DecodeLinkRequest(reqBytes, 1_700_000_060);
        byte[] commitment = PairingCeremony.ComputeRequestCommitment(reqBytes);
        byte[] retBytes = PairingCeremony.EncodeAndSignApprovalReturn(
            adminPriv, acctId, commitment, recPub, adminPub, chain.ComputeRosterDigest(), syncEnabledOnAccount: false);

        var verifiedReturn = PairingCeremony.VerifyApprovalReturn(retBytes, acctId, commitment, adminPub);
        Assert.Equal(RecoveryKeyCodec.ComputeRootFingerprint(recPub), verifiedReturn.RootFingerprint);
        Assert.Equal(parsedReq.DeviceId, dev2.DeviceId);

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
}
