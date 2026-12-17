using System.Buffers.Binary;

namespace Yinwyr.Core.Messaging;

public sealed record LocalSticker(Guid Id, string Name, bool Favorite, long LastUsed)
{
    public const int MaxDimension = 320;
    public const int MaxBytes = 512 * 1024;
    public const int MaxCount = 64;
    public const int MaxLibraryBytes = 8 * 1024 * 1024;
    private static readonly uint[] CrcTable = BuildCrcTable();

    public static void ValidateName(string name)
    {
        if (name.Length is < 1 or > 48 || name != name.Trim() ||
            name.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw new InvalidDataException("Use a sticker name of up to 48 characters.");
        try { _ = new System.Text.UTF8Encoding(false, true).GetByteCount(name); }
        catch (System.Text.EncoderFallbackException ex) { throw new InvalidDataException("Invalid sticker name.", ex); }
    }

    // Only the metadata-free PNG produced by the local image encoder is stored as a sticker.
    public static void ValidatePng(ReadOnlySpan<byte> png)
    {
        if (png.Length is < 45 or > MaxBytes || !png[..8].SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new InvalidDataException("Invalid sticker image.");
        int offset = 8;
        bool header = false, data = false;
        while (offset <= png.Length - 12)
        {
            uint length = BinaryPrimitives.ReadUInt32BigEndian(png[offset..]);
            if (length > png.Length - offset - 12) throw new InvalidDataException("Invalid sticker image.");
            var type = png.Slice(offset + 4, 4);
            var content = png.Slice(offset + 8, (int)length);
            uint crc = BinaryPrimitives.ReadUInt32BigEndian(png[(offset + 8 + (int)length)..]);
            if (Crc32(png.Slice(offset + 4, 4 + (int)length)) != crc) throw new InvalidDataException("Invalid sticker image.");
            offset += 12 + (int)length;
            if (!header)
            {
                if (!type.SequenceEqual("IHDR"u8) || content.Length != 13 ||
                    BinaryPrimitives.ReadUInt32BigEndian(content) is < 1 or > MaxDimension ||
                    BinaryPrimitives.ReadUInt32BigEndian(content[4..]) is < 1 or > MaxDimension ||
                    content[8] != 8 || content[9] is not (2 or 6) || content[10] != 0 || content[11] != 0 || content[12] != 0)
                    throw new InvalidDataException("Invalid sticker image.");
                header = true;
            }
            else if (type.SequenceEqual("IDAT"u8) && length > 0) data = true;
            else if (type.SequenceEqual("IEND"u8) && length == 0 && data && offset == png.Length) return;
            else throw new InvalidDataException("Invalid sticker image.");
        }
        throw new InvalidDataException("Invalid sticker image.");
    }

    private static uint Crc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = uint.MaxValue;
        foreach (byte value in bytes) crc = (crc >> 8) ^ CrcTable[(crc ^ value) & 255];
        return ~crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xedb88320u);
            table[i] = crc;
        }
        return table;
    }
}
