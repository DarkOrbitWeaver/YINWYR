using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

// Independent consistency witness client over HTTPS + deterministic CBOR.
// Requires explicit witness endpoint and pinned ML-DSA-44 public key; never weakens TLS validation.
public sealed class HttpFreshnessWitness : IFreshnessWitness, IDisposable
{
    private const int MaxResponseBytes = 16_384;
    // One batch reply carries a signature per account, so it is larger than a single commitment.
    private const int MaxBatchResponseBytes = 32_768;

    private readonly HttpClient http;
    private readonly byte[] witnessPublicKey;
    private bool disposed;

    public HttpFreshnessWitness(
        Uri witnessBaseUri,
        byte[] witnessMlDsa44PublicKey,
        IReadOnlyCollection<byte[]>? pinnedSpkiSha256 = null,
        HttpMessageHandler? handler = null)
    {
        if (witnessBaseUri.Scheme != Uri.UriSchemeHttps &&
            !YinwyrWireClient.AllowInsecureLoopbackForTests(witnessBaseUri))
            throw new ArgumentException("Witness endpoint must use HTTPS.", nameof(witnessBaseUri));
        if (witnessMlDsa44PublicKey.Length != Crypto.SignaturePrimitives.MlDsa44PublicKeySize)
            throw new ArgumentException("Invalid ML-DSA-44 witness public key.", nameof(witnessMlDsa44PublicKey));

        witnessPublicKey = witnessMlDsa44PublicKey.ToArray();
        if (handler is not null)
        {
            http = new HttpClient(handler, disposeHandler: false);
        }
        else
        {
            var pins = pinnedSpkiSha256?.Select(p => p.ToArray()).ToArray();
            var sockets = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                SslOptions = new SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls13,
                    // Match the service client's Android revocation behavior.
                    CertificateRevocationCheckMode = OperatingSystem.IsAndroid()
                        ? X509RevocationMode.NoCheck
                        : X509RevocationMode.Online,
                    RemoteCertificateValidationCallback = pins is { Length: > 0 }
                        ? (_, cert, chain, errors) => ValidateChainAndSpkiPins(cert, chain, errors, pins)
                        : null
                }
            };
            http = new HttpClient(sockets);
        }

        http.BaseAddress = witnessBaseUri;
        http.Timeout = TimeSpan.FromSeconds(10);
    }

    public ReadOnlySpan<byte> WitnessPublicKey => witnessPublicKey;

    public async Task<WitnessHeadCommitment?> FetchFreshCommitmentAsync(
        ReadOnlyMemory<byte> accountId,
        ReadOnlyMemory<byte> expectedControlHeadDigest,
        ReadOnlyMemory<byte> nonce,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (accountId.Length != 32 || nonce.Length != 16)
            throw new ArgumentException("Invalid accountId or nonce.");

        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(accountId.Span)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(expectedControlHeadDigest.Span)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeBytes(nonce.Span)),
        ]);

        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/witness/head")
        {
            Content = new ByteArrayContent(w.ToArray())
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/cbor");

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        // A rate limit says nothing about the directory head. Don't spend a lookup and ask again.
        if (resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            throw new ServiceBusyException("Witness busy.", resp.StatusCode,
                YinwyrWireClient.ReadRetryAfterSeconds(resp.Headers) ?? 10);
        if (!resp.IsSuccessStatusCode) return null;

        byte[] body = await ReadBoundedAsync(resp.Content, MaxResponseBytes, ct).ConfigureAwait(false);
        return DecodeCommitment(body);
    }
    // One request carries up to MaxAccountsPerBatch accounts. Each entry in the reply is a
    // complete single-account commitment with its own nonce, timestamp and signature, so this
    // path reuses the same decoder and the same signature check as the single route.
    public async Task<IReadOnlyList<WitnessHeadOutcome>?> FetchFreshCommitmentsAsync(
        IReadOnlyList<WitnessHeadRequest> requests,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (requests.Count is < 1 or > FreshnessEvaluator.MaxAccountsPerBatch)
            throw new ArgumentOutOfRangeException(nameof(requests));
        foreach (var request in requests)
        {
            if (request.AccountId.Length != 32 || request.ExpectedControlHeadDigest.Length != 48 || request.Nonce.Length != 16)
                throw new ArgumentException("Invalid accountId, expected head or nonce.", nameof(requests));
        }

        byte[] body;
        using (var w = new CborCanonicalWriter())
        {
            w.WriteMapHeader(1);
            w.WriteInt(1);
            w.WriteArrayHeader(requests.Count);
            foreach (var request in requests)
            {
                w.WriteMapHeader(3);
                w.WriteInt(1);
                w.WriteBytes(request.AccountId);
                w.WriteInt(2);
                w.WriteBytes(request.ExpectedControlHeadDigest);
                w.WriteInt(3);
                w.WriteBytes(request.Nonce);
            }
            body = w.ToArray();
        }

        using var req = new HttpRequestMessage(HttpMethod.Post, "/v1/witness/heads")
        {
            Content = new ByteArrayContent(body)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/cbor");

        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
            throw new ServiceBusyException("Witness busy.", resp.StatusCode,
                YinwyrWireClient.ReadRetryAfterSeconds(resp.Headers) ?? 10);
        // A witness without the batch route, or one that refuses the call, says nothing about any
        // account. The caller asks per account instead of guessing at the heads.
        if (!resp.IsSuccessStatusCode) return null;

        byte[] reply = await ReadBoundedAsync(resp.Content, MaxBatchResponseBytes, ct).ConfigureAwait(false);
        return DecodeBatchReply(reply, requests);
    }

    // Returns null when the reply is malformed, short, or does not answer the accounts in the
    // order they were asked for. A partial batch is never trusted as a whole.
    internal static IReadOnlyList<WitnessHeadOutcome>? DecodeBatchReply(byte[] bytes, IReadOnlyList<WitnessHeadRequest> requests)
    {
        try
        {
            var r = new CborCanonicalReader(bytes);
            if (r.ReadMapHeader(1) != 1 || r.ReadInt32() != 1) return null;
            int count = r.ReadArrayHeader(FreshnessEvaluator.MaxAccountsPerBatch);
            if (count != requests.Count) return null;

            var outcomes = new List<WitnessHeadOutcome>(count);
            for (int i = 0; i < count; i++)
            {
                int fields = r.ReadMapHeader(3);
                if (fields is < 2 or > 3) return null;
                if (r.ReadInt32() != 1) return null;
                int status = r.ReadInt32();
                if (r.ReadInt32() != 2) return null;
                byte[] accountId = r.ReadBytes(32).ToArray();
                if (!accountId.AsSpan().SequenceEqual(requests[i].AccountId)) return null;

                WitnessHeadCommitment? commitment = null;
                if (fields == 3)
                {
                    if (r.ReadInt32() != 3) return null;
                    commitment = DecodeCommitment(r.ReadBytes(MaxResponseBytes));
                    if (!commitment.AccountId.AsSpan().SequenceEqual(accountId)) return null;
                }
                if (status is < 0 or > 5) return null;
                if ((status == (int)WitnessBatchStatus.Verified) != (commitment is not null)) return null;

                outcomes.Add(new WitnessHeadOutcome(accountId, (WitnessBatchStatus)status, commitment));
            }
            r.EnsureConsumed();
            return outcomes;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or OverflowException)
        {
            return null;
        }
    }

    public async Task<FreshnessDecision> FetchAndVerifyWithVaultAsync(
        EncryptedVault vault,
        ControlChainState chain,
        long localNowUnixSeconds,
        CancellationToken ct = default)
    {
        var account = vault.ReadDirectoryCheckpoint();
        if (!account.AccountId.AsSpan().SequenceEqual(chain.AccountId) ||
            !account.HeadDigest.AsSpan().SequenceEqual(chain.HeadDigest) || account.Unavailable)
            throw new InvalidDataException("Witness checkpoint must bind the active durable local account.");
        byte[] nonce = RandomNumberGenerator.GetBytes(16);
        var proof = await FetchFreshCommitmentAsync(chain.AccountId, chain.HeadDigest, nonce, ct).ConfigureAwait(false);
        var decision = FreshnessEvaluator.Evaluate(
            chain,
            proof,
            nonce,
            witnessPublicKey,
            localNowUnixSeconds,
            account.WitnessTimestamp,
            account.DeletionFloor);

        if (decision.AllowsSensitiveOperations && proof is not null)
        {
            vault.AdvanceHighWaterFloors(
                proof.RecoveryGeneration,
                proof.Sequence,
                proof.SyncDeletionFloor,
                proof.WitnessTimestampUnixSeconds,
                proof.ControlHeadDigest);
        }

        return decision;
    }

    public static WitnessHeadCommitment DecodeCommitment(ReadOnlySpan<byte> bytes)
    {
        var r = new CborCanonicalReader(bytes);
        int count = r.ReadMapHeader(12);
        byte[]? aid = null, head = null, archHead = null, nonce = null, sig = null;
        ulong recGen = 0, seq = 0, floor = 0;
        long ts = 0;
        bool sawGen = false, sawSeq = false, sawFloor = false, sawTs = false;
        byte[]? prevKey = null;

        for (int i = 0; i < count; i++)
        {
            var kb = r.ReadEncodedMapKeyAndAdvance(out long k);
            if (prevKey is not null && CborCanonicalWriter.CompareCanonicalBytes(prevKey, kb) >= 0)
                throw new InvalidDataException("Non-canonical witness commitment.");
            prevKey = kb.ToArray();

            switch (k)
            {
                case 1: aid = r.ReadBytes(32).ToArray(); break;
                case 2: recGen = checked((ulong)r.ReadInt64()); sawGen = true; break;
                case 3: seq = checked((ulong)r.ReadInt64()); sawSeq = true; break;
                case 4: head = r.ReadBytes(48).ToArray(); break;
                case 5: floor = checked((ulong)r.ReadInt64()); sawFloor = true; break;
                case 6: archHead = r.ReadBytes(48).ToArray(); break;
                case 7: nonce = r.ReadBytes(16).ToArray(); break;
                case 8: ts = r.ReadInt64(); sawTs = true; break;
                case 9: sig = r.ReadBytes(4096).ToArray(); break;
                default: throw new InvalidDataException("Unknown witness field.");
            }
        }
        r.EnsureConsumed();

        if (aid is null || head is null || nonce is null || sig is null || !sawGen || !sawSeq || !sawFloor || !sawTs)
            throw new InvalidDataException("Incomplete witness commitment.");

        return new WitnessHeadCommitment(aid, recGen, seq, head, floor, archHead is { Length: > 0 } ? archHead : null, nonce, ts, sig);
    }

    internal static bool ValidateChainAndSpkiPins(
        X509Certificate? cert,
        X509Chain? chain,
        SslPolicyErrors errors,
        byte[][] pins)
    {
        if (errors != SslPolicyErrors.None || cert is null)
            return false;

        if (chain is not null)
        {
            foreach (var elem in chain.ChainElements)
            {
                byte[] spkiHash = SHA256.HashData(elem.Certificate.PublicKey.ExportSubjectPublicKeyInfo());
                if (pins.Any(p => CryptographicOperations.FixedTimeEquals(p, spkiHash)))
                    return true;
            }
            return false;
        }

        using var x509 = cert as X509Certificate2 ?? new X509Certificate2(cert);
        byte[] leafPin = SHA256.HashData(x509.PublicKey.ExportSubjectPublicKeyInfo());
        return pins.Any(p => CryptographicOperations.FixedTimeEquals(p, leafPin));
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException("Witness response too large.");
        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buf = new byte[4096];
        int total = 0;
        while (true)
        {
            int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
            if (total > maxBytes) throw new InvalidDataException("Witness stream exceeded limit.");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CryptographicOperations.ZeroMemory(witnessPublicKey);
        http.Dispose();
    }
}
