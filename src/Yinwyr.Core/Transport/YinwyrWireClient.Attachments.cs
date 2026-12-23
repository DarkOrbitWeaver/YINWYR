using System.Net.Http;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Transport;

public sealed partial class YinwyrWireClient : IEncryptedAttachmentTransport
{
    public Task ReserveAttachmentAsync(byte[] id, int size, IReadOnlyList<byte[]> digests, CancellationToken ct)
    {
        using var writer = new CborCanonicalWriter(2048);
        writer.WriteMapHeader(3);
        writer.WriteUInt(1);
        writer.WriteBytes(id);
        writer.WriteUInt(2);
        writer.WriteInt(size);
        writer.WriteUInt(3);
        writer.WriteArrayHeader(digests.Count);
        foreach (byte[] digest in digests) writer.WriteBytes(digest);
        return AttachmentCommandAsync("reserve", writer.ToArray(), ct);
    }

    public Task PutAttachmentChunkAsync(byte[] id, int index, byte[] ciphertext, CancellationToken ct)
    {
        using var writer = new CborCanonicalWriter(ciphertext.Length + 64);
        writer.WriteMapHeader(3);
        writer.WriteUInt(1);
        writer.WriteBytes(id);
        writer.WriteUInt(2);
        writer.WriteInt(index);
        writer.WriteUInt(3);
        writer.WriteBytes(ciphertext);
        return AttachmentCommandAsync("put", writer.ToArray(), ct);
    }

    public Task CompleteAttachmentAsync(byte[] id, CancellationToken ct) =>
        AttachmentCommandAsync("complete", AttachmentRequest(id), ct);

    public Task CancelAttachmentAsync(byte[] id, CancellationToken ct) =>
        AttachmentCommandAsync("cancel", AttachmentRequest(id), ct);

    // Owner delete: removes a completed object this device uploaded. Local
    // copies stay readable; the service keeps a short tombstone.
    public Task DeleteAttachmentAsync(byte[] id, CancellationToken ct) =>
        AttachmentCommandAsync("delete", AttachmentRequest(id), ct);

    public Task<byte[]> ReadAttachmentChunkAsync(byte[] id, int index, CancellationToken ct) =>
        SendAttachmentRequestAsync("read", AttachmentRequest(id, index), AttachmentManifest.ChunkBytes + AttachmentManifest.TagBytes, ct);

    private static byte[] AttachmentRequest(byte[] id, int? index = null)
    {
        using var writer = new CborCanonicalWriter();
        writer.WriteMapHeader(index.HasValue ? 2 : 1);
        writer.WriteUInt(1);
        writer.WriteBytes(id);
        if (index.HasValue)
        {
            writer.WriteUInt(2);
            writer.WriteInt(index.Value);
        }
        return writer.ToArray();
    }

    private async Task AttachmentCommandAsync(string action, byte[] body, CancellationToken ct)
    {
        byte[] response = await SendAttachmentRequestAsync(action, body, 64, ct).ConfigureAwait(false);
        var reader = new CborCanonicalReader(response);
        if (reader.ReadMapHeader(1) != 1 || reader.ReadInt64() != 1 || reader.ReadInt64() != 1)
            throw new InvalidDataException("Invalid attachment response.");
        reader.EnsureConsumed();
    }

    private async Task<byte[]> SendAttachmentRequestAsync(string action, byte[] body, int maxResponse, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(activeSessionToken) || deviceProofKey is null)
            throw new InvalidOperationException("A linked device session is required.");
        using var request = BuildCborPost("/v1/attachments/" + action, body, includeSession: true);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        ThrowIfServiceBusy(response);
        await ThrowIfAuthFailureAsync(response, ct);
        response.EnsureSuccessStatusCode();
        return await ReadBoundedBytesAsync(response.Content, maxResponse, ct).ConfigureAwait(false);
    }
}
