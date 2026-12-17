using System.Security.Cryptography;

namespace Yinwyr.Core.Messaging;

public interface IEncryptedAttachmentTransport
{
    Task ReserveAttachmentAsync(byte[] id, int size, IReadOnlyList<byte[]> digests, CancellationToken ct);
    Task PutAttachmentChunkAsync(byte[] id, int index, byte[] ciphertext, CancellationToken ct);
    Task CompleteAttachmentAsync(byte[] id, CancellationToken ct);
    Task<byte[]> ReadAttachmentChunkAsync(byte[] id, int index, CancellationToken ct);
    Task CancelAttachmentAsync(byte[] id, CancellationToken ct);
}

internal static class AttachmentTransfer
{
    internal static async Task UploadAsync(IEncryptedAttachmentTransport transport, AttachmentDescriptor descriptor,
        IReadOnlyList<byte[]> chunks, CancellationToken ct)
    {
        if (chunks.Count != descriptor.Digests.Count) throw new InvalidDataException("Incomplete attachment.");
        await transport.ReserveAttachmentAsync(descriptor.Id, descriptor.Size, descriptor.Digests, ct).ConfigureAwait(false);
        for (int i = 0; i < chunks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            CheckDigest(chunks[i], descriptor.Digests[i]);
            await transport.PutAttachmentChunkAsync(descriptor.Id, i, chunks[i], ct).ConfigureAwait(false);
        }
        await transport.CompleteAttachmentAsync(descriptor.Id, ct).ConfigureAwait(false);

        // A successful storage response is not evidence that the relay kept the bytes.
        for (int i = 0; i < chunks.Count; i++)
        {
            byte[] received = await transport.ReadAttachmentChunkAsync(descriptor.Id, i, ct).ConfigureAwait(false);
            CheckDigest(received, descriptor.Digests[i]);
            if (!CryptographicOperations.FixedTimeEquals(received, chunks[i]))
                throw new CryptographicException("Uploaded attachment differs from the staged ciphertext.");
        }
    }

    internal static async Task<IReadOnlyList<byte[]>> DownloadAsync(IEncryptedAttachmentTransport transport,
        AttachmentDescriptor descriptor, CancellationToken ct)
    {
        var chunks = new byte[descriptor.Digests.Count][];
        for (int i = 0; i < chunks.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            byte[] chunk = await transport.ReadAttachmentChunkAsync(descriptor.Id, i, ct).ConfigureAwait(false);
            int expected = Math.Min(AttachmentManifest.ChunkBytes, descriptor.Size - i * AttachmentManifest.ChunkBytes)
                + AttachmentManifest.TagBytes;
            if (chunk.Length != expected) throw new InvalidDataException("Invalid attachment chunk size.");
            CheckDigest(chunk, descriptor.Digests[i]);
            chunks[i] = chunk;
        }
        return chunks;
    }

    private static void CheckDigest(byte[] chunk, byte[] expected)
    {
        if (!CryptographicOperations.FixedTimeEquals(SHA384.HashData(chunk), expected))
            throw new CryptographicException("Attachment chunk digest mismatch.");
    }
}
