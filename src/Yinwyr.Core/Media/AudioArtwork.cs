using System.Buffers.Binary;

namespace Yinwyr.Core.Media;

// Reads embedded cover art from untrusted MP4/M4A metadata without loading the whole container tree twice.
public static class AudioArtwork
{
    public const int MaxArtworkBytes = 4 * 1024 * 1024;
    private const int MaxDepth = 6;

    public static byte[]? TryExtract(ReadOnlySpan<byte> file)
    {
        if (file.Length < 12) return null;
        return ExtractBoxes(file, 0);
    }

    private static byte[]? ExtractBoxes(ReadOnlySpan<byte> data, int depth)
    {
        if (depth > MaxDepth) return null;
        int offset = 0;
        while (offset + 8 <= data.Length)
        {
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            int header = 8;
            long size;
            if (size32 == 1)
            {
                if (offset + 16 > data.Length) return null;
                ulong extended = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(offset + 8, 8));
                if (extended > int.MaxValue) return null;
                size = (long)extended;
                header = 16;
            }
            else if (size32 == 0) size = data.Length - offset;
            else size = size32;
            if (size < header || size > data.Length - offset) return null;

            var type = data.Slice(offset + 4, 4);
            var payload = data.Slice(offset + header, (int)size - header);
            if (type.SequenceEqual("covr"u8))
            {
                var cover = ReadCover(payload);
                if (cover is not null) return cover;
            }
            if (depth < MaxDepth)
            {
                if (type.SequenceEqual("meta"u8) && payload.Length >= 4)
                {
                    var nested = ExtractBoxes(payload[4..], depth + 1);
                    if (nested is not null) return nested;
                }
                else if (IsContainer(type))
                {
                    var nested = ExtractBoxes(payload, depth + 1);
                    if (nested is not null) return nested;
                }
            }
            offset += (int)size;
        }
        return null;
    }

    private static byte[]? ReadCover(ReadOnlySpan<byte> data)
    {
        int offset = 0;
        while (offset + 8 <= data.Length)
        {
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(offset, 4));
            if (size32 < 16 || size32 > data.Length - offset) return null;
            var type = data.Slice(offset + 4, 4);
            if (type.SequenceEqual("data"u8))
            {
                var item = data.Slice(offset + 8, (int)size32 - 8);
                if (item.Length > 8)
                {
                    var image = item[8..];
                    if (image.Length <= MaxArtworkBytes && IsSupportedImage(image))
                        return image.ToArray();
                }
            }
            offset += (int)size32;
        }
        return null;
    }

    private static bool IsContainer(ReadOnlySpan<byte> type) =>
        type.SequenceEqual("moov"u8) || type.SequenceEqual("udta"u8) || type.SequenceEqual("ilst"u8) ||
        type.SequenceEqual("trak"u8) || type.SequenceEqual("mdia"u8) || type.SequenceEqual("minf"u8) ||
        type.SequenceEqual("stbl"u8);

    private static bool IsSupportedImage(ReadOnlySpan<byte> image) =>
        image.Length >= 12 &&
        (image[..3].SequenceEqual(new byte[] { 0xFF, 0xD8, 0xFF }) ||
         image[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }) ||
         image[..4].SequenceEqual("RIFF"u8) && image.Slice(8, 4).SequenceEqual("WEBP"u8));
}
