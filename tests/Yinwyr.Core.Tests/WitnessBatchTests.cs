using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;
using Xunit;

namespace Yinwyr.Core.Tests;

// One witness request for a group of peers must not soften any per-account proof.
public sealed class WitnessBatchTests
{
    private static (ControlChainState Chain, byte[] Genesis) NewChain(string handle)
    {
        long t = 1_700_000_000;
        var (recPriv, recPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (_, adminPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (_, mlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (_, archPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] signing = RandomNumberGenerator.GetBytes(65);
        signing[0] = 0x04;
        var device = new DeviceIdentityRecord(RandomNumberGenerator.GetBytes(16), "Desktop", signing, mlsPub, archPub, t);
        byte[] genesis = ControlRecordCodec.SignGenesis(recPriv, recPub, RandomNumberGenerator.GetBytes(32), adminPub, handle, device, t);
        return (ControlChainState.FromGenesis(genesis), genesis);
    }

    private static WitnessHeadCommitment SignHead(byte[] seed, ControlChainState chain, byte[] nonce, bool corrupt)
    {
        var unsigned = new WitnessHeadCommitment(chain.AccountId, chain.RecoveryGeneration, chain.Sequence, chain.HeadDigest,
            chain.DeletionFloor, null, nonce, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), []);
        byte[] signature = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, seed,
            FreshnessEvaluator.EncodeWitnessCommitmentBody(unsigned));
        if (corrupt) signature[0] ^= 0xff;
        return unsigned with { WitnessSignature = signature };
    }

    private static byte[] EncodeCommitment(WitnessHeadCommitment c)
    {
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(c.AccountId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeUInt(c.RecoveryGeneration)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeUInt(c.Sequence)),
            (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeBytes(c.ControlHeadDigest)),
            (CborCanonicalWriter.EncodeInt(5), CborCanonicalWriter.EncodeUInt(c.SyncDeletionFloor)),
            (CborCanonicalWriter.EncodeInt(7), CborCanonicalWriter.EncodeBytes(c.Nonce)),
            (CborCanonicalWriter.EncodeInt(8), CborCanonicalWriter.EncodeInt(c.WitnessTimestampUnixSeconds)),
            (CborCanonicalWriter.EncodeInt(9), CborCanonicalWriter.EncodeBytes(c.WitnessSignature))
        ]);
        return w.ToArray();
    }

    private static byte[] EncodeReply(IReadOnlyList<(byte[] Account, int Status, byte[]? Commitment)> entries)
    {
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(1);
        w.WriteInt(1);
        w.WriteArrayHeader(entries.Count);
        foreach (var (account, status, commitment) in entries)
        {
            w.WriteMapHeader(commitment is null ? 2 : 3);
            w.WriteInt(1);
            w.WriteInt(status);
            w.WriteInt(2);
            w.WriteBytes(account);
            if (commitment is not null)
            {
                w.WriteInt(3);
                w.WriteBytes(commitment);
            }
        }
        return w.ToArray();
    }

    private sealed class BatchStub(Func<byte[], (HttpStatusCode Status, byte[] Body)> respond) : HttpMessageHandler
    {
        internal List<string> Paths { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            byte[] body = await request.Content!.ReadAsByteArrayAsync(ct);
            var (status, payload) = respond(body);
            var response = new HttpResponseMessage(status);
            if (payload.Length > 0)
                response.Content = new ByteArrayContent(payload) { Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") } };
            if (status == HttpStatusCode.TooManyRequests)
                response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromSeconds(15));
            return response;
        }
    }

    [Fact]
    public async Task OneRequestCarriesEveryAccountAndEveryEntryStillVerifies()
    {
        var (chainA, _) = NewChain("mira");
        var (chainB, _) = NewChain("jonas");
        var (seed, publicKey) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] nonceA = RandomNumberGenerator.GetBytes(16);
        byte[] nonceB = RandomNumberGenerator.GetBytes(16);
        int observedEntries = 0;

        var handler = new BatchStub(body =>
        {
            var r = new CborCanonicalReader(body);
            Assert.Equal(1, r.ReadMapHeader(1));
            Assert.Equal(1, r.ReadInt32());
            observedEntries = r.ReadArrayHeader(FreshnessEvaluator.MaxAccountsPerBatch);
            return (HttpStatusCode.OK, EncodeReply([
                (chainA.AccountId, 0, EncodeCommitment(SignHead(seed, chainA, nonceA, false))),
                (chainB.AccountId, 0, EncodeCommitment(SignHead(seed, chainB, nonceB, false)))
            ]));
        });
        using var witness = new HttpFreshnessWitness(new Uri("https://witness.independent.example"), publicKey, handler: handler);

        var outcomes = await witness.FetchFreshCommitmentsAsync([
            new WitnessHeadRequest(chainA.AccountId, chainA.HeadDigest, nonceA),
            new WitnessHeadRequest(chainB.AccountId, chainB.HeadDigest, nonceB)
        ]);

        Assert.NotNull(outcomes);
        Assert.Equal(2, observedEntries);
        Assert.Equal(["/v1/witness/heads"], handler.Paths);
        Assert.All(outcomes!, entry => Assert.Equal(WitnessBatchStatus.Verified, entry.Status));

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        Assert.True(FreshnessEvaluator.Evaluate(chainA, outcomes![0].Commitment, nonceA, publicKey, now, 0, 0)
            .AllowsSensitiveOperations);
        Assert.True(FreshnessEvaluator.Evaluate(chainB, outcomes[1].Commitment, nonceB, publicKey, now, 0, 0)
            .AllowsSensitiveOperations);
        Assert.Equal(nonceA, outcomes[0].Commitment!.Nonce);
    }

    [Fact]
    public async Task OneBadEntryDoesNotHideTheOthers()
    {
        var (chainA, _) = NewChain("mira");
        var (chainB, _) = NewChain("jonas");
        var (seed, publicKey) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] nonceA = RandomNumberGenerator.GetBytes(16);
        byte[] nonceB = RandomNumberGenerator.GetBytes(16);

        var handler = new BatchStub(_ => (HttpStatusCode.OK, EncodeReply([
            (chainA.AccountId, 0, EncodeCommitment(SignHead(seed, chainA, nonceA, corrupt: true))),
            (chainB.AccountId, 0, EncodeCommitment(SignHead(seed, chainB, nonceB, corrupt: false)))
        ])));
        using var witness = new HttpFreshnessWitness(new Uri("https://witness.independent.example"), publicKey, handler: handler);

        var outcomes = await witness.FetchFreshCommitmentsAsync([
            new WitnessHeadRequest(chainA.AccountId, chainA.HeadDigest, nonceA),
            new WitnessHeadRequest(chainB.AccountId, chainB.HeadDigest, nonceB)
        ]);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var tampered = FreshnessEvaluator.Evaluate(chainA, outcomes![0].Commitment, nonceA, publicKey, now, 0, 0);
        var honest = FreshnessEvaluator.Evaluate(chainB, outcomes[1].Commitment, nonceB, publicKey, now, 0, 0);
        Assert.False(tampered.AllowsSensitiveOperations);
        Assert.Equal(FreshnessStatus.MissingWitness, tampered.Status);
        Assert.True(honest.AllowsSensitiveOperations);
    }

    [Fact]
    public async Task AReplyForAnotherNonceOrHeadIsRejected()
    {
        var (chainA, _) = NewChain("mira");
        var (chainB, _) = NewChain("jonas");
        var (seed, publicKey) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] nonceA = RandomNumberGenerator.GetBytes(16);
        byte[] nonceB = RandomNumberGenerator.GetBytes(16);
        byte[] otherNonce = RandomNumberGenerator.GetBytes(16);

        var handler = new BatchStub(_ => (HttpStatusCode.OK, EncodeReply([
            (chainA.AccountId, 0, EncodeCommitment(SignHead(seed, chainA, otherNonce, false))),
            (chainB.AccountId, 0, EncodeCommitment(SignHead(seed, chainB, nonceB, false)))
        ])));
        using var witness = new HttpFreshnessWitness(new Uri("https://witness.independent.example"), publicKey, handler: handler);

        var outcomes = await witness.FetchFreshCommitmentsAsync([
            new WitnessHeadRequest(chainA.AccountId, chainA.HeadDigest, nonceA),
            new WitnessHeadRequest(chainB.AccountId, chainB.HeadDigest, nonceB)
        ]);

        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var replayed = FreshnessEvaluator.Evaluate(chainA, outcomes![0].Commitment, nonceA, publicKey, now, 0, 0);
        Assert.Equal(FreshnessStatus.StaleOrExpiredProof, replayed.Status);

        // The same reply against the wrong stored head is a conflict, not a pass.
        var (movedChain, _) = NewChain("mira");
        var stale = FreshnessEvaluator.Evaluate(movedChain, outcomes[1].Commitment, nonceB, publicKey, now, 0, 0);
        Assert.False(stale.AllowsSensitiveOperations);
    }

    [Fact]
    public async Task AReplyThatSkipsAnAccountIsNotTrusted()
    {
        var (chainA, _) = NewChain("mira");
        var (chainB, _) = NewChain("jonas");
        var (seed, publicKey) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        byte[] nonceA = RandomNumberGenerator.GetBytes(16);
        byte[] nonceB = RandomNumberGenerator.GetBytes(16);

        // Only the second account is answered, and it is answered in the wrong position.
        var handler = new BatchStub(_ => (HttpStatusCode.OK, EncodeReply([
            (chainB.AccountId, 0, EncodeCommitment(SignHead(seed, chainB, nonceB, false)))
        ])));
        using var witness = new HttpFreshnessWitness(new Uri("https://witness.independent.example"), publicKey, handler: handler);

        var outcomes = await witness.FetchFreshCommitmentsAsync([
            new WitnessHeadRequest(chainA.AccountId, chainA.HeadDigest, nonceA),
            new WitnessHeadRequest(chainB.AccountId, chainB.HeadDigest, nonceB)
        ]);

        Assert.Null(outcomes);
    }

    [Fact]
    public async Task MoreAccountsThanOneRequestAllowsIsRefused()
    {
        var (_, publicKey) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        using var witness = new HttpFreshnessWitness(new Uri("https://witness.independent.example"), publicKey,
            handler: new BatchStub(_ => (HttpStatusCode.OK, EncodeReply([]))));

        var requests = Enumerable.Range(0, FreshnessEvaluator.MaxAccountsPerBatch + 1)
            .Select(_ => new WitnessHeadRequest(RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(48),
                RandomNumberGenerator.GetBytes(16)))
            .ToArray();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => witness.FetchFreshCommitmentsAsync(requests));
    }

    [Fact]
    public async Task AWitnessWithoutTheBatchRouteReturnsNothingInsteadOfGuessing()
    {
        var (chainA, _) = NewChain("mira");
        var (_, publicKey) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        using var witness = new HttpFreshnessWitness(new Uri("https://witness.independent.example"), publicKey,
            handler: new BatchStub(_ => (HttpStatusCode.NotFound, [])));

        var outcomes = await witness.FetchFreshCommitmentsAsync([
            new WitnessHeadRequest(chainA.AccountId, chainA.HeadDigest, RandomNumberGenerator.GetBytes(16))
        ]);

        Assert.Null(outcomes);
    }

    [Fact]
    public async Task ABusyWitnessStillAsksTheCallerToBackOff()
    {
        var (chainA, _) = NewChain("mira");
        var (_, publicKey) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        using var witness = new HttpFreshnessWitness(new Uri("https://witness.independent.example"), publicKey,
            handler: new BatchStub(_ => (HttpStatusCode.TooManyRequests, [])));

        var busy = await Assert.ThrowsAsync<ServiceBusyException>(() => witness.FetchFreshCommitmentsAsync([
            new WitnessHeadRequest(chainA.AccountId, chainA.HeadDigest, RandomNumberGenerator.GetBytes(16))
        ]));
        Assert.Equal(15, busy.RetryAfterSeconds);
    }

    [Fact]
    public async Task AnIdlePassSpendsOneBatchPerGroupInsteadOfOneRequestPerChat()
    {
        using var service = new ContactServiceFixture();
        await using var owner = await service.CreateAccountAsync("mira");
        var peers = new List<ContactServiceFixture.TestAccount>();
        try
        {
            var fingerprint = RecoveryKeyCodec.ComputeRootFingerprint(
                ControlChainState.ReplayLog(owner.Vault.LoadControlLog()).RecoveryPublicKey);
            for (int i = 0; i < 10; i++)
            {
                var peer = await service.CreateAccountAsync($"peer{i:D2}");
                peers.Add(peer);
                string chat = await peer.Lifecycle.OpenChatWithAsync(owner.Id, fingerprint);
                await peer.Lifecycle.SendDirectTextAsync(owner.Id, "hello", expectedChatId: chat);
                await owner.Lifecycle.SyncDirectInboxesAsync();
            }

            service.Paths.Clear();
            await owner.Lifecycle.SyncDirectInboxesAsync();

            int single = service.Paths.Count(p => p == "/v1/witness/head");
            int batched = service.Paths.Count(p => p == "/v1/witness/heads");
            Assert.Contains("/v1/witness/heads", service.Paths);
            // The account's own head is one single call. Ten chats stay inside two groups.
            Assert.True(single <= 2, $"single witness calls: {single}");
            Assert.InRange(batched, 1, 2);
        }
        finally
        {
            foreach (var peer in peers) await peer.DisposeAsync();
        }
    }

    [Fact]
    public async Task AnOlderWitnessWithoutTheBatchRouteFallsBackToSingleCalls()
    {
        using var service = new ContactServiceFixture();
        await using var owner = await service.CreateAccountAsync("mira");
        await using var peer = await service.CreateAccountAsync("jonas");
        var fingerprint = RecoveryKeyCodec.ComputeRootFingerprint(
            ControlChainState.ReplayLog(owner.Vault.LoadControlLog()).RecoveryPublicKey);
        string chat = await peer.Lifecycle.OpenChatWithAsync(owner.Id, fingerprint);
        await peer.Lifecycle.SendDirectTextAsync(owner.Id, "hello", expectedChatId: chat);
        for (int round = 0; round < 4; round++)
        {
            if (peer.Vault.LoadOutgoingIntroduction(owner.Id) is { } waiting)
                peer.Vault.SaveOutgoingIntroduction(owner.Id, waiting with { RetryAtUnixSeconds = 0 });
            await peer.Lifecycle.SyncDirectInboxesAsync();
            await owner.Lifecycle.SyncDirectInboxesAsync();
        }
        Assert.True(owner.ChatWith(peer)?.Messages.Any(m => m.Body == "hello") ?? false);

        // The same pass against a witness that has no batch route must still verify every chat.
        service.BatchUnavailable = true;
        service.Paths.Clear();
        await owner.Lifecycle.SyncDirectInboxesAsync();

        Assert.Contains("/v1/witness/heads", service.Paths);
        Assert.Contains("/v1/witness/head", service.Paths);
        Assert.True(owner.ChatWith(peer)?.Messages.Any(m => m.Body == "hello") ?? false);
    }
}
