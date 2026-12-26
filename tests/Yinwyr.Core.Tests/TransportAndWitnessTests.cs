using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class TransportAndWitnessTests
{
    [Fact]
    public void TransportLoopbackPolicyMatchesBuildKind()
    {
        Uri loopback = new("http://127.0.0.1:8787");
#if DEBUG
        using var client = new YinwyrWireClient(loopback);
        Assert.True(YinwyrWireClient.AllowInsecureLoopbackForTests(loopback));
#else
        Assert.False(YinwyrWireClient.AllowInsecureLoopbackForTests(loopback));
        Assert.Throws<ArgumentException>(() => new YinwyrWireClient(loopback));
        byte[] witnessKey = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44).PublicKey;
        Assert.Throws<ArgumentException>(() => new HttpFreshnessWitness(loopback, witnessKey));
#endif
    }

    [Fact]
    public async Task MailboxSocketAcceptsOnlyTheTextWakeHint()
    {
        int wakes = 0;
        Task RecordWake(CancellationToken _)
        {
            wakes++;
            return Task.CompletedTask;
        }

        // A text hint split across frames, followed by a close frame.
        using var accepted = new MemoryStream([0x01, 2, (byte)'w', (byte)'a', 0x80, 2, (byte)'k', (byte)'e', 0x88, 0]);
        using (var socket = WebSocket.CreateFromStream(accepted, isServer: false, subProtocol: null, Timeout.InfiniteTimeSpan))
            await YinwyrWireClient.ReadWakeSignalsAsync(socket, RecordWake, CancellationToken.None);
        Assert.Equal(1, wakes);

        using var rejected = new MemoryStream([0x82, 4, (byte)'w', (byte)'a', (byte)'k', (byte)'e']);
        using var binarySocket = WebSocket.CreateFromStream(rejected, isServer: false, subProtocol: null, Timeout.InfiniteTimeSpan);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            YinwyrWireClient.ReadWakeSignalsAsync(binarySocket, RecordWake, CancellationToken.None));
        Assert.Equal(1, wakes);
    }

    private sealed class MockOhttpHandler(OhttpKeyConfig config, byte[] gwPriv, Func<string, byte[], (HttpStatusCode, byte[])> innerHandler)
        : HttpMessageHandler
    {
        public bool TamperNextResponse { get; set; }
        public string? RetryAfterHeader { get; set; }
        public Uri? LastRequestUri { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequestUri = request.RequestUri;
            byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);

            if (request.Content?.Headers.ContentType?.MediaType == "message/ohttp-req")
            {
                var (bhttpReq, sealResp) = OhttpCodec.DecapsulateRequest(config, gwPriv, body);
                var (method, _, _, path, innerBody) = OhttpCodec.DecodeBinaryHttpRequest(bhttpReq);
                var (status, respBody) = innerHandler($"{method} {path}", innerBody);
                byte[] bhttpResp = OhttpCodec.EncodeBinaryHttpResponse((int)status, "application/cbor", respBody, RetryAfterHeader);
                byte[] encResp = sealResp(bhttpResp);
                if (TamperNextResponse)
                {
                    TamperNextResponse = false;
                    encResp[^1] ^= 0xff;
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(encResp) { Headers = { ContentType = new MediaTypeHeaderValue("message/ohttp-res") } }
                };
            }

            var (directStatus, directBody) = innerHandler($"{request.Method.Method} {request.RequestUri!.PathAndQuery}", body);
            return new HttpResponseMessage(directStatus)
            {
                Content = new ByteArrayContent(directBody) { Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") } }
            };
        }
    }

    [Fact]
    public void BinaryHttpResponseRetryAfterRoundTrips()
    {
        byte[] delta = OhttpCodec.EncodeBinaryHttpResponse(503, "application/cbor", [1, 2], "120");
        _ = OhttpCodec.DecodeBinaryHttpResponse(delta, out long? retryAfter);
        Assert.Equal(120, retryAfter);

        string when = DateTimeOffset.UtcNow.AddSeconds(90).ToString("R");
        byte[] date = OhttpCodec.EncodeBinaryHttpResponse(429, "application/cbor", [], when);
        _ = OhttpCodec.DecodeBinaryHttpResponse(date, out long? dateRetry);
        Assert.InRange(dateRetry!.Value, 80, 91);
    }

    [Fact]
    public async Task OhttpRelayPropagatesInnerRetryAfter()
    {
        var suite = new HpkeSuite(HpkeKemId.DhkemX25519HkdfSha256, HpkeKdfId.HkdfSha256, HpkeAeadId.ChaCha20Poly1305);
        var (gwPriv, gwPub) = suite.GenerateKeyPair();
        var keyConfig = new OhttpKeyConfig(9, HpkeKemId.DhkemX25519HkdfSha256, HpkeKdfId.HkdfSha256,
            HpkeAeadId.ChaCha20Poly1305, gwPub);
        var handler = new MockOhttpHandler(keyConfig, gwPriv, (route, _) =>
        {
            Assert.Equal("POST /v1/lookup", route);
            return (HttpStatusCode.ServiceUnavailable, []);
        }) { RetryAfterHeader = "77" };
        using var client = new YinwyrWireClient(new Uri("https://api.yinwyr.example"), handler);
        client.ConfigureOhttpRelay(new Uri("https://relay.independent-operator.example/ohttp"), keyConfig);
        var ex = await Assert.ThrowsAsync<ServiceBusyException>(
            () => client.LookupControlLogAsync(RandomNumberGenerator.GetBytes(32), null));
        Assert.Equal(77, ex.RetryAfterSeconds);
    }

    [Theory]
    [InlineData(HpkeKemId.DhkemX25519HkdfSha256)]
    [InlineData(HpkeKemId.MlKem768X25519)]
    public async Task OhttpRelay_EncapsulatesInboxPut_And_RejectsTamperedResponse(HpkeKemId kemId)
    {
        var suite = new HpkeSuite(kemId, HpkeKdfId.HkdfSha256, HpkeAeadId.ChaCha20Poly1305);
        var (gwPriv, gwPub) = suite.GenerateKeyPair();
        var keyConfig = new OhttpKeyConfig(7, kemId, HpkeKdfId.HkdfSha256, HpkeAeadId.ChaCha20Poly1305, gwPub);

        byte[]? observedCiphertext = null;
        var handler = new MockOhttpHandler(keyConfig, gwPriv, (route, body) =>
        {
            Assert.Equal("POST /v1/inbox/put", route);
            var r = new CborCanonicalReader(body);
            int count = r.ReadMapHeader(8);
            for (int i = 0; i < count; i++)
            {
                long k = r.ReadInt64();
                if (k == 4) observedCiphertext = r.ReadBytes(65_536).ToArray();
                else if (k == 6) _ = r.ReadInt64();
                else _ = r.ReadBytes(64);
            }
            return (HttpStatusCode.OK, [0xa1, 0x01, 0x01]);
        });

        using var client = new YinwyrWireClient(new Uri("https://api.yinwyr.example"), handler);
        Assert.Throws<ArgumentException>(() =>
            client.ConfigureOhttpRelay(new Uri("https://api.yinwyr.example/relay"), keyConfig));

        var relayUri = new Uri("https://relay.independent-operator.example/ohttp");
        client.ConfigureOhttpRelay(relayUri, keyConfig);

        byte[] msg = "sealed-mls-envelope"u8.ToArray();
        var res = await client.PutInboxAsync(
            RandomNumberGenerator.GetBytes(16),
            RandomNumberGenerator.GetBytes(32),
            RandomNumberGenerator.GetBytes(16),
            msg,
            SHA384.HashData(msg),
            1_700_010_000);

        Assert.True(res.Accepted);
        Assert.Equal(relayUri, handler.LastRequestUri);
        Assert.Equal(msg, observedCiphertext);

        handler.TamperNextResponse = true;
        await Assert.ThrowsAnyAsync<CryptographicException>(() => client.PutInboxAsync(
            RandomNumberGenerator.GetBytes(16),
            RandomNumberGenerator.GetBytes(32),
            RandomNumberGenerator.GetBytes(16),
            msg,
            SHA384.HashData(msg),
            1_700_010_000));
    }

    [Fact]
    public async Task DeviceProofOfPossession_SignsCanonicalTranscriptWithP256Key()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var param = ecdsa.ExportParameters(includePrivateParameters: true);
        byte[] token = RandomNumberGenerator.GetBytes(32);
        string tokenHex = Convert.ToHexStringLower(token);

        string? capturedPop = null;
        string? capturedAuth = null;
        byte[]? capturedBody = null;
        var handler = new CaptureHandler((req, body) =>
        {
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedPop = req.Headers.GetValues("X-Yinwyr-Proof").Single();
            capturedBody = body;
            return [0x80]; // empty CBOR array
        });

        using var client = new YinwyrWireClient(new Uri("https://api.yinwyr.example"), handler);
        client.SetSessionToken(tokenHex);
        client.SetDeviceProofKey(param.D);
        CryptographicOperations.ZeroMemory(param.D);

        var items = await client.PullInboxAsync(RandomNumberGenerator.GetBytes(16), 0, 10);
        Assert.Empty(items);
        Assert.Equal($"Bearer {tokenHex}", capturedAuth);
        Assert.NotNull(capturedPop);
        Assert.NotNull(capturedBody);

        string[] parts = capturedPop!.Split('.');
        Assert.Equal(3, parts.Length);

        string transcript = $"YINWYR-POP-V1\nPOST\n/v1/inbox/pull\n{parts[0]}\n{parts[1]}\n{Convert.ToHexStringLower(SHA256.HashData(capturedBody!))}\n{Convert.ToHexStringLower(SHA256.HashData(token))}";
        string b64 = parts[2].Replace('-', '+').Replace('_', '/');
        b64 += new string('=', (4 - b64.Length % 4) % 4);
        byte[] sig = Convert.FromBase64String(b64);

        Assert.True(ecdsa.VerifyData(System.Text.Encoding.UTF8.GetBytes(transcript), sig, HashAlgorithmName.SHA256));
        Assert.False(ecdsa.VerifyData("tampered"u8, sig, HashAlgorithmName.SHA256));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task DirectoryLookupAppliesWholeLogLimitsAcrossPages(bool byBytes, bool exceedsLimit)
    {
        int recordSize = byBytes ? EncryptedVault.MaxControlRecordBytes : 1;
        int limit = byBytes ? EncryptedVault.MaxControlLogBytes / recordSize : EncryptedVault.MaxControlRecords;
        int records = exceedsLimit ? limit + 1 : limit;
        int pageSize = byBytes ? 3 : 32;
        int offset = 0;
        var record = new byte[recordSize];
        using var handler = new CaptureHandler((request, _) =>
        {
            Assert.Equal("/v1/lookup", request.RequestUri!.AbsolutePath);
            int count = Math.Min(pageSize, records - offset);
            using var writer = new CborCanonicalWriter();
            writer.WriteMapHeader(3);
            writer.WriteInt(1);
            writer.WriteArrayHeader(count);
            for (int i = 0; i < count; i++) writer.WriteBytes(record);
            offset += count;
            writer.WriteInt(2);
            writer.WriteInt(offset);
            writer.WriteInt(3);
            writer.WriteInt(offset < records ? 1 : 0);
            return writer.ToArray();
        });
        using var client = new YinwyrWireClient(new Uri("https://yinwyr.test"), handler);
        if (exceedsLimit)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => client.LookupControlLogAsync(new byte[32], null));
            return;
        }
        var returned = await client.LookupControlLogAsync(new byte[32], null);
        Assert.Equal(limit, returned.Count);
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, byte[], byte[]> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            byte[] resp = respond(request, body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(resp) { Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") } }
            };
        }
    }

    [Fact]
    public async Task HttpFreshnessWitness_UpdatesVaultCheckpoint_And_RejectsRegression()
    {
        string dir = Directory.CreateTempSubdirectory("yinwyr-witness-").FullName;
        byte[] vaultKey = RandomNumberGenerator.GetBytes(32);
        try
        {
            var (recPriv, recPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (_, adminPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (mlsPriv, mlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (_, archPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (witPriv, witPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);

            byte[] svcPub = RandomNumberGenerator.GetBytes(65);
            svcPub[0] = 0x04;
            byte[] acctId = RandomNumberGenerator.GetBytes(32);
            byte[] devId = RandomNumberGenerator.GetBytes(16);
            long t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var dev = new DeviceIdentityRecord(devId, "Desktop", svcPub, mlsPub, archPub, t0);
            byte[] genesis = ControlRecordCodec.SignGenesis(recPriv, recPub, acctId, adminPub, "alice", dev, t0);
            var chain = ControlChainState.FromGenesis(genesis);

            var acct = new StoredAccountState(
                acctId, "alice", "Alice", devId, true, RandomNumberGenerator.GetBytes(32), svcPub,
                mlsPriv, mlsPub, RandomNumberGenerator.GetBytes(32), archPub, null,
                chain.HeadDigest, chain.RecoveryGeneration, chain.Sequence, 0, t0 - 10, false, false);

            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(dir, "w.db"), vaultKey);
            vault.SaveInitialAccount(acct, [genesis], chain);

            long witnessTs = t0;
            bool corruptSig = false;
            var handler = new WitnessStubHandler((reqBody) =>
            {
                var r = new CborCanonicalReader(reqBody);
                _ = r.ReadMapHeader(4);
                byte[]? reqAid = null, reqNonce = null;
                for (int i = 0; i < 3; i++)
                {
                    long k = r.ReadInt64();
                    if (k == 1) reqAid = r.ReadBytes(32).ToArray();
                    else if (k == 2) _ = r.ReadBytes(48);
                    else if (k == 3) reqNonce = r.ReadBytes(16).ToArray();
                }

                var comm = new WitnessHeadCommitment(reqAid!, chain.RecoveryGeneration, chain.Sequence, chain.HeadDigest, 0, null, reqNonce!, witnessTs, []);
                byte[] sig = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, witPriv, FreshnessEvaluator.EncodeWitnessCommitmentBody(comm));
                if (corruptSig) sig[0] ^= 0xff;

                using var cw = new CborCanonicalWriter();
                cw.WriteCanonicalMap([
                    (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(comm.AccountId)),
                    (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeUInt(comm.RecoveryGeneration)),
                    (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeUInt(comm.Sequence)),
                    (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeBytes(comm.ControlHeadDigest)),
                    (CborCanonicalWriter.EncodeInt(5), CborCanonicalWriter.EncodeUInt(comm.SyncDeletionFloor)),
                    (CborCanonicalWriter.EncodeInt(7), CborCanonicalWriter.EncodeBytes(comm.Nonce)),
                    (CborCanonicalWriter.EncodeInt(8), CborCanonicalWriter.EncodeInt(comm.WitnessTimestampUnixSeconds)),
                    (CborCanonicalWriter.EncodeInt(9), CborCanonicalWriter.EncodeBytes(sig)),
                ]);
                return cw.ToArray();
            });

            using var witness = new HttpFreshnessWitness(new Uri("https://witness.independent.example"), witPub, handler: handler);
            var ok = await witness.FetchAndVerifyWithVaultAsync(vault, chain, t0);
            Assert.True(ok.AllowsSensitiveOperations);
            Assert.Equal(witnessTs, vault.LoadAccountState()!.HighWaterWitnessTimestamp);

            // Regressing witness timestamp must fail closed
            witnessTs = t0 - 5;
            var regressed = await witness.FetchAndVerifyWithVaultAsync(vault, chain, t0);
            Assert.False(regressed.AllowsSensitiveOperations);
            Assert.Equal(FreshnessStatus.ClockRegression, regressed.Status);

            // Tampered witness signature must fail closed
            witnessTs = t0 + 1;
            corruptSig = true;
            var tampered = await witness.FetchAndVerifyWithVaultAsync(vault, chain, t0 + 1);
            Assert.False(tampered.AllowsSensitiveOperations);
            Assert.Equal(FreshnessStatus.MissingWitness, tampered.Status);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vaultKey);
            Directory.Delete(dir, true);
        }
    }

    private sealed class WitnessStubHandler(Func<byte[], byte[]> respond) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            byte[] resp = respond(body);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(resp) { Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") } }
            };
        }
    }

    [Fact]
    public void AdversarialStateModel_RevokedDeviceCannotDecryptNextEpoch_And_EquivocationFreezesAccount()
    {
        long t = 1_700_000_000;
        var (recPriv, recPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (adminPriv, adminPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (d1MlsPriv, d1MlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (_, d1ArchPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (d2MlsPriv, d2MlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (_, d2ArchPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (peerMlsPriv, peerMlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);

        byte[] acctId = RandomNumberGenerator.GetBytes(32);
        byte[] d1Id = RandomNumberGenerator.GetBytes(16);
        byte[] d2Id = RandomNumberGenerator.GetBytes(16);
        byte[] peerId = RandomNumberGenerator.GetBytes(16);

        byte[] s1 = RandomNumberGenerator.GetBytes(65); s1[0] = 0x04;
        byte[] s2 = RandomNumberGenerator.GetBytes(65); s2[0] = 0x04;

        var d1 = new DeviceIdentityRecord(d1Id, "Desktop", s1, d1MlsPub, d1ArchPub, t);
        var d2 = new DeviceIdentityRecord(d2Id, "Phone", s2, d2MlsPub, d2ArchPub, t);

        byte[] genesis = ControlRecordCodec.SignGenesis(recPriv, recPub, acctId, adminPub, "alice", d1, t);
        byte[] addD2 = ControlRecordCodec.SignAdminAction(adminPriv, new ControlPayload(
            ControlRecordCodec.CurrentSchemaVersion, ControlRecordType.AddDevice, acctId,
            1, 1, ControlRecordCodec.DigestOfRecord(genesis), ControlRecordCodec.CurrentProtocolFloor,
            recPub, adminPub, "alice", d2, null, null, null, null, null, null, t + 1, SHA256.HashData(RandomNumberGenerator.GetBytes(32))));

        var chain = ControlChainState.ReplayLog([genesis, addD2]);

        // Competing sibling at sequence 1 signed by admin MUST freeze the account on detection
        var (_, rogueMlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (_, rogueArchPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] sRogue = RandomNumberGenerator.GetBytes(65); sRogue[0] = 0x04;
        var rogueDev = new DeviceIdentityRecord(RandomNumberGenerator.GetBytes(16), "Rogue", sRogue, rogueMlsPub, rogueArchPub, t + 1);
        byte[] sibling = ControlRecordCodec.SignAdminAction(adminPriv, new ControlPayload(
            ControlRecordCodec.CurrentSchemaVersion, ControlRecordType.AddDevice, acctId,
            1, 1, ControlRecordCodec.DigestOfRecord(genesis), ControlRecordCodec.CurrentProtocolFloor,
            recPub, adminPub, "alice", rogueDev, null, null, null, null, null, null, t + 1, SHA256.HashData(RandomNumberGenerator.GetBytes(32))));

        var equivocationView = ControlChainState.FromGenesis(genesis);
        equivocationView.ApplySuccessor(addD2);
        Assert.Throws<InvalidDataException>(() => equivocationView.ApplySuccessor(sibling));
        Assert.True(equivocationView.IsFrozenEquivocation);

        // Revoke device 2 in MLS and verify device 2 cannot decrypt post-revocation epoch ciphertext
        byte[] groupId = RandomNumberGenerator.GetBytes(32);
        using var kpD2 = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020, MlsCredential.Basic(d2Id), d2MlsPriv, d2MlsPub, (ulong)t, (ulong)(t + 10000));
        using var kpPeer = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020, MlsCredential.Basic(peerId), peerMlsPriv, peerMlsPub, (ulong)t, (ulong)(t + 10000));
        using var d1G0 = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, groupId, MlsCredential.Basic(d1Id), d1MlsPriv, d1MlsPub);
        using var addCommit = d1G0.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: kpD2.KeyPackage), new Proposal(ProposalType.Add, AddKeyPackage: kpPeer.KeyPackage)]);
        using var d2Session = MlsGroupSession.JoinFromWelcome(addCommit.WelcomeBytes!, kpD2);
        using var peerSession = MlsGroupSession.JoinFromWelcome(addCommit.WelcomeBytes!, kpPeer);

        // Device 1 removes device 2 (leaf index 1)
        using var removeCommit = addCommit.NextSession.CreateCommit([new Proposal(ProposalType.Remove, RemoveLeaf: 1)]);
        var peerRemoveAc = peerSession.OpenPrivateMessage(removeCommit.CommitPrivateMessageBytes);
        using var peerNext = peerSession.ProcessCommit(peerRemoveAc);

        // Device 2 cannot process its own removal commit or decrypt messages from the new epoch
        Assert.ThrowsAny<Exception>(() =>
        {
            var ac = d2Session.OpenPrivateMessage(removeCommit.CommitPrivateMessageBytes);
            using var _ = d2Session.ProcessCommit(ac);
        });
        byte[] postRevokeCipher = peerNext.SealBucketedApplicationMessage("post-revocation-secret"u8);
        Assert.ThrowsAny<Exception>(() => { _ = d2Session.OpenPrivateMessage(postRevokeCipher); });

        // Verify removed leaf cannot decrypt even in the same epoch's next messages
        byte[] d1PostRevokeCipher = removeCommit.NextSession.SealBucketedApplicationMessage("also-secret"u8);
        Assert.ThrowsAny<Exception>(() => { _ = d2Session.OpenPrivateMessage(d1PostRevokeCipher); });
    }
}
