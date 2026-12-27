using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Org.BouncyCastle.Crypto.Digests;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Mls;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class MlsVectorTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(400)]
    public void HpkeDigestsMatchAcrossPlatformImplementations(int length)
    {
        byte[] input = Enumerable.Range(0, length).Select(i => (byte)(i * 31)).ToArray();
        var shake = new ShakeDigest(256);
        shake.BlockUpdate(input);
        byte[] expanded = new byte[96];
        shake.OutputFinal(expanded, 0, expanded.Length);
        Assert.Equal(expanded, HpkeSuite.ComputeShake256(input, expanded.Length));

        var sha3 = new Sha3Digest(256);
        sha3.BlockUpdate(input);
        byte[] digest = new byte[32];
        sha3.DoFinal(digest, 0);
        Assert.Equal(digest, HpkeSuite.ComputeSha3_256(input));
    }

    [Fact]
    public void HybridHpkeOpensItsCiphertextAndRejectsDamage()
    {
        var hpke = MlsCipherSuite.PqHybrid0x0020.Hpke;
        var (secret, publicKey) = hpke.GenerateKeyPair();
        byte[] plaintext = "key package round trip"u8.ToArray();
        try
        {
            var (enc, ciphertext) = hpke.SealBase(publicKey, "fixture"u8, "context"u8, plaintext);
            Assert.Equal(plaintext, hpke.OpenBase(enc, secret, "fixture"u8, "context"u8, ciphertext));
            ciphertext[^1] ^= 1;
            Assert.ThrowsAny<CryptographicException>(() => hpke.OpenBase(enc, secret, "fixture"u8, "context"u8, ciphertext));
        }
        finally { CryptographicOperations.ZeroMemory(secret); }
    }

    private static readonly string FixtureRoot = FindRepoPath("artifacts/test-fixtures");
    private static readonly string MlsVectorsDir = Path.Combine(FixtureRoot, "mls");
    private static readonly string WycheproofDir = Path.Combine(FixtureRoot, "wycheproof/testvectors_v1");
    private static readonly string HpkePqFile = Path.Combine(FixtureRoot, "hpke-pq/test-vectors.json");

    private static string FindRepoPath(string relative)
    {
        string? dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            string candidate = Path.Combine(dir, relative);
            if (File.Exists(candidate) || Directory.Exists(candidate))
                return candidate;
            dir = Directory.GetParent(dir)?.FullName;
        }
        throw new DirectoryNotFoundException(
            $"Public cryptographic test fixtures are missing. Run `pwsh -NoProfile -File scripts/Prepare-TestFixtures.ps1` before executing this suite. Searched from {AppContext.BaseDirectory}.");
    }

    private static byte[] Hex(JsonElement el, string prop) => Convert.FromHexString(el.GetProperty(prop).GetString()!);

    [Fact]
    public void CryptoBasics_And_KeySchedule_Suite1_MatchWorkingGroupVectors()
    {
        var suite = MlsCipherSuite.ClassicalControl0x0001;
        using var basicsDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(MlsVectorsDir, "crypto-basics.json")));
        var v = basicsDoc.RootElement.EnumerateArray().Single(x => x.GetProperty("cipher_suite").GetInt32() == 1);

        var refHash = v.GetProperty("ref_hash");
        Assert.Equal(Hex(refHash, "out"), suite.RefHash(refHash.GetProperty("label").GetString()!, Hex(refHash, "value")));

        var exp = v.GetProperty("expand_with_label");
        Assert.Equal(Hex(exp, "out"), suite.ExpandWithLabel(Hex(exp, "secret"), exp.GetProperty("label").GetString()!, Hex(exp, "context"), exp.GetProperty("length").GetInt32()));

        var der = v.GetProperty("derive_secret");
        Assert.Equal(Hex(der, "out"), suite.DeriveSecret(Hex(der, "secret"), der.GetProperty("label").GetString()!));

        var tree = v.GetProperty("derive_tree_secret");
        Assert.Equal(Hex(tree, "out"), suite.DeriveTreeSecret(Hex(tree, "secret"), tree.GetProperty("label").GetString()!, tree.GetProperty("generation").GetUInt32(), tree.GetProperty("length").GetInt32()));

        var sig = v.GetProperty("sign_with_label");
        byte[] signed = suite.SignWithLabel(Hex(sig, "priv"), sig.GetProperty("label").GetString()!, Hex(sig, "content"));
        Assert.Equal(Hex(sig, "signature"), signed);
        Assert.True(suite.VerifyWithLabel(Hex(sig, "pub"), sig.GetProperty("label").GetString()!, Hex(sig, "content"), signed));

        var enc = v.GetProperty("encrypt_with_label");
        byte[] opened = suite.DecryptWithLabel(Hex(enc, "priv"), Hex(enc, "kem_output"), enc.GetProperty("label").GetString()!, Hex(enc, "context"), Hex(enc, "ciphertext"));
        Assert.Equal(Hex(enc, "plaintext"), opened);

        using var ksDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(MlsVectorsDir, "key-schedule.json")));
        var ks = ksDoc.RootElement.EnumerateArray().Single(x => x.GetProperty("cipher_suite").GetInt32() == 1);
        byte[] init = Hex(ks, "initial_init_secret");
        foreach (var epoch in ks.GetProperty("epochs").EnumerateArray())
        {
            using var sec = MlsEpochSecrets.DeriveFromCommit(suite, init, Hex(epoch, "commit_secret"), Hex(epoch, "psk_secret"), Hex(epoch, "group_context"));
            Assert.Equal(Hex(epoch, "sender_data_secret"), sec.SenderDataSecret);
            Assert.Equal(Hex(epoch, "encryption_secret"), sec.EncryptionSecret);
            Assert.Equal(Hex(epoch, "exporter_secret"), sec.ExporterSecret);
            Assert.Equal(Hex(epoch, "external_secret"), sec.ExternalSecret);
            Assert.Equal(Hex(epoch, "confirmation_key"), sec.ConfirmationKey);
            Assert.Equal(Hex(epoch, "membership_key"), sec.MembershipKey);
            Assert.Equal(Hex(epoch, "resumption_psk"), sec.ResumptionPsk);
            Assert.Equal(Hex(epoch, "epoch_authenticator"), sec.EpochAuthenticator);
            Assert.Equal(Hex(epoch, "welcome_secret"), sec.WelcomeSecret);
            Assert.Equal(Hex(epoch, "joiner_secret"), sec.CloneJoinerSecret());
            init = sec.InitSecret.ToArray();
            Assert.Equal(Hex(epoch, "init_secret"), init);
        }
    }

    [Fact]
    public void PskSecret_And_TranscriptHashes_Suite1_MatchWorkingGroupVectors()
    {
        var suite = MlsCipherSuite.ClassicalControl0x0001;

        using var pskDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(MlsVectorsDir, "psk_secret.json")));
        foreach (var v in pskDoc.RootElement.EnumerateArray())
        {
            if (v.GetProperty("cipher_suite").GetInt32() != 1) continue;
            var list = new List<(PskId, byte[])>();
            foreach (var p in v.GetProperty("psks").EnumerateArray())
            {
                var id = new PskId(1, Hex(p, "psk_id"), null, null, null, Hex(p, "psk_nonce"));
                list.Add((id, Hex(p, "psk")));
            }
            Assert.Equal(Hex(v, "psk_secret"), PskDerivation.ComputePskSecret(suite, list));
        }

        using var thDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(MlsVectorsDir, "transcript-hashes.json")));
        foreach (var v in thDoc.RootElement.EnumerateArray())
        {
            if (v.GetProperty("cipher_suite").GetInt32() != 1) continue;
            var r = new TlsReader(Hex(v, "authenticated_content"));
            var ac = AuthenticatedContent.ReadFrom(ref r);
            r.EnsureConsumed();

            var (confirmed, interim) = TranscriptHashes.Advance(suite, Hex(v, "interim_transcript_hash_before"), ac);
            Assert.Equal(Hex(v, "confirmed_transcript_hash_after"), confirmed);
            Assert.Equal(Hex(v, "interim_transcript_hash_after"), interim);
        }
    }

    [Fact]
    public void TreeMath_And_TreeValidation_Suite1_MatchWorkingGroupVectors()
    {
        using var tmDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(MlsVectorsDir, "tree-math.json")));
        foreach (var t in tmDoc.RootElement.EnumerateArray())
        {
            int n = t.GetProperty("n_leaves").GetInt32();
            Assert.Equal(t.GetProperty("n_nodes").GetInt32(), TreeMath.NodeCount(n));
            Assert.Equal(t.GetProperty("root").GetInt32(), TreeMath.Root(n));
            for (int node = 0; node < TreeMath.NodeCount(n); node++)
            {
                int? expLeft = t.GetProperty("left")[node].ValueKind == JsonValueKind.Null ? null : t.GetProperty("left")[node].GetInt32();
                int? expRight = t.GetProperty("right")[node].ValueKind == JsonValueKind.Null ? null : t.GetProperty("right")[node].GetInt32();
                int? expParent = t.GetProperty("parent")[node].ValueKind == JsonValueKind.Null ? null : t.GetProperty("parent")[node].GetInt32();
                int? expSibling = t.GetProperty("sibling")[node].ValueKind == JsonValueKind.Null ? null : t.GetProperty("sibling")[node].GetInt32();
                Assert.Equal(expLeft, TreeMath.Left(node));
                Assert.Equal(expRight, TreeMath.Right(node));
                Assert.Equal(expParent, TreeMath.Parent(node, n));
                Assert.Equal(expSibling, TreeMath.Sibling(node, n));
            }
        }

        var suite = MlsCipherSuite.ClassicalControl0x0001;
        using var tvDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(MlsVectorsDir, "tree-validation.json")));
        foreach (var v in tvDoc.RootElement.EnumerateArray())
        {
            if (v.GetProperty("cipher_suite").GetInt32() != 1) continue;
            var tree = RatchetTree.DecodeRatchetTree(Hex(v, "tree"));
            byte[] groupId = Hex(v, "group_id");

            var expectedHashes = v.GetProperty("tree_hashes").EnumerateArray().ToArray();
            for (int i = 0; i < expectedHashes.Length; i++)
                Assert.Equal(Convert.FromHexString(expectedHashes[i].GetString()!), tree.ComputeNodeHash(suite, i));

            var expectedRes = v.GetProperty("resolutions").EnumerateArray().ToArray();
            for (int i = 0; i < expectedRes.Length; i++)
            {
                int[] exp = expectedRes[i].EnumerateArray().Select(x => x.GetInt32()).ToArray();
                Assert.Equal(exp, tree.Resolve(i));
            }

            Assert.True(tree.ValidateTree(suite, groupId));
        }
    }

    [Fact]
    public void PassiveClientWelcome_And_HandlingCommit_Suite1_Pass()
    {
        foreach (string file in new[] { "passive-client-welcome.json", "passive-client-handling-commit.json" })
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(MlsVectorsDir, file)));
            int tested = 0;
            foreach (var v in doc.RootElement.EnumerateArray())
            {
                if (v.GetProperty("cipher_suite").GetInt32() != 1) continue;
                var suite = MlsCipherSuite.ClassicalControl0x0001;

                var psks = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                foreach (var p in v.GetProperty("external_psks").EnumerateArray())
                    psks[p.GetProperty("psk_id").GetString()!.ToUpperInvariant()] = Hex(p, "psk");

                var kp = MlsKeyPackage.DecodeMlsMessage(Hex(v, "key_package"));

                using var bundle = new MlsKeyPackageBundle(
                    kp,
                    kp.Reference(suite),
                    Hex(v, "init_priv"),
                    Hex(v, "encryption_priv"),
                    Hex(v, "signature_priv"));

                RatchetTree? extTree = v.GetProperty("ratchet_tree").ValueKind == JsonValueKind.Null
                    ? null
                    : RatchetTree.DecodeRatchetTree(Hex(v, "ratchet_tree"));

                var welcomeBytes = Hex(v, "welcome");

                var session = MlsGroupSession.JoinFromWelcome(
                    welcomeBytes,
                    bundle,
                    extTree,
                    psks,
                    MlsSecurityPolicy.RfcVectorConformance);

                Assert.Equal(Hex(v, "initial_epoch_authenticator"), session.EpochAuthenticator);

                foreach (var ep in v.GetProperty("epochs").EnumerateArray())
                {
                    foreach (var propHex in ep.GetProperty("proposals").EnumerateArray())
                    {
                        var pr = new TlsReader(Convert.FromHexString(propHex.GetString()!));
                        var version = (ProtocolVersion)pr.ReadUint16();
                        var wire = (WireFormat)pr.ReadUint16();
                        if (wire == WireFormat.PublicMessage)
                            session.OpenPublicMessage(Convert.FromHexString(propHex.GetString()!));
                        else
                            session.OpenPrivateMessage(Convert.FromHexString(propHex.GetString()!));
                    }

                    byte[] commitWire = Hex(ep, "commit");
                    var cr = new TlsReader(commitWire);
                    _ = cr.ReadUint16();
                    var cWire = (WireFormat)cr.ReadUint16();
                    var ac = cWire == WireFormat.PublicMessage
                        ? session.OpenPublicMessage(commitWire)
                        : session.OpenPrivateMessage(commitWire);

                    var next = session.ProcessCommit(ac, psks);
                    session.Dispose();
                    session = next;
                    Assert.Equal(Hex(ep, "epoch_authenticator"), session.EpochAuthenticator);
                }

                session.Dispose();
                tested++;
            }
            Assert.True(tested > 0);
        }
    }

    [Fact]
    public void PqHybrid0x0020_ThreeDevice_InviteCommitRemoveAndForwardSecrecy_Works()
    {
        var suite = MlsCipherSuite.PqHybrid0x0020;

        var (aliceSigPriv, aliceSigPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (bobSigPriv, bobSigPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (carolSigPriv, carolSigPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);

        var aliceCred = MlsCredential.Basic("alice-dev1"u8.ToArray());
        var bobCred = MlsCredential.Basic("bob-dev1"u8.ToArray());
        var carolCred = MlsCredential.Basic("carol-dev1"u8.ToArray());

        using var alice = MlsGroupSession.CreateNewGroup(suite, RandomNumberGenerator.GetBytes(16), aliceCred, aliceSigPriv, aliceSigPub);
        using var bobKp = MlsGroupSession.CreateKeyPackage(suite, bobCred, bobSigPriv, bobSigPub, 0, ulong.MaxValue);
        using var carolKp = MlsGroupSession.CreateKeyPackage(suite, carolCred, carolSigPriv, carolSigPub, 0, ulong.MaxValue);

        // Alice adds Bob
        using var addBob = alice.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: bobKp.KeyPackage)]);
        var alice2 = addBob.NextSession;
        using var bob = MlsGroupSession.JoinFromWelcome(addBob.WelcomeBytes!, bobKp);

        Assert.Equal(alice2.EpochAuthenticator, bob.EpochAuthenticator);

        // Alice sends bucketed message -> Bob opens
        byte[] msg1 = alice2.SealBucketedApplicationMessage("hello bob over 0x0020"u8);
        var opened1 = bob.OpenPrivateMessage(msg1);
        Assert.Equal("hello bob over 0x0020"u8.ToArray(), opened1.Content.ApplicationData);

        // Replay of same PrivateMessage MUST be rejected!
        Assert.Throws<CryptographicException>(() => bob.OpenPrivateMessage(msg1));

        // Add Carol
        using var addCarol = alice2.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: carolKp.KeyPackage)]);
        var alice3 = addCarol.NextSession;
        var bob3 = bob.ProcessCommit(bob.OpenPrivateMessage(addCarol.CommitPrivateMessageBytes));
        using var carol = MlsGroupSession.JoinFromWelcome(addCarol.WelcomeBytes!, carolKp);

        Assert.Equal(alice3.EpochAuthenticator, bob3.EpochAuthenticator);
        Assert.Equal(alice3.EpochAuthenticator, carol.EpochAuthenticator);

        // Remove Carol with fresh UpdatePath
        using var removeCarol = alice3.CreateCommit([new Proposal(ProposalType.Remove, RemoveLeaf: carol.OwnLeafIndex)]);
        var alice4 = removeCarol.NextSession;
        var bob4 = bob3.ProcessCommit(bob3.OpenPrivateMessage(removeCarol.CommitPrivateMessageBytes));

        // Carol CANNOT process commit that removes her, and CANNOT open post-removal epoch message!
        Assert.Throws<InvalidOperationException>(() => carol.ProcessCommit(carol.OpenPrivateMessage(removeCarol.CommitPrivateMessageBytes)));
        byte[] postRemoveMsg = alice4.SealApplicationMessage("carol is gone"u8);
        Assert.Throws<InvalidDataException>(() => carol.OpenPrivateMessage(postRemoveMsg));

        var openedPostRemove = bob4.OpenPrivateMessage(postRemoveMsg);
        Assert.Equal("carol is gone"u8.ToArray(), openedPostRemove.Content.ApplicationData);

        // Snapshot export / import round-trip preserves session without reusing generations
        byte[] snapshot = bob4.ExportSnapshot();
        using var bobRestored = MlsGroupSession.ImportSnapshot(snapshot);
        Assert.Equal(bob4.EpochAuthenticator, bobRestored.EpochAuthenticator);
        Assert.Throws<CryptographicException>(() => bobRestored.OpenPrivateMessage(postRemoveMsg));

        byte[] msgAfterRestore = alice4.SealApplicationMessage("after snapshot"u8);
        var openedAfterRestore = bobRestored.OpenPrivateMessage(msgAfterRestore);
        Assert.Equal("after snapshot"u8.ToArray(), openedAfterRestore.Content.ApplicationData);

        bob4.Dispose();
        bob3.Dispose();
        alice4.Dispose();
        alice3.Dispose();
        alice2.Dispose();
    }

    [Fact]
    public void FailedPrivateMessageAuthentication_DoesNotConsumeReceiveGeneration()
    {
        var suite = MlsCipherSuite.PqHybrid0x0020;
        var (aliceSigPriv, aliceSigPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (bobSigPriv, bobSigPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);

        using var alice = MlsGroupSession.CreateNewGroup(
            suite,
            RandomNumberGenerator.GetBytes(16),
            MlsCredential.Basic("alice"u8.ToArray()),
            aliceSigPriv,
            aliceSigPub);
        using var bobKeyPackage = MlsGroupSession.CreateKeyPackage(
            suite,
            MlsCredential.Basic("bob"u8.ToArray()),
            bobSigPriv,
            bobSigPub,
            0,
            ulong.MaxValue);
        using var addBob = alice.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: bobKeyPackage.KeyPackage)]);
        using var bob = MlsGroupSession.JoinFromWelcome(addBob.WelcomeBytes!, bobKeyPackage);

        byte[] payload = RandomNumberGenerator.GetBytes(128);
        byte[] validMessage = addBob.NextSession.SealApplicationMessage(payload);
        var reader = new TlsReader(validMessage);
        Assert.Equal((ushort)ProtocolVersion.Mls10, reader.ReadUint16());
        Assert.Equal((ushort)WireFormat.PrivateMessage, reader.ReadUint16());
        var privateMessage = PrivateMessage.ReadFrom(ref reader);
        reader.EnsureConsumed();

        byte[] corruptedCiphertext = privateMessage.Ciphertext.ToArray();
        corruptedCiphertext[^1] ^= 0x01;
        byte[] unauthenticatedMessage = (privateMessage with { Ciphertext = corruptedCiphertext }).EncodeMlsMessage();

        Assert.ThrowsAny<CryptographicException>(() => bob.OpenPrivateMessage(unauthenticatedMessage));

        var opened = bob.OpenPrivateMessage(validMessage);
        Assert.Equal(payload, opened.Content.ApplicationData);
    }

    [Fact]
    public void ResumptionPskRetention_IsBounded_AndClearedOnDispose()
    {
        var suite = MlsCipherSuite.PqHybrid0x0020;
        var (signaturePrivateKey, signaturePublicKey) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        MlsGroupSession current = MlsGroupSession.CreateNewGroup(
            suite,
            RandomNumberGenerator.GetBytes(16),
            MlsCredential.Basic("resumption-owner"u8.ToArray()),
            signaturePrivateKey,
            signaturePublicKey);
        MlsCommitResult? latest = null;

        try
        {
            for (int i = 0; i < 4; i++)
            {
                var next = current.CreateCommit([]);
                if (latest is null)
                    current.Dispose();
                else
                    latest.Dispose();

                latest = next;
                current = next.NextSession;
            }

            var field = typeof(MlsGroupSession).GetField("resumptionPsks", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var retained = (Dictionary<ulong, byte[]>)field.GetValue(current)!;
            Assert.Equal(2, retained.Count);
            byte[][] retainedSecrets = retained.Values.ToArray();

            latest!.Dispose();
            latest = null;

            Assert.Empty(retained);
            Assert.All(retainedSecrets, secret => Assert.All(secret, value => Assert.Equal(0, value)));
        }
        finally
        {
            latest?.Dispose();
        }
    }

    [Fact]
    public void Wycheproof_And_PqHpke_And_CoseMlDsa44_Pass()
    {
        // Wycheproof ML-DSA-44 verification cases
        using var dsaDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(WycheproofDir, "mldsa_44_verify_test.json")));
        int dsaCount = 0;
        foreach (var grp in dsaDoc.RootElement.GetProperty("testGroups").EnumerateArray())
        {
            byte[] pk = Hex(grp, "publicKey");
            foreach (var test in grp.GetProperty("tests").EnumerateArray())
            {
                bool expected = test.GetProperty("result").GetString() == "valid";
                byte[] ctx = test.TryGetProperty("ctx", out var c) ? Convert.FromHexString(c.GetString()!) : [];
                bool actual = SignaturePrimitives.Verify(SignatureAlgorithmKind.MlDsa44, pk, Hex(test, "msg"), Hex(test, "sig"), ctx);
                Assert.Equal(expected, actual);
                dsaCount++;
            }
        }
        Assert.True(dsaCount >= 180);

        // PQ HPKE draft vector
        using var hpkeDoc = JsonDocument.Parse(File.ReadAllBytes(HpkePqFile));
        var v = hpkeDoc.RootElement.EnumerateArray().First(x => x.GetProperty("mode").GetInt32() == 0 && x.GetProperty("kem_id").GetInt32() == 0x647a && x.GetProperty("kdf_id").GetInt32() == 1 && x.GetProperty("aead_id").GetInt32() == 3);
        var hpke = new HpkeSuite(HpkeKemId.MlKem768X25519, HpkeKdfId.HkdfSha256, HpkeAeadId.ChaCha20Poly1305);
        var (sk, pkHybrid) = hpke.DeriveKeyPair(Hex(v, "ikmR"));
        Assert.Equal(Hex(v, "skRm"), sk);
        Assert.Equal(Hex(v, "pkRm"), pkHybrid);
        Assert.Equal(Hex(v, "shared_secret"), hpke.Decap(Hex(v, "enc"), sk));

        // COSE_Sign1 ML-DSA-44 canonical round-trip and tamper rejection
        var (seed, pub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] cose = CoseControl.Sign(seed, purpose: 1, schemaVersion: 1, "hello-cose"u8, "aad"u8);
        Assert.True(CoseControl.TryVerifyAndUnwrap(cose, pub, 1, 1, out int ver, out byte[] payload, "aad"u8));
        Assert.Equal(1, ver);
        Assert.Equal("hello-cose"u8.ToArray(), payload);

        // Wrong purpose, wrong AAD, or tampered byte must fail closed
        Assert.False(CoseControl.TryVerifyAndUnwrap(cose, pub, 2, 1, out _, out _, "aad"u8));
        Assert.False(CoseControl.TryVerifyAndUnwrap(cose, pub, 1, 1, out _, out _, "wrong"u8));
        byte[] tampered = cose.ToArray();
        tampered[^10] ^= 1;
        Assert.False(CoseControl.TryVerifyAndUnwrap(tampered, pub, 1, 1, out _, out _, "aad"u8));
    }

    [Fact]
    public void Deserialization_TreeOperations_And_PassiveClientRandom_Suite1_Pass()
    {
        var suite = MlsCipherSuite.ClassicalControl0x0001;

        using var desDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(MlsVectorsDir, "deserialization.json")));
        foreach (var v in desDoc.RootElement.EnumerateArray())
        {
            byte[] header = Hex(v, "vlbytes_header");
            var r = new TlsReader(header);
            Assert.True(r.TryReadLength(out int decoded));
            Assert.True(r.IsEmpty);
            Assert.Equal(v.GetProperty("length").GetInt32(), decoded);
        }

        using var toDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(MlsVectorsDir, "tree-operations.json")));
        foreach (var v in toDoc.RootElement.EnumerateArray())
        {
            if (v.GetProperty("cipher_suite").GetInt32() != 1) continue;
            var tree = RatchetTree.DecodeRatchetTree(Hex(v, "tree_before"));
            Assert.Equal(Hex(v, "tree_hash_before"), tree.ComputeTreeHash(suite));

            var pr = new TlsReader(Hex(v, "proposal"));
            var prop = Proposal.ReadFrom(ref pr);
            pr.EnsureConsumed();

            uint sender = v.GetProperty("proposal_sender").GetUInt32();
            switch (prop.Type)
            {
                case ProposalType.Add:
                    tree.AddLeaf(prop.AddKeyPackage!.LeafNode);
                    break;
                case ProposalType.Update:
                    tree.UpdateLeaf(checked((int)sender), prop.UpdateLeafNode!);
                    break;
                case ProposalType.Remove:
                    tree.RemoveLeaf(checked((int)prop.RemoveLeaf!.Value));
                    break;
                default:
                    throw new InvalidDataException($"Unexpected proposal type {prop.Type}");
            }

            Assert.Equal(Hex(v, "tree_hash_after"), tree.ComputeTreeHash(suite));
            Assert.Equal(Hex(v, "tree_after"), tree.EncodeRatchetTree());
        }

        using var randDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(MlsVectorsDir, "passive-client-random.json")));
        int randTested = 0;
        foreach (var v in randDoc.RootElement.EnumerateArray())
        {
            if (v.GetProperty("cipher_suite").GetInt32() != 1) continue;
            var psks = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            foreach (var p in v.GetProperty("external_psks").EnumerateArray())
                psks[p.GetProperty("psk_id").GetString()!.ToUpperInvariant()] = Hex(p, "psk");

            var kp = MlsKeyPackage.DecodeMlsMessage(Hex(v, "key_package"));
            using var bundle = new MlsKeyPackageBundle(
                kp, kp.Reference(suite), Hex(v, "init_priv"), Hex(v, "encryption_priv"), Hex(v, "signature_priv"));

            RatchetTree? extTree = v.GetProperty("ratchet_tree").ValueKind == JsonValueKind.Null
                ? null
                : RatchetTree.DecodeRatchetTree(Hex(v, "ratchet_tree"));

            var session = MlsGroupSession.JoinFromWelcome(
                Hex(v, "welcome"), bundle, extTree, psks, MlsSecurityPolicy.RfcVectorConformance);
            Assert.Equal(Hex(v, "initial_epoch_authenticator"), session.EpochAuthenticator);

            foreach (var ep in v.GetProperty("epochs").EnumerateArray())
            {
                foreach (var propHex in ep.GetProperty("proposals").EnumerateArray())
                {
                    byte[] pBytes = Convert.FromHexString(propHex.GetString()!);
                    var pr = new TlsReader(pBytes);
                    _ = pr.ReadUint16();
                    var wire = (WireFormat)pr.ReadUint16();
                    if (wire == WireFormat.PublicMessage) session.OpenPublicMessage(pBytes);
                    else session.OpenPrivateMessage(pBytes);
                }

                byte[] commitWire = Hex(ep, "commit");
                var cr = new TlsReader(commitWire);
                _ = cr.ReadUint16();
                var cWire = (WireFormat)cr.ReadUint16();
                var ac = cWire == WireFormat.PublicMessage
                    ? session.OpenPublicMessage(commitWire)
                    : session.OpenPrivateMessage(commitWire);

                var next = session.ProcessCommit(ac, psks);
                session.Dispose();
                session = next;
                Assert.Equal(Hex(ep, "epoch_authenticator"), session.EpochAuthenticator);
            }
            session.Dispose();
            randTested++;
        }
        Assert.True(randTested > 0);
    }

}
