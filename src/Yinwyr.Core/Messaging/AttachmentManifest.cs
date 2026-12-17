using System.Buffers.Binary;
using System.Security.Cryptography;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Messaging;

internal static class AttachmentManifest
{
    internal const int MaxBytes = 8 * 1024 * 1024;
    internal const int ChunkBytes = 256 * 1024;
    internal const int TagBytes = 16;
    internal const int MaxEncodedBytes = 4096;
    private const int Version = 1;

    internal static int ChunkCount(int size) => (size + ChunkBytes - 1) / ChunkBytes;

    internal static void WriteHeader(CborCanonicalWriter writer, ReadOnlySpan<byte> group, ReadOnlySpan<byte> id, int size)
    {
        writer.WriteArrayHeader(5);
        writer.WriteUInt(Version);
        writer.WriteBytes(group);
        writer.WriteBytes(id);
        writer.WriteInt(size);
        writer.WriteArrayHeader(ChunkCount(size));
    }

    internal static void WriteChunk(CborCanonicalWriter writer, ReadOnlySpan<byte> nonce, ReadOnlySpan<byte> digest,
        ReadOnlySpan<byte> key)
    {
        writer.WriteArrayHeader(3);
        writer.WriteBytes(nonce);
        writer.WriteBytes(digest);
        writer.WriteBytes(key);
    }

    // The manifest is plaintext from an authenticated MLS event. Only the chunks may go to object storage.
    internal static byte[] Open(ReadOnlySpan<byte> manifest, ReadOnlySpan<byte> expectedGroup,
        IReadOnlyList<byte[]> ciphertext, CancellationToken ct = default) =>
        Read(manifest, expectedGroup, ciphertext, ct)!;

    internal static void Validate(ReadOnlySpan<byte> manifest, ReadOnlySpan<byte> expectedGroup) =>
        Read(manifest, expectedGroup, null, default);

    // Only this descriptor crosses the storage boundary. It contains no keys or group ID.
    internal static AttachmentDescriptor Describe(ReadOnlySpan<byte> manifest, ReadOnlySpan<byte> expectedGroup)
    {
        Validate(manifest, expectedGroup);
        var reader = new CborCanonicalReader(manifest);
        reader.ReadArrayHeader(5);
        reader.ReadInt64();
        reader.ReadBytes(32);
        byte[] id = reader.ReadBytes(16).ToArray();
        int size = checked((int)reader.ReadInt64());
        int count = reader.ReadArrayHeader(MaxBytes / ChunkBytes);
        byte[][] digests = new byte[count][];
        for (int index = 0; index < count; index++)
        {
            reader.ReadArrayHeader(3);
            reader.ReadBytes(12);
            digests[index] = reader.ReadBytes(48).ToArray();
            reader.ReadBytes(32);
        }
        reader.EnsureConsumed();
        return new AttachmentDescriptor(id, size, digests);
    }

    private static byte[]? Read(ReadOnlySpan<byte> manifest, ReadOnlySpan<byte> expectedGroup,
        IReadOnlyList<byte[]>? ciphertext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (manifest.Length > MaxEncodedBytes || expectedGroup.Length != 32)
            throw new InvalidDataException("Invalid attachment manifest size or conversation.");
        var reader = new CborCanonicalReader(manifest);
        if (reader.ReadArrayHeader(5) != 5 || reader.ReadInt64() != Version ||
            !reader.ReadBytes(32).SequenceEqual(expectedGroup))
            throw new InvalidDataException("The attachment manifest belongs to a different conversation or version.");
        var id = reader.ReadBytes(16);
        long size = reader.ReadInt64();
        if (id.Length != 16 || size is <= AuthenticatedAppEvent.MaxBodyUtf8Bytes or > MaxBytes)
            throw new InvalidDataException("Invalid attachment identity or size.");
        int byteCount = (int)size;
        int count = reader.ReadArrayHeader(MaxBytes / ChunkBytes);
        if (count != ChunkCount(byteCount) || (ciphertext is not null && count != ciphertext.Count))
            throw new InvalidDataException("The attachment is missing chunks.");

        byte[]? plaintext = ciphertext is not null ? new byte[byteCount] : null;
        try
        {
            for (int index = 0, offset = 0; index < count; index++)
            {
                ct.ThrowIfCancellationRequested();
                if (reader.ReadArrayHeader(3) != 3)
                    throw new InvalidDataException("Invalid attachment chunk entry.");
                var nonce = reader.ReadBytes(12);
                var digest = reader.ReadBytes(48);
                var key = reader.ReadBytes(32);
                if (nonce.Length != 12 || digest.Length != 48 || key.Length != 32)
                    throw new InvalidDataException("Invalid attachment chunk size.");
                if (ciphertext is null) continue;
                int length = Math.Min(ChunkBytes, byteCount - offset);
                byte[] chunk = ciphertext[index];
                if (chunk.Length != length + TagBytes)
                    throw new InvalidDataException("Invalid attachment ciphertext size.");
                if (!CryptographicOperations.FixedTimeEquals(digest, SHA384.HashData(chunk)))
                    throw new CryptographicException("Attachment chunk digest mismatch.");

                using var aes = new AesGcm(key, TagBytes);
                aes.Decrypt(nonce, chunk.AsSpan(0, length), chunk.AsSpan(length), plaintext.AsSpan(offset, length),
                    ChunkAad(expectedGroup, id, byteCount, index, count));
                offset += length;
            }
            reader.EnsureConsumed();
            ct.ThrowIfCancellationRequested();
            return plaintext;
        }
        catch
        {
            if (plaintext is not null) CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }

    internal static byte[] ChunkAad(ReadOnlySpan<byte> group, ReadOnlySpan<byte> id, int totalBytes, int index, int count)
    {
        ReadOnlySpan<byte> domain = "yinwyr-attachment-chunk-v1"u8;
        byte[] aad = new byte[domain.Length + 32 + 16 + 12];
        domain.CopyTo(aad);
        group.CopyTo(aad.AsSpan(domain.Length));
        id.CopyTo(aad.AsSpan(domain.Length + 32));
        var fields = aad.AsSpan(domain.Length + 48);
        BinaryPrimitives.WriteInt32BigEndian(fields, totalBytes);
        BinaryPrimitives.WriteInt32BigEndian(fields[4..], index);
        BinaryPrimitives.WriteInt32BigEndian(fields[8..], count);
        return aad;
    }
}

internal sealed record AttachmentDescriptor(byte[] Id, int Size, IReadOnlyList<byte[]> Digests);
