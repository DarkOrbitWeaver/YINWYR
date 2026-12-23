using System.Security.Cryptography;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Transport;

public sealed partial class YinwyrWireClient
{
    internal async Task UpdateMailboxCapabilityAsync(byte[] id,ulong generation,byte[] hash,bool active,CancellationToken ct,byte[]? sourceDevice=null)
    {
        if(id.Length!=16 || generation==0 || generation>long.MaxValue || hash.Length!=32 || (sourceDevice is not null && sourceDevice.Length!=16))
            throw new ArgumentException("Invalid mailbox capability.");
        if(string.IsNullOrEmpty(activeSessionToken) || deviceProofKey is null)
            throw new InvalidOperationException("A linked service session is required.");
        using var w=new CborCanonicalWriter();
        w.WriteMapHeader(sourceDevice is null?4:5);
        w.WriteInt(1);w.WriteBytes(id);
        w.WriteInt(2);w.WriteUInt(generation);
        w.WriteInt(3);w.WriteBytes(hash);
        w.WriteInt(4);w.WriteBool(active);
        if(sourceDevice is not null){w.WriteInt(5);w.WriteBytes(sourceDevice);}
        using var req=BuildCborPost("/v1/inbox/capability",w.ToArray(),includeSession:true);
        using var response=await http.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
        ThrowIfServiceBusy(response);
        await ThrowIfAuthFailureAsync(response, ct);
        response.EnsureSuccessStatusCode();
        if(response.Content.Headers.ContentType?.MediaType!="application/cbor")
            throw new InvalidDataException("Invalid capability acknowledgement.");
        var reader=new CborCanonicalReader(await ReadBoundedBytesAsync(response.Content,128,ct).ConfigureAwait(false));
        if(reader.ReadMapHeader(5)!=(sourceDevice is null?4:5) || reader.ReadInt32()!=1 || !reader.ReadBytes(16).SequenceEqual(id) ||
            reader.ReadInt32()!=2 || reader.ReadUInt64()!=generation || reader.ReadInt32()!=3 ||
            !CryptographicOperations.FixedTimeEquals(reader.ReadBytes(32),hash) ||
            reader.ReadInt32()!=4 || reader.ReadBool()!=active)
            throw new InvalidDataException("Capability acknowledgement mismatch.");
        if(sourceDevice is not null && (reader.ReadInt32()!=5 || !reader.ReadBytes(16).SequenceEqual(sourceDevice)))
            throw new InvalidDataException("Capability source acknowledgement mismatch.");
        reader.EnsureConsumed();
    }
}
