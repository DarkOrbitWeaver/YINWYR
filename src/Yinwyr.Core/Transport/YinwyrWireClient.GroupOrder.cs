using System.Net;
using System.Security.Cryptography;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Transport;

// The service answered authority_unavailable for group ordering (the gate is
// off). Deliberately not an HttpRequestException: "ordering is not enabled"
// must never be swallowed as a generic network failure or read as offline.
// It concerns one chat, so a sync treats it like any other chat that can't go on.
public sealed class GroupOrderingDisabledException()
    : InvalidOperationException("Group ordering is not enabled on the service.")
{
}

public sealed partial class YinwyrWireClient
{
    internal const int MaxOrderChecks = 32;

    internal async Task<byte[]> CheckGroupOrdersAsync(IReadOnlyList<GroupOrderSlot> slots, CancellationToken ct)
    {
        if (slots.Count is < 1 or > MaxOrderChecks) throw new ArgumentOutOfRangeException(nameof(slots));
        RequireLinkedSession();
        using var writer = new CborCanonicalWriter();
        writer.WriteMapHeader(3);
        writer.WriteInt(1);
        writer.WriteBytes(slots.SelectMany(slot => slot.Id).ToArray());
        writer.WriteInt(2);
        byte[] capabilities = slots.SelectMany(slot => slot.Capability).ToArray();
        try { writer.WriteBytes(capabilities); }
        finally { CryptographicOperations.ZeroMemory(capabilities); }
        writer.WriteInt(3);
        writer.WriteBytes(slots.SelectMany(slot => slot.ParentDigest).ToArray());
        byte[] body = writer.ToArray();
        try
        {
            using var request = BuildCborPost("/v1/groups/check", body, includeSession: true);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            await ThrowIfAuthFailureAsync(response, ct).ConfigureAwait(false);
            byte[] reply = await ReadBoundedBytesAsync(response.Content, 4096, ct).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                if (ReadServiceErrorCode(reply) == "authority_unavailable") throw new GroupOrderingDisabledException();
                throw new ServiceBusyException("Group ordering unavailable.", response.StatusCode, ReadRetryAfterSeconds(response.Headers));
            }
            if (response.StatusCode != HttpStatusCode.OK)
                throw new HttpRequestException("Order check failed.", null, response.StatusCode);
            var reader = new CborCanonicalReader(reply);
            if (reader.ReadMapHeader(2) != 2 || reader.ReadInt32() != 1 ||
                !reader.ReadBytes(32).SequenceEqual(SHA256.HashData(body)) || reader.ReadInt32() != 2)
                throw new InvalidDataException("Order check does not match the request.");
            byte[] flags = reader.ReadBytes(MaxOrderChecks).ToArray();
            reader.EnsureConsumed();
            if (flags.Length != slots.Count || flags.Any(value => value > 1))
                throw new InvalidDataException("Invalid order flags.");
            return flags;
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }

    internal Task<OrderedCommit?> ReadGroupOrderAsync(GroupOrderSlot slot,CancellationToken ct) =>
        AccessGroupOrderAsync(slot,null,ct);

    internal async Task<OrderedCommit> SubmitGroupOrderAsync(GroupOrderSlot slot,OrderedCommit candidate,CancellationToken ct) =>
        await AccessGroupOrderAsync(slot,candidate,ct).ConfigureAwait(false)
        ?? throw new InvalidDataException("Ordering response missing.");

    private async Task<OrderedCommit?> AccessGroupOrderAsync(GroupOrderSlot slot,OrderedCommit? candidate,CancellationToken ct)
    {
        using var w=new CborCanonicalWriter();
        w.WriteMapHeader(candidate is null?3:6);
        w.WriteInt(1);w.WriteBytes(slot.Id);
        w.WriteInt(2);w.WriteBytes(slot.Capability);
        w.WriteInt(3);w.WriteBytes(slot.ParentDigest);
        if(candidate is not null)
        {
            w.WriteInt(4);w.WriteBytes(candidate.RequestId);
            w.WriteInt(5);w.WriteBytes(candidate.Digest);
            w.WriteInt(6);w.WriteBytes(candidate.Bytes);
        }
        byte[] body=w.ToArray();
        try
        {
            // The Worker refuses ordering without a session, so this route cannot use the relayed anonymous path.
            RequireLinkedSession();
            using var request=BuildCborPost(candidate is null?"/v1/groups/read":"/v1/groups/advance",body,includeSession:true);
            using var response=await http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
            await ThrowIfAuthFailureAsync(response,ct).ConfigureAwait(false);
            byte[] reply=await ReadBoundedBytesAsync(response.Content,MaxResponseBytes,ct).ConfigureAwait(false);
            if(candidate is null && response.StatusCode==HttpStatusCode.NotFound)return null;
            if(response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
            {
                if(ReadServiceErrorCode(reply)=="authority_unavailable")
                    throw new GroupOrderingDisabledException();
                throw new ServiceBusyException("Group ordering unavailable.",response.StatusCode,ReadRetryAfterSeconds(response.Headers));
            }
            if(response.StatusCode!=HttpStatusCode.OK)throw new HttpRequestException("Group ordering unavailable.",null,response.StatusCode);
            var r=new CborCanonicalReader(reply);
            if(r.ReadMapHeader(5)!=5||r.ReadInt32()!=1||!r.ReadBytes(32).SequenceEqual(slot.Id)||
                r.ReadInt32()!=2||!r.ReadBytes(48).SequenceEqual(slot.ParentDigest)||r.ReadInt32()!=3)
                throw new InvalidDataException("Ordering response does not bind this parent.");
            byte[] id=r.ReadBytes(16).ToArray();
            if(id.Length!=16||r.ReadInt32()!=4)throw new InvalidDataException("Invalid order request ID.");
            byte[] digest=r.ReadBytes(48).ToArray();
            if(digest.Length!=48||r.ReadInt32()!=5)throw new InvalidDataException("Invalid order digest.");
            byte[] payload=r.ReadBytes(OrderedCommit.MaxBytes).ToArray();
            r.EnsureConsumed();
            if(payload.Length==0||!CryptographicOperations.FixedTimeEquals(digest,SHA384.HashData(payload)))
                throw new CryptographicException("Ordering transition digest mismatch.");
            return new OrderedCommit(id,digest,payload);
        }
        finally{CryptographicOperations.ZeroMemory(body);}
    }
}
