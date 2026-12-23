using System.Security.Cryptography;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Transport;

public sealed partial class YinwyrWireClient
{
    internal async Task SubmitControlRecordAsync(byte[] accountId, byte[] predecessor, byte[] signedRecord, CancellationToken ct)
    {
        if (accountId.Length != 32 || predecessor.Length != 48 || signedRecord.Length is < 1 or > MaxControlBytes)
            throw new ArgumentException("Invalid control submission.");
        if (string.IsNullOrEmpty(activeSessionToken) || deviceProofKey is null)
            throw new InvalidOperationException("A linked service session is required.");
        using var writer = new CborCanonicalWriter();
        writer.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(accountId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(predecessor)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeBytes(signedRecord))
        ]);
        using var request = BuildCborPost("/v1/control", writer.ToArray(), includeSession: true);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ThrowIfServiceBusy(response);
        await ThrowIfAuthFailureAsync(response, ct);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentType?.MediaType != "application/cbor")
            throw new InvalidDataException("Unexpected control response.");
        byte[] body = await ReadBoundedBytesAsync(response.Content, 64, ct).ConfigureAwait(false);
        var reader = new CborCanonicalReader(body);
        if (reader.ReadMapHeader(1) != 1 || reader.ReadInt32() != 1 ||
            !reader.ReadBytes(48).SequenceEqual(SHA384.HashData(signedRecord)))
            throw new InvalidDataException("Control acknowledgement does not match the submitted record.");
        reader.EnsureConsumed();
    }
}
