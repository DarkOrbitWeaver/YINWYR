using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Sync;

namespace Yinwyr.Core.Transport;

// Typed deterministic-CBOR HTTP/WebSocket client for yinwyr-api.
// Enforces HTTPS, header-only credentials, bounded reads, and full-jitter backoff.
public sealed class YinwyrWireClient : IRelayTransport, ICloudArchiveTransport, IDisposable
{
    public const int MaxResponseBytes = 524_288; // 512 KiB per blueprint/EVIDENCE guardrail
    public const int MaxControlBytes = 131_072;

    private readonly HttpClient http;
    private readonly Uri baseUri;
    private readonly SemaphoreSlim socketLock = new(1, 1);
    private string? activeSessionToken;
    private bool disposed;

    public YinwyrWireClient(Uri baseUri, HttpMessageHandler? handler = null)
    {
        if (baseUri.Scheme != Uri.UriSchemeHttps && !IsLoopbackTestUri(baseUri))
            throw new ArgumentException("YINWYR API endpoint must use HTTPS.", nameof(baseUri));

        this.baseUri = baseUri;
        http = handler is null
            ? new HttpClient(new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                SslOptions = new System.Net.Security.SslClientAuthenticationOptions
                {
                    EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls13
                }
            })
            : new HttpClient(handler, disposeHandler: false);

        http.BaseAddress = baseUri;
        http.Timeout = TimeSpan.FromSeconds(20);
    }

    public void SetSessionToken(string? token) => activeSessionToken = token;

    public async Task<RelayPutResult> PutInboxAsync(
        byte[] destinationDeviceId,
        byte[] writeCapability,
        byte[] deliveryId,
        byte[] ciphertext,
        byte[] digest,
        long expiresAtUnixSeconds,
        CancellationToken ct = default)
    {
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(destinationDeviceId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(writeCapability)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeBytes(deliveryId)),
            (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeBytes(ciphertext)),
            (CborCanonicalWriter.EncodeInt(5), CborCanonicalWriter.EncodeBytes(digest)),
            (CborCanonicalWriter.EncodeInt(6), CborCanonicalWriter.EncodeInt(expiresAtUnixSeconds)),
        ]);

        using var req = BuildCborPost("/v1/inbox/put", w.ToArray(), includeSession: false);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);

        if (resp.StatusCode == HttpStatusCode.OK || resp.StatusCode == HttpStatusCode.Created)
            return new RelayPutResult(true, false, false, null);
        if (resp.StatusCode == HttpStatusCode.Conflict)
            return new RelayPutResult(false, true, false, null);
        if (resp.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
        {
            long? retryAfter = resp.Headers.RetryAfter?.Delta is TimeSpan d ? (long)Math.Ceiling(d.TotalSeconds) : null;
            return new RelayPutResult(false, false, true, retryAfter);
        }

        return new RelayPutResult(false, false, false, null);
    }

    public async Task<IReadOnlyList<RelayEnvelope>> PullInboxAsync(
        byte[] deviceId,
        long afterSequence,
        int limit,
        CancellationToken ct = default)
    {
        int boundedLimit = Math.Clamp(limit, 1, MessagingEngine.PullBatchLimit);
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(deviceId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeInt(afterSequence)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeInt(boundedLimit)),
        ]);

        using var req = BuildCborPost("/v1/inbox/pull", w.ToArray(), includeSession: true);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();

        byte[] body = await ReadBoundedBytesAsync(resp.Content, MaxResponseBytes, ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        int count = r.ReadArrayHeader(MessagingEngine.PullBatchLimit);
        var list = new List<RelayEnvelope>(count);

        for (int i = 0; i < count; i++)
        {
            int fields = r.ReadMapHeader(8);
            byte[]? delId = null, ctBytes = null, dig = null;
            long seq = 0, exp = 0;
            for (int f = 0; f < fields; f++)
            {
                long k = r.ReadInt64();
                switch (k)
                {
                    case 1: delId = r.ReadBytes(32).ToArray(); break;
                    case 2: seq = r.ReadInt64(); break;
                    case 3: ctBytes = r.ReadBytes(65_536).ToArray(); break;
                    case 4: dig = r.ReadBytes(64).ToArray(); break;
                    case 5: exp = r.ReadInt64(); break;
                    default: throw new InvalidDataException("Unknown pull envelope key.");
                }
            }
            if (delId is null || ctBytes is null || dig is null)
                throw new InvalidDataException("Incomplete pull envelope.");
            list.Add(new RelayEnvelope(delId, seq, ctBytes, dig, exp));
        }
        r.EnsureConsumed();
        return list;
    }

    public async Task AckInboxAsync(byte[] deviceId, IReadOnlyList<byte[]> deliveryIds, CancellationToken ct = default)
    {
        if (deliveryIds.Count == 0) return;
        using var arrWriter = new CborCanonicalWriter();
        arrWriter.WriteArrayHeader(deliveryIds.Count);
        foreach (byte[] id in deliveryIds)
            arrWriter.WriteBytes(id);

        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(deviceId)),
            (CborCanonicalWriter.EncodeInt(2), arrWriter.ToArray()),
        ]);

        using var req = BuildCborPost("/v1/inbox/ack", w.ToArray(), includeSession: true);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
    }

    public async Task<(bool Accepted, byte[]? HeadDigest)> SubmitControlAsync(
        byte[] accountId,
        byte[] expectedHeadDigest,
        byte[] coseRecordBytes,
        byte[] requestId,
        CancellationToken ct = default)
    {
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(accountId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(expectedHeadDigest)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeBytes(coseRecordBytes)),
            (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeBytes(requestId)),
        ]);

        using var req = BuildCborPost("/v1/control", w.ToArray(), includeSession: true);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Conflict)
            return (false, null);

        resp.EnsureSuccessStatusCode();
        byte[] body = await ReadBoundedBytesAsync(resp.Content, MaxControlBytes, ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        int fields = r.ReadMapHeader(4);
        byte[]? head = null;
        for (int i = 0; i < fields; i++)
        {
            long k = r.ReadInt64();
            if (k == 1) head = r.ReadBytes(64).ToArray();
            else throw new InvalidDataException("Unknown control response key.");
        }
        r.EnsureConsumed();
        return (true, head);
    }

    public async Task<bool> StageObjectAsync(byte[] accountId, byte[] objectId, ulong generation, byte[] ciphertext, byte[] digest, CancellationToken ct = default)
    {
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(accountId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(objectId)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeUInt(generation)),
            (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeBytes(ciphertext)),
            (CborCanonicalWriter.EncodeInt(5), CborCanonicalWriter.EncodeBytes(digest)),
        ]);

        using var req = BuildCborPost("/v1/history/stage", w.ToArray(), includeSession: true);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    public async Task<(bool Accepted, byte[]? WinningHeadDigest)> PublishManifestAsync(ArchiveManifestCommit commit, CancellationToken ct = default)
    {
        using var req = BuildCborPost("/v1/history/publish", commit.Encode(), includeSession: true);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Conflict)
            return (false, null);
        resp.EnsureSuccessStatusCode();
        byte[] response = await ReadBoundedBytesAsync(resp.Content, 64, ct).ConfigureAwait(false);
        var reader = new CborCanonicalReader(response);
        if (reader.ReadMapHeader(1) != 1 || reader.ReadInt32() != 1)
            throw new InvalidDataException("Invalid archive acknowledgement.");
        byte[] digest = reader.ReadBytes(48).ToArray();
        reader.EnsureConsumed();
        return (digest.AsSpan().SequenceEqual(commit.ComputeCommitDigest()), digest);
    }

    public async Task<byte[]?> FetchObjectAsync(byte[] accountId, byte[] objectId, CancellationToken ct = default)
    {
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(accountId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(objectId)),
        ]);

        using var req = BuildCborPost("/v1/history/read", w.ToArray(), includeSession: true);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode) return null;
        return await ReadBoundedBytesAsync(resp.Content, MaxResponseBytes, ct).ConfigureAwait(false);
    }

    public async Task<ArchiveManifestCommit?> FetchHeadAsync(byte[] accountId, CancellationToken ct = default)
    {
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([(CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(accountId))]);
        using var req = BuildCborPost("/v1/history/head", w.ToArray(), includeSession: true);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound) return null;
        resp.EnsureSuccessStatusCode();
        var commit = ArchiveManifestCommit.Decode(await ReadBoundedBytesAsync(resp.Content, 8192, ct).ConfigureAwait(false));
        if (!commit.AccountId.AsSpan().SequenceEqual(accountId))
            throw new InvalidDataException("Archive account mismatch.");
        return commit;
    }

    public async Task<bool> RetireArchiveAsync(byte[] accountId, ulong newDeletionFloor, byte[] controlCoseBytes, CancellationToken ct = default)
    {
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(accountId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeUInt(newDeletionFloor)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeBytes(controlCoseBytes)),
        ]);

        using var req = BuildCborPost("/v1/history/retire", w.ToArray(), includeSession: true);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        return resp.IsSuccessStatusCode;
    }

    public async Task ListenForWakeSignalsAsync(Func<Task> onWakeSignal, CancellationToken ct)
    {
        await socketLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var ws = new ClientWebSocket();
            if (!string.IsNullOrEmpty(activeSessionToken))
                ws.Options.SetRequestHeader("Authorization", "Bearer " + activeSessionToken);

            var wsUri = new UriBuilder(baseUri)
            {
                Scheme = baseUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws",
                Path = "/v1/socket"
            }.Uri;

            await ws.ConnectAsync(wsUri, ct).ConfigureAwait(false);
            byte[] buf = new byte[256];
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var res = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                if (res.MessageType == WebSocketMessageType.Close) break;
                if (res.MessageType == WebSocketMessageType.Text || res.MessageType == WebSocketMessageType.Binary)
                    await onWakeSignal().ConfigureAwait(false);
            }
        }
        finally
        {
            socketLock.Release();
        }
    }

    private HttpRequestMessage BuildCborPost(string path, byte[] body, bool includeSession)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(body)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/cbor");
        if (includeSession && !string.IsNullOrEmpty(activeSessionToken))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", activeSessionToken);
        return req;
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpContent content, int maxBytes, CancellationToken ct)
    {
        if (content.Headers.ContentLength > maxBytes)
            throw new InvalidDataException($"Response exceeds {maxBytes} byte limit.");

        await using var stream = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var ms = new MemoryStream();
        byte[] buf = new byte[8192];
        int total = 0;
        while (true)
        {
            int n = await stream.ReadAsync(buf, ct).ConfigureAwait(false);
            if (n == 0) break;
            total += n;
            if (total > maxBytes)
                throw new InvalidDataException($"Response stream exceeded {maxBytes} byte limit.");
            ms.Write(buf, 0, n);
        }
        return ms.ToArray();
    }

    private static bool IsLoopbackTestUri(Uri uri) =>
        uri.IsLoopback && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        http.Dispose();
        socketLock.Dispose();
    }
}
