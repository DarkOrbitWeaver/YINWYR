using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Sync;

namespace Yinwyr.Core.Transport;

// The service asked the caller to slow down (429 or 503). RetryAfterSeconds
// carries the server Retry-After value when one was sent. This derives from
// HttpRequestException so existing failure handling keeps its exact behavior.
public sealed class ServiceBusyException(string message, HttpStatusCode status, long? retryAfterSeconds)
    : HttpRequestException(message, null, status)
{
    public long? RetryAfterSeconds { get; } = retryAfterSeconds;
}

// The account no longer includes this device, so no password can sign it in.
public sealed class DeviceRemovedException(string message = "This device was removed from your account.")
    : HttpRequestException(message, null, HttpStatusCode.Unauthorized);

// The password was wrong for the salt this device used. CurrentSalt differs when it was changed on another device.
internal sealed class PasswordRefusedException(byte[] currentSalt)
    : HttpRequestException("Incorrect username or password.", null, HttpStatusCode.Unauthorized)
{
    public byte[] CurrentSalt { get; } = currentSalt;
}

// The service rejected the device proof as stale: this device's clock is
// probably wrong, which also fails witness freshness checks. The session
// itself is still fine, so callers must not drop it for this.
public sealed class ServiceClockException()
    : HttpRequestException("Check this device's date and time, then try again.", null, HttpStatusCode.Unauthorized)
{
}

// Typed deterministic-CBOR HTTP/WebSocket client for yinwyr-api.
// Enforces TLS 1.3, optional SPKI pinning, header-only credentials + device PoP,
// optional RFC 9458 OHTTP relay routing for sender-anonymous calls, and bounded reads.
public sealed partial class YinwyrWireClient : IRelayTransport, ICloudArchiveTransport, IDisposable
{
    public const int MaxResponseBytes = 524_288; // 512 KiB per blueprint/EVIDENCE guardrail
    public const int MaxControlBytes = 131_072;

    private readonly HttpClient http;
    private readonly HttpMessageInvoker socketHttp;
    private readonly Uri baseUri;
    private string? activeSessionToken;
    private ECDsa? deviceProofKey;
    private Uri? ohttpRelayUri;
    private OhttpKeyConfig? ohttpGatewayConfig;
    private bool disposed;

    public YinwyrWireClient(
        Uri baseUri,
        HttpMessageHandler? handler = null,
        IReadOnlyCollection<byte[]>? pinnedSpkiSha256 = null)
    {
        if (baseUri.Scheme != Uri.UriSchemeHttps && !AllowInsecureLoopbackForTests(baseUri))
            throw new ArgumentException("YINWYR API endpoint must use HTTPS.", nameof(baseUri));

        this.baseUri = baseUri;
        bool ownsHandler = handler is null;
        if (handler is null)
        {
            var pins = pinnedSpkiSha256?.Select(p => p.ToArray()).ToArray();
            var ssl = new SslClientAuthenticationOptions
            {
                EnabledSslProtocols = System.Security.Authentication.SslProtocols.Tls13,
                // Android's revocation check fails on this transport. Chain and hostname checks still apply.
                CertificateRevocationCheckMode = AllowInsecureLoopbackForTests(baseUri) || OperatingSystem.IsAndroid()
                    ? X509RevocationMode.NoCheck
                    : X509RevocationMode.Online,
                RemoteCertificateValidationCallback = pins is { Length: > 0 }
                    ? (_, cert, chain, errors) => HttpFreshnessWitness.ValidateChainAndSpkiPins(cert, chain, errors, pins)
                    : null
            };
            handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                SslOptions = ssl
            };
        }

        // Use the HTTP client's TLS, pinning and redirect policy for the upgrade too.
        socketHttp = new HttpMessageInvoker(handler, disposeHandler: false);
        http = new HttpClient(handler, disposeHandler: ownsHandler);
        http.BaseAddress = baseUri;
        http.Timeout = TimeSpan.FromSeconds(20);
    }

    internal Uri ServiceEndpoint => baseUri;

    public void SetSessionToken(string? token) => activeSessionToken = token;

    public void SetDeviceProofKey(ReadOnlySpan<byte> serviceP256PrivateKey)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        deviceProofKey?.Dispose();
        deviceProofKey = null;
        if (serviceP256PrivateKey.IsEmpty) return;

        var ecdsa = ECDsa.Create();
        try
        {
            if (serviceP256PrivateKey.Length == 32)
            {
                var p = new ECParameters
                {
                    Curve = ECCurve.NamedCurves.nistP256,
                    D = serviceP256PrivateKey.ToArray()
                };
                ecdsa.ImportParameters(p);
                CryptographicOperations.ZeroMemory(p.D);
            }
            else
            {
                ecdsa.ImportPkcs8PrivateKey(serviceP256PrivateKey, out _);
            }
            deviceProofKey = ecdsa;
        }
        catch
        {
            ecdsa.Dispose();
            throw;
        }
    }

    public void ConfigureOhttpRelay(Uri? relayUri, OhttpKeyConfig? gatewayKeyConfig)
    {
        if (relayUri is null || gatewayKeyConfig is null)
        {
            ohttpRelayUri = null;
            ohttpGatewayConfig = null;
            return;
        }

        if (relayUri.Scheme != Uri.UriSchemeHttps && !AllowInsecureLoopbackForTests(relayUri))
            throw new ArgumentException("OHTTP relay must use HTTPS.", nameof(relayUri));
        if (string.Equals(relayUri.Host, baseUri.Host, StringComparison.OrdinalIgnoreCase) &&
            !AllowInsecureLoopbackForTests(relayUri))
            throw new ArgumentException("OHTTP relay must be hosted independently from the API gateway.", nameof(relayUri));

        ohttpRelayUri = relayUri;
        ohttpGatewayConfig = gatewayKeyConfig;
    }

    public Task<RelayPutResult> PutSiblingInboxAsync(byte[] destinationDeviceId,byte[] writeCapability,byte[] deliveryId,
        byte[] ciphertext,byte[] digest,long expiresAtUnixSeconds,CancellationToken ct=default)=>
        PutInboxCoreAsync(destinationDeviceId,writeCapability,deliveryId,ciphertext,digest,expiresAtUnixSeconds,true,ct);

    public Task<RelayPutResult> PutInboxAsync(byte[] destinationDeviceId,byte[] writeCapability,byte[] deliveryId,
        byte[] ciphertext,byte[] digest,long expiresAtUnixSeconds,CancellationToken ct=default)=>
        PutInboxCoreAsync(destinationDeviceId,writeCapability,deliveryId,ciphertext,digest,expiresAtUnixSeconds,false,ct);

    // Server error bodies are small JSON: {"error":"code","message":"..."}.
    // Read only the code, bounded, so a permanent rejection can name itself.
    internal static string? ReadServiceErrorCode(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty) return null;
        string text = System.Text.Encoding.UTF8.GetString(body[..Math.Min(body.Length, 8192)]);
        int key = text.IndexOf("\"error\"", StringComparison.Ordinal);
        if (key < 0) return null;
        int colon = text.IndexOf(':', key + 7);
        if (colon < 0) return null;
        int start = text.IndexOf('"', colon + 1);
        if (start < 0) return null;
        int end = text.IndexOf('"', start + 1);
        if (end <= start + 1 || end - start > 65) return null;
        string code = text[(start + 1)..end];
        foreach (char c in code)
            if (!(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')) return null;
        return code;
    }

    private async Task<RelayPutResult> PutInboxCoreAsync(
        byte[] destinationDeviceId,
        byte[] writeCapability,
        byte[] deliveryId,
        byte[] ciphertext,
        byte[] digest,
        long expiresAtUnixSeconds,bool sibling,
        CancellationToken ct)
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

        if(sibling)return await PutAuthenticatedEnvelopeAsync("/v1/inbox/sibling-put",w.ToArray(),ct).ConfigureAwait(false);
        var (status, body, retryAfter) = await SendAnonymousCborPostAsync("/v1/inbox/put", w.ToArray(), ct).ConfigureAwait(false);
        if (status == HttpStatusCode.OK || status == HttpStatusCode.Created)
            return new RelayPutResult(true, false, false, null);
        if (status == HttpStatusCode.Conflict)
            return new RelayPutResult(false, true, false, null);
        if (status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            return new RelayPutResult(false, false, true, retryAfter);
        // 400/401/403/404 reject these exact bytes permanently (bad envelope,
        // wrong capability, revoked device): retrying cannot succeed.
        if (status is HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            return new RelayPutResult(false, false, false, null, true, ReadServiceErrorCode(body));

        return new RelayPutResult(false, false, false, null);
    }

    public async Task<IReadOnlyList<byte[]>> LookupControlLogAsync(
        byte[]? accountId,
        string? handle,
        CancellationToken ct = default)
    {
        string? normalizedHandle = handle is null ? null : HandleRules.NormalizeAndValidate(handle);
        if (accountId is null && string.IsNullOrWhiteSpace(normalizedHandle))
            throw new ArgumentException("Provide accountId or handle.");

        // Paged so long control logs stay under response caps. Pages are
        // concatenated in order; chain replay verifies the prefix linkage.
        var list = new List<byte[]>();
        int totalBytes = 0;
        long after = 0;
        const int pageLimit = 32;
        const int maxPages = 128;
        for (int page = 0; page < maxPages; page++)
        {
            byte[] reqBytes;
            using (var w = new CborCanonicalWriter())
            {
                var entries = new List<(byte[] Key, byte[] Val)>
                {
                    accountId is not null
                        ? (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(accountId))
                        : (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeText(normalizedHandle!)),
                    (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeInt(after)),
                    (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeInt(pageLimit)),
                };
                w.WriteCanonicalMap(entries.ToArray());
                reqBytes = w.ToArray();
            }

            var (status, body, retryAfter) = await SendAnonymousCborPostAsync("/v1/lookup", reqBytes, ct).ConfigureAwait(false);
            if (status == HttpStatusCode.NotFound)
            {
                if (list.Count == 0) return [];
                throw new InvalidDataException("Directory log truncated.");
            }
            if (status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                throw new ServiceBusyException($"Directory lookup failed ({(int)status}).", status, retryAfter);
            if (status != HttpStatusCode.OK)
                throw new HttpRequestException($"Directory lookup failed ({(int)status}).", null, status);

            var r = new CborCanonicalReader(body);
            if (r.ReadMapHeader(8) != 3 || r.ReadInt64() != 1)
                throw new InvalidDataException("Malformed directory page.");
            int count = r.ReadArrayHeader(pageLimit);
            if (count > EncryptedVault.MaxControlRecords - list.Count)
                throw new InvalidDataException("Directory log has too many records.");
            for (int j = 0; j < count; j++)
            {
                var record = r.ReadBytes(EncryptedVault.MaxControlRecordBytes);
                if (record.Length == 0) throw new InvalidDataException("Empty directory record.");
                if (record.Length > EncryptedVault.MaxControlLogBytes - totalBytes)
                    throw new InvalidDataException("Directory log exceeds its byte limit.");
                totalBytes += record.Length;
                list.Add(record.ToArray());
            }
            if (r.ReadInt64() != 2) throw new InvalidDataException("Malformed directory page.");
            long nextOffset = r.ReadInt64();
            if (r.ReadInt64() != 3) throw new InvalidDataException("Malformed directory page.");
            long hasMore = r.ReadInt64();
            r.EnsureConsumed();
            if (nextOffset != after + count || hasMore is not (0 or 1) || (hasMore == 1 && count == 0))
                throw new InvalidDataException("Directory page does not advance.");
            after = nextOffset;
            if (hasMore == 0) return list;
        }
        throw new InvalidDataException("Directory log too large.");
    }

    public Task<IReadOnlyList<RelayEnvelope>> PullInboxAsync(byte[] deviceId,long afterSequence,int limit,CancellationToken ct=default)=>
        PullMailboxAsync("/v1/inbox/pull",deviceId,afterSequence,limit,ct);

    internal async Task<IReadOnlyList<RelayEnvelope>> PullMailboxAsync(string route,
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

        using var req = BuildCborPost(route, w.ToArray(), includeSession: true);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ThrowIfServiceBusy(resp);
        await ThrowIfAuthFailureAsync(resp, ct);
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

    public Task AckInboxAsync(byte[] deviceId,IReadOnlyList<byte[]> deliveryIds,CancellationToken ct=default)=>
        AckMailboxAsync("/v1/inbox/ack",deviceId,deliveryIds,ct);

    internal async Task AckMailboxAsync(string route,byte[] deviceId,IReadOnlyList<byte[]> deliveryIds,CancellationToken ct=default)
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

        using var req = BuildCborPost(route, w.ToArray(), includeSession: true);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ThrowIfServiceBusy(resp);
        await ThrowIfAuthFailureAsync(resp, ct);
        resp.EnsureSuccessStatusCode();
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
        ThrowIfServiceBusy(resp);
        await ThrowIfAuthFailureAsync(resp, ct);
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
        ThrowIfServiceBusy(resp);
        await ThrowIfAuthFailureAsync(resp, ct);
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

    internal ClientWebSocket CreateWakeSocket()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (activeSessionToken is not { Length: > 0 } token || deviceProofKey is null)
            throw new InvalidOperationException("The mailbox wake channel requires a device session.");

        string proof = BuildPopHeader("GET", "/v1/socket", [], token);
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + token);
        socket.Options.SetRequestHeader("X-Yinwyr-Proof", proof);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
        return socket;
    }

    internal async Task ConnectWakeSocketAsync(ClientWebSocket socket, CancellationToken ct)
    {
        var uri = new UriBuilder(new Uri(baseUri, "/v1/socket"))
        {
            Scheme = baseUri.Scheme == Uri.UriSchemeHttps ? "wss" : "ws"
        }.Uri;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        await socket.ConnectAsync(uri, socketHttp, timeout.Token).ConfigureAwait(false);
    }

    // A hint only says "check the inbox". Hints that arrive while a refresh is running collapse
    // into one follow-up so a burst of deliveries cannot multiply Worker requests.
    internal static async Task ReadWakeSignalsAsync(WebSocket socket, Func<CancellationToken, Task> onWake, CancellationToken ct)
    {
        var hints = Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropWrite,
            SingleReader = true,
            SingleWriter = true
        });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var refreshes = RefreshHintsAsync();

        async Task RefreshHintsAsync()
        {
            try
            {
                await foreach (var _ in hints.Reader.ReadAllAsync(stop.Token).ConfigureAwait(false))
                    await onWake(stop.Token).ConfigureAwait(false);
            }
            catch
            {
                stop.Cancel();
                throw;
            }
        }

        try
        {
            await ReadHintsAsync(socket, hints.Writer, stop.Token).ConfigureAwait(false);
            hints.Writer.TryComplete();
            await refreshes.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            stop.Cancel();
            hints.Writer.TryComplete();
            // Wait for the running refresh so it cannot outlive the socket reader. Keep the error that stopped
            // this method, unless that is only the read being cancelled by a refresh that failed.
            try { await refreshes.ConfigureAwait(false); }
            catch when (ex is not OperationCanceledException || ct.IsCancellationRequested) { }
            catch (OperationCanceledException) { }
            throw;
        }
    }

    private static async Task ReadHintsAsync(WebSocket socket, ChannelWriter<bool> hints, CancellationToken ct)
    {
        byte[] buffer = new byte[4];
        int length = 0;
        while (socket.State == WebSocketState.Open)
        {
            var frame = await socket.ReceiveAsync(buffer.AsMemory(length), ct).ConfigureAwait(false);
            if (frame.MessageType == WebSocketMessageType.Close) return;
            if (frame.MessageType != WebSocketMessageType.Text || frame.Count == 0)
                throw new InvalidDataException("Unexpected mailbox wake frame.");
            length += frame.Count;
            if (!frame.EndOfMessage)
            {
                if (length == buffer.Length) throw new InvalidDataException("Mailbox wake hint is too long.");
                continue;
            }
            if (!buffer.AsSpan(0, length).SequenceEqual("wake"u8))
                throw new InvalidDataException("Unexpected mailbox wake hint.");
            length = 0;
            hints.TryWrite(true);
        }
    }

    // Retry-After can be delay-seconds or an HTTP date. Values in the past
    // count as zero instead of a negative wait.
    internal static long? ReadRetryAfterSeconds(HttpResponseHeaders headers)
    {
        if (headers.RetryAfter?.Delta is TimeSpan delta)
            return Math.Max(0, (long)Math.Ceiling(delta.TotalSeconds));
        if (headers.RetryAfter?.Date is DateTimeOffset date)
            return Math.Max(0, (long)Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds));
        return null;
    }

    // Maps a 401 on an authenticated route to the failure it actually is:
    // stale_pop means this device's clock is off (session still fine);
    // session codes mean the sign-in is gone and must be dropped now, not
    // at local expiry. Anything else falls through to the generic error.
    private async Task ThrowIfAuthFailureAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.StatusCode != HttpStatusCode.Unauthorized) return;
        string? code = null;
        try { code = ReadServiceErrorCode(await ReadBoundedBytesAsync(response.Content, 8192, ct).ConfigureAwait(false)); }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException) { }
        if (code == "stale_pop")
            throw new ServiceClockException();
        if (code is "session_expired" or "invalid_token" or "invalid_device_session" or "missing_auth")
            throw new SessionExpiredException();
    }

    private static void ThrowIfServiceBusy(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            throw new ServiceBusyException(
                $"Service returned {(int)response.StatusCode}.",
                response.StatusCode,
                ReadRetryAfterSeconds(response.Headers));
    }

    private async Task<(HttpStatusCode Status, byte[] Body, long? RetryAfter)> SendAnonymousCborPostAsync(
        string path,
        byte[] cborBody,
        CancellationToken ct)
    {
        if (ohttpRelayUri is not null && ohttpGatewayConfig is not null)
        {
            var targetUri = new Uri(baseUri, path);
            byte[] bhttp = OhttpCodec.EncodeBinaryHttpRequest("POST", targetUri, "application/cbor", cborBody);
            var (encReq, ctx) = OhttpCodec.EncapsulateRequest(ohttpGatewayConfig, bhttp);
            using (ctx)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, ohttpRelayUri)
                {
                    Content = new ByteArrayContent(encReq)
                };
                req.Content.Headers.ContentType = new MediaTypeHeaderValue("message/ohttp-req");
                using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    return (resp.StatusCode, [], ReadRetryAfterSeconds(resp.Headers));

                byte[] encResp = await ReadBoundedBytesAsync(resp.Content, MaxResponseBytes, ct).ConfigureAwait(false);
                byte[] bhttpResp = ctx.DecapsulateResponse(encResp);
                var (innerStatus, innerBody) = OhttpCodec.DecodeBinaryHttpResponse(bhttpResp, out long? innerRetry);
                return ((HttpStatusCode)innerStatus, innerBody, innerRetry);
            }
        }

        using var direct = BuildCborPost(path, cborBody, includeSession: false);
        using var directResp = await http.SendAsync(direct, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        long? retry = ReadRetryAfterSeconds(directResp.Headers);
        byte[] directBody = await ReadBoundedBytesAsync(directResp.Content, MaxResponseBytes, ct).ConfigureAwait(false);
        return (directResp.StatusCode, directBody, retry);
    }

    private HttpRequestMessage BuildCborPost(string path, byte[] body, bool includeSession)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new ByteArrayContent(body)
        };
        req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/cbor");
        if (includeSession && !string.IsNullOrEmpty(activeSessionToken))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", activeSessionToken);
            if (deviceProofKey is not null)
                req.Headers.TryAddWithoutValidation("X-Yinwyr-Proof", BuildPopHeader("POST", path, body, activeSessionToken));
        }
        return req;
    }

    internal string BuildPopHeader(string method, string path, ReadOnlySpan<byte> body, string bearerTokenHex)
    {
        var key = deviceProofKey ?? throw new InvalidOperationException("Device proof key not configured.");
        long ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string nonceHex = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        byte[] tokenBytes = Convert.FromHexString(bearerTokenHex);
        string tokenHash;
        try { tokenHash = Convert.ToHexStringLower(SHA256.HashData(tokenBytes)); }
        finally { CryptographicOperations.ZeroMemory(tokenBytes); }
        string bodyHash = Convert.ToHexStringLower(SHA256.HashData(body));
        string transcript = string.Create(CultureInfo.InvariantCulture,
            $"YINWYR-POP-V1\n{method.ToUpperInvariant()}\n{path}\n{ts}\n{nonceHex}\n{bodyHash}\n{tokenHash}");
        byte[] sig = key.SignData(System.Text.Encoding.UTF8.GetBytes(transcript), HashAlgorithmName.SHA256);
        string b64u = Convert.ToBase64String(sig).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return string.Create(CultureInfo.InvariantCulture, $"{ts}.{nonceHex}.{b64u}");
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

    // Plain HTTP loopback exists only for the Debug local Worker. Shipping builds
    // must be unable to construct an insecure transport even through a stale profile.
    internal static bool AllowInsecureLoopbackForTests(Uri uri)
    {
#if DEBUG
        return uri.IsLoopback && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase);
#else
        _ = uri;
        return false;
#endif
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        activeSessionToken = null;
        deviceProofKey?.Dispose();
        deviceProofKey = null;
        socketHttp.Dispose();
        http.Dispose();
    }
}
