using System.Net;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Transport;

public sealed record LinkDropCreateResult(long ExpiresAtUnixSeconds);

public sealed record LinkDropClaimResult(byte[] AccountId, byte[]? InitEnvelope, long ExpiresAtUnixSeconds);

public sealed record LinkDropApproverStatus(int State, byte[]? RequestEnvelope, long ExpiresAtUnixSeconds);

public sealed record LinkDropNewDevicePollResult(
    int State,
    byte[]? ReplyEnvelope,
    long ExpiresAtUnixSeconds,
    byte[]? AccountId);

public sealed class LinkDropException(string code, string message, HttpStatusCode statusCode)
    : HttpRequestException(message, null, statusCode)
{
    public string Code { get; } = code;
    public bool IsExpired => Code is "drop_expired" or "drop_not_found";
}

public sealed partial class YinwyrWireClient
{
    private async Task<byte[]> SendAuthenticatedLinkDropPostAsync(string path, byte[] cborBody, int maxResponseBytes, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (string.IsNullOrEmpty(activeSessionToken) || deviceProofKey is null)
            throw new SessionExpiredException();
        using var req = BuildCborPost(path, cborBody, includeSession: true);
        using var resp = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ThrowIfServiceBusy(resp);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
            await ThrowIfAuthFailureAsync(resp, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
        {
            byte[] errBody = await ReadBoundedBytesAsync(resp.Content, 2048, ct).ConfigureAwait(false);
            string code = ReadServiceErrorCode(errBody) ?? "link_drop_error";
            throw new LinkDropException(code, $"Link drop rejected ({(int)resp.StatusCode}).", resp.StatusCode);
        }
        if (resp.Content.Headers.ContentType?.MediaType != "application/cbor")
            throw new InvalidDataException("Unexpected link drop response.");
        return await ReadBoundedBytesAsync(resp.Content, maxResponseBytes, ct).ConfigureAwait(false);
    }

    private async Task<byte[]> SendAnonymousLinkDropPostAsync(string path, byte[] cborBody, int maxResponseBytes, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var (status, body, retryAfter) = await SendAnonymousCborPostAsync(path, cborBody, ct).ConfigureAwait(false);
        if (status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            throw new ServiceBusyException($"Link drop service busy ({(int)status}).", status, retryAfter);
        if (status != HttpStatusCode.OK)
        {
            string code = ReadServiceErrorCode(body) ?? "link_drop_error";
            throw new LinkDropException(code, $"Link drop rejected ({(int)status}).", status);
        }
        if (body.Length > maxResponseBytes) throw new InvalidDataException("Link drop response too large.");
        return body;
    }

    public async Task<LinkDropCreateResult> CreateLinkDropOfferAsync(byte[] boxId, byte[] authHash, CancellationToken ct = default)
    {
        if (boxId.Length != 16 || authHash.Length != 32) throw new ArgumentException("Invalid link drop identity.");
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(boxId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(authHash)),
        ]);
        byte[] body = await SendAuthenticatedLinkDropPostAsync("/v1/link/drop/create-offer", w.ToArray(), 128, ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        if (r.ReadMapHeader(1) != 1 || r.ReadInt32() != 1) throw InvalidAccountResponse();
        long expiresAt = r.ReadInt64();
        r.EnsureConsumed();
        ValidateExpiry(expiresAt, 300);
        return new LinkDropCreateResult(expiresAt);
    }

    public async Task<LinkDropCreateResult> CreateLinkDropJoinAsync(byte[] boxId, byte[] authHash, byte[] initEnvelope, CancellationToken ct = default)
    {
        if (boxId.Length != 16 || authHash.Length != 32 || initEnvelope.Length is < 1 or > 2048)
            throw new ArgumentException("Invalid join drop payload.");
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(boxId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(authHash)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeBytes(initEnvelope)),
        ]);
        byte[] body = await SendAnonymousLinkDropPostAsync("/v1/link/drop/create-join", w.ToArray(), 128, ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        if (r.ReadMapHeader(1) != 1 || r.ReadInt32() != 1) throw InvalidAccountResponse();
        long expiresAt = r.ReadInt64();
        r.EnsureConsumed();
        ValidateExpiry(expiresAt, 300);
        return new LinkDropCreateResult(expiresAt);
    }

    public async Task<LinkDropClaimResult> ClaimLinkDropJoinAsync(byte[] boxId, byte[] authToken, CancellationToken ct = default)
    {
        if (boxId.Length != 16 || authToken.Length != 32) throw new ArgumentException("Invalid link drop credentials.");
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(boxId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(authToken)),
        ]);
        byte[] body = await SendAuthenticatedLinkDropPostAsync("/v1/link/drop/claim", w.ToArray(), 4096, ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        int count = r.ReadMapHeader(3);
        byte[]? accountId = null;
        byte[]? initEnvelope = null;
        long expiresAt = 0;
        for (int i = 0; i < count; i++)
        {
            int key = r.ReadInt32();
            if (key == 1) accountId = r.ReadBytes(32).ToArray();
            else if (key == 2) initEnvelope = r.ReadBytes(2048).ToArray();
            else if (key == 3) expiresAt = r.ReadInt64();
            else throw InvalidAccountResponse();
        }
        r.EnsureConsumed();
        if (accountId is not { Length: 32 }) throw InvalidAccountResponse();
        ValidateExpiry(expiresAt, 300);
        return new LinkDropClaimResult(accountId, initEnvelope, expiresAt);
    }

    public async Task<long> SubmitLinkDropRequestAsync(byte[] boxId, byte[] authToken, byte[] requestEnvelope, CancellationToken ct = default)
    {
        if (boxId.Length != 16 || authToken.Length != 32 || requestEnvelope.Length is < 1 or > 24576)
            throw new ArgumentException("Invalid link drop request.");
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(boxId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(authToken)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeBytes(requestEnvelope)),
        ]);
        byte[] body = await SendAnonymousLinkDropPostAsync("/v1/link/drop/submit-request", w.ToArray(), 128, ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        if (r.ReadMapHeader(1) != 1 || r.ReadInt32() != 1) throw InvalidAccountResponse();
        long expiresAt = r.ReadInt64();
        r.EnsureConsumed();
        ValidateExpiry(expiresAt, 300);
        return expiresAt;
    }

    public async Task<LinkDropApproverStatus> PollLinkDropAsApproverAsync(byte[] boxId, byte[] authToken, CancellationToken ct = default)
    {
        if (boxId.Length != 16 || authToken.Length != 32) throw new ArgumentException("Invalid link drop credentials.");
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(boxId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(authToken)),
        ]);
        byte[] body = await SendAuthenticatedLinkDropPostAsync("/v1/link/drop/status-approver", w.ToArray(), 32_768, ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        int count = r.ReadMapHeader(3);
        int state = -1;
        byte[]? requestEnvelope = null;
        long expiresAt = 0;
        for (int i = 0; i < count; i++)
        {
            int key = r.ReadInt32();
            if (key == 1) state = r.ReadInt32();
            else if (key == 2) requestEnvelope = r.ReadBytes(24_576).ToArray();
            else if (key == 3) expiresAt = r.ReadInt64();
            else throw InvalidAccountResponse();
        }
        r.EnsureConsumed();
        if (state is not (0 or 1 or 2)) throw InvalidAccountResponse();
        return new LinkDropApproverStatus(state, requestEnvelope, expiresAt);
    }

    public async Task<long> SubmitLinkDropReplyAsync(byte[] boxId, byte[] authToken, byte[] replyEnvelope, CancellationToken ct = default)
    {
        if (boxId.Length != 16 || authToken.Length != 32 || replyEnvelope.Length is < 1 or > 49152)
            throw new ArgumentException("Invalid link drop reply.");
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(boxId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(authToken)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeBytes(replyEnvelope)),
        ]);
        byte[] body = await SendAuthenticatedLinkDropPostAsync("/v1/link/drop/submit-reply", w.ToArray(), 128, ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        if (r.ReadMapHeader(1) != 1 || r.ReadInt32() != 1) throw InvalidAccountResponse();
        long expiresAt = r.ReadInt64();
        r.EnsureConsumed();
        ValidateExpiry(expiresAt, 300);
        return expiresAt;
    }

    public async Task<LinkDropNewDevicePollResult> PollLinkDropAsNewDeviceAsync(
        byte[] boxId, byte[] authToken, bool consumeReply, CancellationToken ct = default)
    {
        if (boxId.Length != 16 || authToken.Length != 32) throw new ArgumentException("Invalid link drop credentials.");
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(boxId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(authToken)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeInt(consumeReply ? 1 : 0)),
        ]);
        byte[] body = await SendAnonymousLinkDropPostAsync("/v1/link/drop/poll-new", w.ToArray(), 65_536, ct).ConfigureAwait(false);
        var r = new CborCanonicalReader(body);
        int count = r.ReadMapHeader(4);
        int state = -1;
        byte[]? replyEnvelope = null;
        long expiresAt = 0;
        byte[]? accountId = null;
        for (int i = 0; i < count; i++)
        {
            int key = r.ReadInt32();
            if (key == 1) state = r.ReadInt32();
            else if (key == 2) replyEnvelope = r.ReadBytes(49_152).ToArray();
            else if (key == 3) expiresAt = r.ReadInt64();
            else if (key == 4) accountId = r.ReadBytes(32).ToArray();
            else throw InvalidAccountResponse();
        }
        r.EnsureConsumed();
        if (state is not (0 or 1 or 2 or 3)) throw InvalidAccountResponse();
        return new LinkDropNewDevicePollResult(state, replyEnvelope, expiresAt, accountId);
    }

    public async Task<bool> CancelLinkDropAsync(byte[] boxId, byte[] authToken, bool includeSession, CancellationToken ct = default)
    {
        if (boxId.Length != 16 || authToken.Length != 32) return false;
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(boxId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(authToken)),
        ]);
        try
        {
            byte[] body = includeSession && !string.IsNullOrEmpty(activeSessionToken) && deviceProofKey is not null
                ? await SendAuthenticatedLinkDropPostAsync("/v1/link/drop/cancel", w.ToArray(), 64, ct).ConfigureAwait(false)
                : await SendAnonymousLinkDropPostAsync("/v1/link/drop/cancel", w.ToArray(), 64, ct).ConfigureAwait(false);
            var r = new CborCanonicalReader(body);
            if (r.ReadMapHeader(1) != 1 || r.ReadInt32() != 1) throw InvalidAccountResponse();
            bool ok = r.ReadBool();
            r.EnsureConsumed();
            return ok;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidDataException)
        {
            return false;
        }
    }
}
