using System.Security.Cryptography;

namespace Yinwyr.Core.Messaging;

public enum AttachmentPhase { Uploading, Verifying, Downloading }
public sealed record AttachmentProgress(AttachmentPhase Phase, int CompletedBytes, int TotalBytes);
public sealed record AttachmentDraft(Guid Id, AttachmentInfo Info, bool IsTextDraft, AttachmentAlbumItem? Album = null,
    bool IsPastedText = false)
{
    public const int MaxFiles = 6;
    public const int MaxFileBytes = 8 * 1024 * 1024;
    public const int MaxCaptionBytes = 512;
    public bool IsRegularFile => !IsTextDraft && Info.Kind is not (AttachmentKind.Voice or AttachmentKind.Sticker);
    // Voice notes, stickers and media drafts can wait in the pending queue like files;
    // text drafts and pasted text carry special presentation that a replay would lose.
    public bool CanQueueOffline => !IsTextDraft && !IsPastedText;
}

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
        IReadOnlyList<byte[]> chunks, CancellationToken ct, IProgress<AttachmentProgress>? progress = null)
    {
        if (chunks.Count != descriptor.Digests.Count) throw new InvalidDataException("Incomplete attachment.");
        await transport.ReserveAttachmentAsync(descriptor.Id, descriptor.Size, descriptor.Digests, ct).ConfigureAwait(false);
        int uploaded = 0;
        progress?.Report(new(AttachmentPhase.Uploading, 0, descriptor.Size));
        for (int i = 0; i < chunks.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            CheckDigest(chunks[i], descriptor.Digests[i]);
            await transport.PutAttachmentChunkAsync(descriptor.Id, i, chunks[i], ct).ConfigureAwait(false);
            uploaded += chunks[i].Length - AttachmentManifest.TagBytes;
            progress?.Report(new(AttachmentPhase.Uploading, uploaded, descriptor.Size));
        }
        await transport.CompleteAttachmentAsync(descriptor.Id, ct).ConfigureAwait(false);

        // A successful storage response is not evidence that the relay kept the bytes.
        int verified = 0;
        progress?.Report(new(AttachmentPhase.Verifying, 0, descriptor.Size));
        for (int i = 0; i < chunks.Count; i++)
        {
            byte[] received = await transport.ReadAttachmentChunkAsync(descriptor.Id, i, ct).ConfigureAwait(false);
            CheckDigest(received, descriptor.Digests[i]);
            if (!CryptographicOperations.FixedTimeEquals(received, chunks[i]))
                throw new CryptographicException("Uploaded attachment differs from the staged ciphertext.");
            verified += received.Length - AttachmentManifest.TagBytes;
            progress?.Report(new(AttachmentPhase.Verifying, verified, descriptor.Size));
        }
    }

    internal static async Task<IReadOnlyList<byte[]>> DownloadAsync(IEncryptedAttachmentTransport transport,
        AttachmentDescriptor descriptor, CancellationToken ct, IProgress<AttachmentProgress>? progress = null)
    {
        progress?.Report(new(AttachmentPhase.Downloading, 0, descriptor.Size));
        int downloaded = 0;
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
            downloaded += chunk.Length - AttachmentManifest.TagBytes;
            progress?.Report(new(AttachmentPhase.Downloading, downloaded, descriptor.Size));
        }
        return chunks;
    }

    private static void CheckDigest(byte[] chunk, byte[] expected)
    {
        if (!CryptographicOperations.FixedTimeEquals(SHA384.HashData(chunk), expected))
            throw new CryptographicException("Attachment chunk digest mismatch.");
    }
}
