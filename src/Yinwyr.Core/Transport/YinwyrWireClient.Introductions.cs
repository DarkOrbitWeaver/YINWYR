using System.Net;
using System.Security.Cryptography;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Transport;

public sealed record IntroductionListItem(byte[] Record, byte[] DeliveryId, byte[] Digest, long ExpiresAt, byte[] SenderId);

public sealed partial class YinwyrWireClient
{
    private void RequireLinkedSession()
    {
        if (string.IsNullOrEmpty(activeSessionToken) || deviceProofKey is null)
            throw new InvalidOperationException("A linked service session is required.");
    }

    internal async Task PutIntroductionAsync(byte[] recipientId, byte[] deliveryId, byte[] record, long expiresAtUnixSeconds, CancellationToken ct)
    {
        if (recipientId.Length != 32 || deliveryId.Length != 16 || record.Length == 0 || record.Length > 256 * 1024 ||
            expiresAtUnixSeconds <= 0)
            throw new ArgumentException("Invalid introduction.");
        RequireLinkedSession();
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(5);
        w.WriteInt(1); w.WriteBytes(recipientId);
        w.WriteInt(2); w.WriteBytes(deliveryId);
        w.WriteInt(3); w.WriteBytes(SHA384.HashData(record));
        w.WriteInt(4); w.WriteUInt(checked((ulong)expiresAtUnixSeconds));
        w.WriteInt(5); w.WriteBytes(record);
        using var req = BuildCborPost("/v1/introductions/put", w.ToArray(), includeSession: true);
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ThrowIfServiceBusy(response);
        await ThrowIfAuthFailureAsync(response, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/cbor")
            throw new InvalidDataException("Invalid introduction acknowledgement.");
        var reader = new CborCanonicalReader(await ReadBoundedBytesAsync(response.Content, 64, ct).ConfigureAwait(false));
        if (reader.ReadMapHeader(4) != 1 || reader.ReadInt32() != 1 || reader.ReadInt64() != 1)
            throw new InvalidDataException("Introduction acknowledgement mismatch.");
        reader.EnsureConsumed();
    }

    internal async Task<IReadOnlyList<IntroductionListItem>> ListIntroductionsAsync(CancellationToken ct)
    {
        RequireLinkedSession();
        using var req = BuildCborPost("/v1/introductions/list", Array.Empty<byte>(), includeSession: true);
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ThrowIfServiceBusy(response);
        await ThrowIfAuthFailureAsync(response, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/cbor")
            throw new InvalidDataException("Invalid introduction list.");
        var reader = new CborCanonicalReader(await ReadBoundedBytesAsync(response.Content, 4 * 1024 * 1024, ct).ConfigureAwait(false));
        int count = reader.ReadArrayHeader(64);
        var items = new List<IntroductionListItem>(count);
        for (int i = 0; i < count; i++)
        {
            if (reader.ReadMapHeader(8) != 5 ||
                reader.ReadInt32() != 1 || reader.PeekMajorType() != 2)
                throw new InvalidDataException("Malformed introduction entry.");
            byte[] record = reader.ReadBytes(256 * 1024).ToArray();
            if (reader.ReadInt32() != 2) throw new InvalidDataException("Malformed introduction entry.");
            byte[] deliveryId = reader.ReadBytes(16).ToArray();
            if (reader.ReadInt32() != 3) throw new InvalidDataException("Malformed introduction entry.");
            byte[] digest = reader.ReadBytes(48).ToArray();
            if (reader.ReadInt32() != 4) throw new InvalidDataException("Malformed introduction entry.");
            ulong expiresAt = reader.ReadUInt64();
            if (reader.ReadInt32() != 5) throw new InvalidDataException("Malformed introduction entry.");
            byte[] senderId = reader.ReadBytes(32).ToArray();
            if (deliveryId.Length != 16 || digest.Length != 48 || senderId.Length != 32 || expiresAt > 253402300799UL)
                throw new InvalidDataException("Malformed introduction entry.");
            items.Add(new IntroductionListItem(record, deliveryId, digest, checked((long)expiresAt), senderId));
        }
        reader.EnsureConsumed();
        return items;
    }

    internal async Task AckIntroductionsAsync(IReadOnlyList<byte[]> deliveryIds, CancellationToken ct)
    {
        if (deliveryIds.Count == 0 || deliveryIds.Count > 64 || deliveryIds.Any(id => id.Length != 16))
            throw new ArgumentException("Invalid introduction acknowledgement list.");
        RequireLinkedSession();
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(1);
        w.WriteInt(1);
        w.WriteArrayHeader(deliveryIds.Count);
        foreach (byte[] id in deliveryIds) w.WriteBytes(id);
        using var req = BuildCborPost("/v1/introductions/ack", w.ToArray(), includeSession: true);
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ThrowIfServiceBusy(response);
        await ThrowIfAuthFailureAsync(response, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/cbor")
            throw new InvalidDataException("Invalid introduction acknowledgement.");
        var reader = new CborCanonicalReader(await ReadBoundedBytesAsync(response.Content, 64, ct).ConfigureAwait(false));
        if (reader.ReadMapHeader(4) != 1 || reader.ReadInt32() != 1 || reader.ReadInt64() < 0)
            throw new InvalidDataException("Introduction acknowledgement mismatch.");
        reader.EnsureConsumed();
    }

    internal async Task UploadKeyPackagesAsync(IReadOnlyList<(byte[] Reference, byte[] PackageBytes, long ExpiresAtUnixSeconds)> items, CancellationToken ct)
    {
        if (items.Count == 0 || items.Count > 16 ||
            items.Any(i => i.Reference.Length < 32 || i.PackageBytes.Length == 0 || i.PackageBytes.Length > 65_536 || i.ExpiresAtUnixSeconds <= 0))
            throw new ArgumentException("Invalid KeyPackage upload.");
        RequireLinkedSession();
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(1);
        w.WriteInt(1);
        w.WriteArrayHeader(items.Count);
        foreach (var item in items)
        {
            w.WriteMapHeader(3);
            w.WriteInt(1); w.WriteBytes(item.Reference);
            w.WriteInt(2); w.WriteBytes(item.PackageBytes);
            w.WriteInt(3); w.WriteUInt(checked((ulong)item.ExpiresAtUnixSeconds));
        }
        using var req = BuildCborPost("/v1/packages/upload", w.ToArray(), includeSession: true);
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ThrowIfServiceBusy(response);
        await ThrowIfAuthFailureAsync(response, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/cbor")
            throw new InvalidDataException("Invalid KeyPackage upload acknowledgement.");
        var reader = new CborCanonicalReader(await ReadBoundedBytesAsync(response.Content, 64, ct).ConfigureAwait(false));
        if (reader.ReadMapHeader(4) != 1 || reader.ReadInt32() != 1 || reader.ReadInt64() != items.Count)
            throw new InvalidDataException("KeyPackage upload acknowledgement mismatch.");
        reader.EnsureConsumed();
    }

    internal async Task<(byte[] Code, long ExpiresAtUnixSeconds)> CreateInviteAsync(int days, int maxUses, CancellationToken ct)
    {
        if (days < 1 || days > 7 || maxUses < 1 || maxUses > 1000)
            throw new ArgumentException("Invalid invite parameters.");
        RequireLinkedSession();
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(2);
        w.WriteInt(1); w.WriteInt(days);
        w.WriteInt(2); w.WriteInt(maxUses);
        using var req = BuildCborPost("/v1/invites/create", w.ToArray(), includeSession: true);
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ThrowIfServiceBusy(response);
        await ThrowIfAuthFailureAsync(response, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/cbor")
            throw new InvalidDataException("Invalid invite response.");
        var reader = new CborCanonicalReader(await ReadBoundedBytesAsync(response.Content, 256, ct).ConfigureAwait(false));
        if (reader.ReadMapHeader(4) != 2 || reader.ReadInt32() != 1 || reader.PeekMajorType() != 2)
            throw new InvalidDataException("Malformed invite response.");
        byte[] code = reader.ReadBytes(16).ToArray();
        if (reader.ReadInt32() != 2)
            throw new InvalidDataException("Malformed invite response.");
        ulong expiresAt = reader.ReadUInt64();
        reader.EnsureConsumed();
        if (code.Length != 16 || expiresAt > 253402300799UL)
            throw new InvalidDataException("Malformed invite response.");
        return (code, checked((long)expiresAt));
    }

    internal async Task RevokeInviteAsync(byte[] code, CancellationToken ct)
    {
        if (code.Length != 16)
            throw new ArgumentException("Invalid invite code.");
        RequireLinkedSession();
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(1);
        w.WriteInt(1); w.WriteBytes(code);
        using var req = BuildCborPost("/v1/invites/revoke", w.ToArray(), includeSession: true);
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ThrowIfServiceBusy(response);
        await ThrowIfAuthFailureAsync(response, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/cbor")
            throw new InvalidDataException("Invalid invite response.");
        var reader = new CborCanonicalReader(await ReadBoundedBytesAsync(response.Content, 64, ct).ConfigureAwait(false));
        if (reader.ReadMapHeader(4) != 1 || reader.ReadInt32() != 1 || reader.ReadInt64() != 1)
            throw new InvalidDataException("Invite acknowledgement mismatch.");
        reader.EnsureConsumed();
    }

    // Anonymous like a handle lookup: the service charges the directory row
    // (and the account row too when a linked session is presented by the
    // transport) and answers any failure exactly like an unknown account.
    internal async Task<byte[]?> ResolveInviteAsync(byte[] code, CancellationToken ct)
    {
        if (code.Length != 16)
            throw new ArgumentException("Invalid invite code.");
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(1);
        w.WriteInt(1); w.WriteBytes(code);
        var (status, body, retryAfter) = await SendAnonymousCborPostAsync("/v1/invites/resolve", w.ToArray(), ct).ConfigureAwait(false);
        if (status == HttpStatusCode.NotFound)
            return null;
        if (status is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            throw new ServiceBusyException($"Invite resolve failed ({(int)status}).", status, retryAfter);
        if (status != HttpStatusCode.OK)
            throw new HttpRequestException($"Invite resolve failed ({(int)status}).", null, status);
        var reader = new CborCanonicalReader(body);
        if (reader.ReadMapHeader(4) != 1 || reader.ReadInt32() != 1 || reader.PeekMajorType() != 2)
            throw new InvalidDataException("Malformed invite response.");
        byte[] accountId = reader.ReadBytes(32).ToArray();
        reader.EnsureConsumed();
        if (accountId.Length != 32)
            throw new InvalidDataException("Malformed invite response.");
        return accountId;
    }

    internal async Task<byte[]> ClaimKeyPackageAsync(byte[] targetDeviceId, byte[] requestId, CancellationToken ct)
    {
        if (targetDeviceId.Length != 16 || requestId.Length < 16 || requestId.Length > 64)
            throw new ArgumentException("Invalid KeyPackage claim.");
        RequireLinkedSession();
        using var w = new CborCanonicalWriter();
        w.WriteMapHeader(2);
        w.WriteInt(1); w.WriteBytes(targetDeviceId);
        w.WriteInt(2); w.WriteBytes(requestId);
        using var req = BuildCborPost("/v1/packages/claim", w.ToArray(), includeSession: true);
        using var response = await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ThrowIfServiceBusy(response);
        await ThrowIfAuthFailureAsync(response, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/cbor")
            throw new InvalidDataException("Invalid KeyPackage claim response.");
        var reader = new CborCanonicalReader(await ReadBoundedBytesAsync(response.Content, 131_072, ct).ConfigureAwait(false));
        if (reader.ReadMapHeader(4) != 1 || reader.ReadInt32() != 1 || reader.PeekMajorType() != 2)
            throw new InvalidDataException("Malformed KeyPackage claim response.");
        byte[] package = reader.ReadBytes(65_536).ToArray();
        reader.EnsureConsumed();
        return package;
    }
}
