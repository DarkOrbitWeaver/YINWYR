using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Messaging;

public enum AttachmentKind
{
    File = 0,
    Image = 1,
    Video = 2,
    Audio = 3,
    Voice = 4,
    Text = 5,
    Sticker = 6
}

public sealed record AttachmentInfo(string Name, AttachmentKind Kind, int Size, string? Caption = null);
public readonly record struct AttachmentAlbumItem(Guid Id, int Index, int Count)
{
    internal void Validate()
    {
        if (Id == Guid.Empty || Count is < 2 or > AttachmentDraft.MaxFiles || Index < 0 || Index >= Count)
            throw new InvalidDataException("Invalid attachment album position.");
    }
}

internal static class AttachmentManifest
{
    internal const int MaxBytes = AttachmentDraft.MaxFileBytes;
    internal const int ChunkBytes = 256 * 1024;
    internal const int TagBytes = 16;
    internal const int MaxEncodedBytes = 4096;
    private const int Version = 1;
    internal const int MaxCaptionBytes = AttachmentDraft.MaxCaptionBytes;

    internal static int ChunkCount(int size) => (size + ChunkBytes - 1) / ChunkBytes;

    internal static void WriteHeader(CborCanonicalWriter writer, ReadOnlySpan<byte> group, ReadOnlySpan<byte> id,
        int size, AttachmentInfo? info = null, AttachmentAlbumItem? album = null)
    {
        if (album is { } member) ValidateAlbum(info?.Kind, member);
        bool caption = info?.Caption is not null;
        writer.WriteArrayHeader((album.HasValue ? 8 : info is null ? 5 : 7) + (caption ? 1 : 0));
        writer.WriteUInt(album.HasValue ? caption ? 6UL : 4UL : caption ? 5UL : info is null ? (ulong)Version : info.Kind == AttachmentKind.Sticker ? 3UL : 2UL);
        writer.WriteBytes(group);
        writer.WriteBytes(id);
        writer.WriteInt(size);
        if (info is not null)
        {
            if (info.Size != size) throw new InvalidDataException("Invalid attachment size.");
            ValidateInfo(info);
            writer.WriteInt((int)info.Kind);
            writer.WriteText(info.Name);
            if (info.Caption is not null) writer.WriteText(info.Caption);
        }
        if (album is { } item)
        {
            writer.WriteArrayHeader(3);
            writer.WriteBytes(item.Id.ToByteArray());
            writer.WriteInt(item.Index);
            writer.WriteInt(item.Count);
        }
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

    // Only the object ID, size and digests are sent to object storage.
    internal static AttachmentDescriptor Describe(ReadOnlySpan<byte> manifest, ReadOnlySpan<byte> expectedGroup)
    {
        Validate(manifest, expectedGroup);
        var reader = new CborCanonicalReader(manifest);
        var (id, size, info, album) = ReadHeader(ref reader, expectedGroup);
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
        return new AttachmentDescriptor(id, size, digests, info, album);
    }

    private static byte[]? Read(ReadOnlySpan<byte> manifest, ReadOnlySpan<byte> expectedGroup,
        IReadOnlyList<byte[]>? ciphertext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (manifest.Length > MaxEncodedBytes || expectedGroup.Length != 32)
            throw new InvalidDataException("Invalid attachment manifest size or conversation.");
        var reader = new CborCanonicalReader(manifest);
        var (id, byteCount, _, _) = ReadHeader(ref reader, expectedGroup);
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

    private static (byte[] Id, int Size, AttachmentInfo Info, AttachmentAlbumItem? Album) ReadHeader(ref CborCanonicalReader reader,
        ReadOnlySpan<byte> expectedGroup)
    {
        int fields = reader.ReadArrayHeader(9);
        long version = reader.ReadInt64();
        if (!((fields == 5 && version == Version) || (fields == 7 && version is 2 or 3) ||
              (fields == 8 && version is 4 or 5) || (fields == 9 && version == 6)) ||
            !reader.ReadBytes(32).SequenceEqual(expectedGroup))
            throw new InvalidDataException("Invalid attachment conversation or version.");
        byte[] id = reader.ReadBytes(16).ToArray();
        long size = reader.ReadInt64();
        if (id.Length != 16 || size < 1 || size > MaxBytes ||
            version == Version && size <= AuthenticatedAppEvent.MaxBodyUtf8Bytes)
            throw new InvalidDataException("Invalid attachment identity or size.");
        AttachmentInfo info;
        if (version == Version) info = new AttachmentInfo("Message.txt", AttachmentKind.Text, (int)size);
        else
        {
            var kind = (AttachmentKind)reader.ReadInt32();
            if (version == 2 && kind > AttachmentKind.Text || version == 3 && kind != AttachmentKind.Sticker)
                throw new InvalidDataException("Invalid attachment kind for this version.");
            var name = reader.ReadText(255);
            string? caption = version >= 5 ? reader.ReadText(MaxCaptionBytes) : null;
            info = new AttachmentInfo(name, kind, (int)size, caption);
        }
        ValidateInfo(info);
        AttachmentAlbumItem? album = null;
        if (version is 4 or 6)
        {
            if (reader.ReadArrayHeader(3) != 3) throw new InvalidDataException("Invalid attachment album.");
            var albumId = reader.ReadBytes(16);
            if (albumId.Length != 16) throw new InvalidDataException("Invalid album identity.");
            var member = new AttachmentAlbumItem(new Guid(albumId), reader.ReadInt32(), reader.ReadInt32());
            ValidateAlbum(info.Kind, member);
            album = member;
        }
        return (id, (int)size, info, album);
    }

    private static void ValidateAlbum(AttachmentKind? kind, AttachmentAlbumItem album)
    {
        album.Validate();
        if (kind is not (AttachmentKind.Image or AttachmentKind.Video))
            throw new InvalidDataException("Only photos and videos can belong to an album.");
    }

    // Emoji and several scripts are written with the two joiners. The other
    // invisible characters can reorder or hide text.
    private static bool IsHiddenFormat(char c) =>
        c is not ('\u200C' or '\u200D') && char.GetUnicodeCategory(c) == UnicodeCategory.Format;

    internal static string? NormalizeCaption(string? caption)
    {
        if (caption is null) return null;
        string shown = new([.. caption.ReplaceLineEndings(" ").Where(c => !IsHiddenFormat(c)).Select(c => char.IsControl(c) ? ' ' : c)]);
        return string.IsNullOrWhiteSpace(shown) ? null : shown.Trim();
    }

    internal static void ValidateInfo(AttachmentInfo info)
    {
        if (!Enum.IsDefined(info.Kind) || info.Size is < 1 or > MaxBytes ||
            info.Kind == AttachmentKind.Sticker && info.Size > LocalSticker.MaxBytes || string.IsNullOrWhiteSpace(info.Name) ||
            info.Name.Length > 255 || System.Text.Encoding.UTF8.GetByteCount(info.Name) > 255 ||
            info.Name is "." or ".." || info.Name.EndsWith(' ') || info.Name.EndsWith('.') ||
            info.Caption is not null && (info.Kind is AttachmentKind.Voice or AttachmentKind.Text or AttachmentKind.Sticker ||
                string.IsNullOrWhiteSpace(info.Caption) || System.Text.Encoding.UTF8.GetByteCount(info.Caption) > MaxCaptionBytes ||
                info.Caption.Any(c => char.IsControl(c) || IsHiddenFormat(c))) ||
            info.Name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format ||
                "<>:\"/\\|?*".Contains(c)))
            throw new InvalidDataException("Invalid attachment name or type.");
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

internal sealed record AttachmentDescriptor(byte[] Id, int Size, IReadOnlyList<byte[]> Digests, AttachmentInfo Info,
    AttachmentAlbumItem? Album = null);
