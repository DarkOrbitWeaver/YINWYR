using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Yinwyr.Core.Media;

public static class AttachmentMetadataCleaner
{
    public const string CleanedPhotoPolicy =
        "Common EXIF/GPS, IPTC and XMP metadata is removed locally before staging. Drafts staged while cleaning was off are unchanged; other embedded data may remain.";
    public const string UnsupportedMediaPolicy =
        "This file format is not cleaned. Its metadata may reveal location or device details.";

    private const int MaxContainerChunks = 4096;
    private static readonly uint[] PngCrcTable = CreatePngCrcTable();

    public static bool Supports(string fileName) =>
        Path.GetExtension(fileName).ToLowerInvariant() is ".jpg" or ".jpeg" or ".png" or ".webp";

    public static byte[] Clean(string fileName, ReadOnlySpan<byte> encoded, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        if (!Supports(fileName))
            throw new InvalidDataException("This photo format cannot be cleaned.");
        AttachmentMediaBudget.ValidateImage(encoded, fileName, ct);
        byte[] cleaned = Path.GetExtension(fileName).ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => CleanJpeg(encoded, ct),
            ".png" => CleanPng(encoded, ct),
            ".webp" => CleanWebP(encoded, ct),
            _ => throw new InvalidDataException("This photo format cannot be cleaned.")
        };
        if (cleaned.Length > encoded.Length)
        {
            CryptographicOperations.ZeroMemory(cleaned);
            throw new InvalidDataException("The cleaned photo exceeded its source size.");
        }
        return cleaned;
    }

    private static void ZeroStream(MemoryStream stream)
    {
        if (stream.TryGetBuffer(out var buffer) && buffer.Count > 0)
            CryptographicOperations.ZeroMemory(buffer.AsSpan(0, checked((int)stream.Length)));
    }

    private static byte[] FinishOutput(MemoryStream output, int inputLength)
    {
        if (output.Length > inputLength)
            throw new InvalidDataException("The cleaned image exceeded its source size.");
        return output.ToArray();
    }

    private static byte[] CleanJpeg(ReadOnlySpan<byte> input, CancellationToken ct)
    {
        using var output = new MemoryStream(input.Length);
        try
        {
            output.Write(input[..2]);
            int offset = 2, segmentCount = 0;
            bool inScan = false, sawFrame = false, sawScan = false;

            while (offset < input.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (++segmentCount > MaxContainerChunks)
                    throw new InvalidDataException("The JPEG has too many segments.");
                if (inScan)
                {
                    int markerStart = FindJpegMarker(input, offset, ct);
                    output.Write(input[offset..markerStart]);
                    offset = markerStart;
                    inScan = false;
                }

                int segmentStart = offset;
                if (input[offset++] != 0xFF)
                    throw new InvalidDataException("The JPEG marker stream is malformed.");
                while (offset < input.Length && input[offset] == 0xFF) offset++;
                if (offset >= input.Length)
                    throw new InvalidDataException("The JPEG marker stream is truncated.");

                byte marker = input[offset++];
                if (marker == 0xD9)
                {
                    if (!sawScan || offset != input.Length)
                        throw new InvalidDataException("The JPEG end marker is malformed.");
                    output.Write(input[segmentStart..offset]);
                    return FinishOutput(output, input.Length);
                }
                if (marker == 0x01)
                {
                    output.Write(input[segmentStart..offset]);
                    continue;
                }
                if (marker is 0x00 or 0xD8 or (>= 0xD0 and <= 0xD7) || offset + 2 > input.Length)
                    throw new InvalidDataException("The JPEG marker stream is malformed.");

                int segmentLength = BinaryPrimitives.ReadUInt16BigEndian(input.Slice(offset, 2));
                if (segmentLength < 2 || segmentLength > input.Length - offset)
                    throw new InvalidDataException("The JPEG segment is truncated.");
                int segmentEnd = offset + segmentLength;
                ReadOnlySpan<byte> payload = input.Slice(offset + 2, segmentLength - 2);
                if (IsJpegFrameMarker(marker)) sawFrame = true;
                bool strip = IsJpegMetadataSegment(marker, payload);
                if (!strip) output.Write(input[segmentStart..segmentEnd]);
                if (marker == 0xDA)
                {
                    if (!sawFrame) throw new InvalidDataException("The JPEG scan has no image frame.");
                    sawScan = true;
                    inScan = true;
                }
                offset = segmentEnd;
            }
            throw new InvalidDataException("The JPEG is missing its end marker.");
        }
        finally
        {
            ZeroStream(output);
        }
    }

    private static bool IsJpegMetadataSegment(byte marker, ReadOnlySpan<byte> payload)
    {
        if (marker is 0xFE or 0xE1 or (>= 0xE3 and <= 0xED) or 0xEF) return true;
        if (marker == 0xE2) return !payload.StartsWith("ICC_PROFILE\0"u8);
        if (marker == 0xE0)
        {
            if (payload.StartsWith("JFXX\0"u8)) return true;
            if (payload.StartsWith("JFIF\0"u8) && payload.Length >= 14 && (payload[12] != 0 || payload[13] != 0))
                return true;
        }
        return false;
    }

    private static int FindJpegMarker(ReadOnlySpan<byte> input, int offset, CancellationToken ct)
    {
        for (int i = offset; i < input.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (input[i] != 0xFF) continue;
            int codeIndex = i + 1;
            while (codeIndex < input.Length && input[codeIndex] == 0xFF) codeIndex++;
            if (codeIndex >= input.Length)
                throw new InvalidDataException("The JPEG scan is truncated.");
            byte code = input[codeIndex];
            if (code == 0x00 || code is >= 0xD0 and <= 0xD7)
            {
                i = codeIndex;
                continue;
            }
            return i;
        }
        throw new InvalidDataException("The JPEG scan is missing its next marker.");
    }

    private static bool IsJpegFrameMarker(byte marker) =>
        marker is (>= 0xC0 and <= 0xC3) or (>= 0xC5 and <= 0xC7) or (>= 0xC9 and <= 0xCB) or (>= 0xCD and <= 0xCF);

    private static byte[] CleanPng(ReadOnlySpan<byte> input, CancellationToken ct)
    {
        using var output = new MemoryStream(input.Length);
        try
        {
            output.Write(input[..8]);
            int offset = 8, chunkCount = 0;
            bool sawHeader = false, sawData = false, dataEnded = false;

            while (offset < input.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (++chunkCount > MaxContainerChunks || input.Length - offset < 12)
                    throw new InvalidDataException("The PNG chunk stream is malformed.");

                uint rawLength = BinaryPrimitives.ReadUInt32BigEndian(input.Slice(offset, 4));
                if (rawLength > int.MaxValue || rawLength > input.Length - offset - 12)
                    throw new InvalidDataException("The PNG chunk is truncated.");
                int length = (int)rawLength;
                ReadOnlySpan<byte> type = input.Slice(offset + 4, 4);
                ValidatePngChunkType(type);
                ReadOnlySpan<byte> payload = input.Slice(offset + 8, length);
                uint expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(input.Slice(offset + 8 + length, 4));
                if (PngCrc(type, payload, ct) != expectedCrc)
                    throw new InvalidDataException("The PNG chunk checksum is invalid.");

                string chunk = System.Text.Encoding.ASCII.GetString(type);
                if (!sawHeader)
                {
                    if (chunk != "IHDR" || length != 13)
                        throw new InvalidDataException("The PNG header is malformed.");
                    sawHeader = true;
                }
                else if (chunk == "IHDR")
                {
                    throw new InvalidDataException("The PNG has more than one header.");
                }
                if (chunk == "IDAT")
                {
                    if (dataEnded) throw new InvalidDataException("The PNG image data is not contiguous.");
                    sawData = true;
                }
                else if (sawData && chunk != "IEND")
                {
                    dataEnded = true;
                }

                int chunkEnd = offset + 12 + length;
                bool end = chunk == "IEND";
                if (end && (length != 0 || !sawData || chunkEnd != input.Length))
                    throw new InvalidDataException("The PNG end chunk is malformed.");
                if (IsPngMetadataChunk(chunk))
                {
                    offset = chunkEnd;
                    if (end) break;
                    continue;
                }
                if (IsUnknownCriticalPngChunk(chunk, type))
                    throw new InvalidDataException("The PNG contains an unsupported critical chunk.");

                output.Write(input[offset..chunkEnd]);
                offset = chunkEnd;
                if (end) return FinishOutput(output, input.Length);
            }
            throw new InvalidDataException("The PNG is missing its end chunk.");
        }
        finally
        {
            ZeroStream(output);
        }
    }

    private static void ValidatePngChunkType(ReadOnlySpan<byte> type)
    {
        foreach (byte value in type)
            if (value is not (>= (byte)'A' and <= (byte)'Z') and not (>= (byte)'a' and <= (byte)'z'))
                throw new InvalidDataException("The PNG chunk type is invalid.");
        if (type[2] is >= (byte)'a' and <= (byte)'z')
            throw new InvalidDataException("The PNG chunk type uses a reserved bit.");
    }

    private static bool IsPngMetadataChunk(string chunk) =>
        chunk is "eXIf" or "tEXt" or "zTXt" or "iTXt" or "tIME" or "pHYs";

    private static bool IsUnknownCriticalPngChunk(string chunk, ReadOnlySpan<byte> type)
    {
        if ((type[0] & 0x20) != 0) return false;
        return chunk is not ("IHDR" or "PLTE" or "IDAT" or "IEND");
    }

    private static uint PngCrc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload, CancellationToken ct)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte value in type) crc = PngCrcTable[(int)((crc ^ value) & 0xFF)] ^ (crc >> 8);
        for (int i = 0; i < payload.Length; i++)
        {
            if ((i & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            crc = PngCrcTable[(int)((crc ^ payload[i]) & 0xFF)] ^ (crc >> 8);
        }
        return ~crc;
    }

    private static uint[] CreatePngCrcTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint value = i;
            for (int bit = 0; bit < 8; bit++)
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            table[i] = value;
        }
        return table;
    }

    private static byte[] CleanWebP(ReadOnlySpan<byte> input, CancellationToken ct)
    {
        if (input.Length < 12 || !input[..4].SequenceEqual("RIFF"u8) || !input.Slice(8, 4).SequenceEqual("WEBP"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(4, 4)) != input.Length - 8)
            throw new InvalidDataException("The WebP container is malformed.");

        using var output = new MemoryStream(input.Length);
        try
        {
            output.Write("RIFF"u8);
            output.Write(new byte[4]);
            output.Write("WEBP"u8);
            int offset = 12, chunkCount = 0;
            bool sawVp8x = false, sawStillImage = false, sawAnim = false, sawAnmf = false;
            bool sawIccp = false, sawMetadata = false;
            byte vp8xFlags = 0;

            while (offset < input.Length)
            {
                ct.ThrowIfCancellationRequested();
                if (++chunkCount > MaxContainerChunks)
                    throw new InvalidDataException("The WebP has too many chunks.");
                if (input.Length - offset < 8) throw new InvalidDataException("The WebP chunk is truncated.");
                ReadOnlySpan<byte> type = input.Slice(offset, 4);
                uint rawLength = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(offset + 4, 4));
                int remaining = input.Length - offset - 8;
                if (rawLength > int.MaxValue || rawLength > (uint)remaining)
                    throw new InvalidDataException("The WebP chunk is truncated.");
                int length = (int)rawLength;
                int paddedLength = length + (length & 1);
                if (paddedLength > remaining)
                    throw new InvalidDataException("The WebP chunk is truncated.");
                ReadOnlySpan<byte> payload = input.Slice(offset + 8, length);
                int chunkEnd = offset + 8 + paddedLength;
                if ((length & 1) != 0 && input[chunkEnd - 1] != 0)
                    throw new InvalidDataException("The WebP chunk padding is invalid.");

                string chunk = System.Text.Encoding.ASCII.GetString(type);
                if (chunk == "VP8X")
                {
                    if (sawVp8x || offset != 12 || length != 10)
                        throw new InvalidDataException("The WebP extended header is malformed.");
                    if ((payload[0] & 0xC1) != 0 || payload[1] != 0 || payload[2] != 0 || payload[3] != 0)
                        throw new InvalidDataException("The WebP extended header uses reserved bits.");
                    sawVp8x = true;
                    vp8xFlags = payload[0];
                }
                else if (chunk == "VP8 ")
                {
                    if (length < 10 || payload[3] != 0x9D || payload[4] != 0x01 || payload[5] != 0x2A)
                        throw new InvalidDataException("The WebP lossy bitstream header is malformed.");
                    sawStillImage = true;
                }
                else if (chunk == "VP8L")
                {
                    if (length < 5 || payload[0] != 0x2F)
                        throw new InvalidDataException("The WebP lossless bitstream header is malformed.");
                    sawStillImage = true;
                }
                else if (chunk == "ALPH")
                {
                    if (!sawVp8x || length < 1)
                        throw new InvalidDataException("The WebP alpha chunk is malformed.");
                }
                else if (chunk == "ICCP")
                {
                    if (!sawVp8x || length < 1)
                        throw new InvalidDataException("The WebP color profile chunk is malformed.");
                    sawIccp = true;
                }
                else if (chunk == "ANIM")
                {
                    if (!sawVp8x || sawAnim || sawAnmf || length != 6)
                        throw new InvalidDataException("The WebP animation header is malformed.");
                    sawAnim = true;
                }
                else if (chunk == "ANMF")
                {
                    if (!sawVp8x || !sawAnim)
                        throw new InvalidDataException("The WebP animation frame is malformed.");
                    ValidateWebPAnimationFrame(payload, ct);
                    sawAnmf = true;
                }

                bool metadata = chunk is "EXIF" or "XMP ";
                sawMetadata |= metadata;

                bool keep = !metadata && chunk is ("VP8X" or "VP8 " or "VP8L" or "ALPH" or "ANIM" or "ANMF" or "ICCP");
                if (keep)
                {
                    int chunkStart = offset;
                    if (chunk == "VP8X")
                    {
                        byte[] header = payload.ToArray();
                        header[0] = (byte)(header[0] & ~0x0C);
                        WriteWebPChunk(output, type, header);
                        CryptographicOperations.ZeroMemory(header);
                    }
                    else
                    {
                        output.Write(input.Slice(chunkStart, chunkEnd - chunkStart));
                    }
                }
                offset = chunkEnd;
            }

            bool sawAnimation = sawAnim || sawAnmf;
            if (sawStillImage && sawAnimation)
                throw new InvalidDataException("The WebP mixes still and animated image chunks.");
            if (sawAnimation)
            {
                if (!sawVp8x || (vp8xFlags & 0x02) == 0 || !sawAnim || !sawAnmf)
                    throw new InvalidDataException("The WebP animation chunks and header flags do not match.");
            }
            else if (sawVp8x && (vp8xFlags & 0x02) != 0)
            {
                throw new InvalidDataException("The WebP extended header animation flag does not match its chunks.");
            }
            if (sawVp8x && (vp8xFlags & 0x20) != 0 && !sawIccp)
                throw new InvalidDataException("The WebP extended color profile flag does not match its chunks.");
            if (sawIccp && (vp8xFlags & 0x20) == 0)
                throw new InvalidDataException("The WebP color profile chunk is missing its extended header flag.");
            if ((!sawStillImage && !sawAnmf) || (sawMetadata && !sawVp8x))
                throw new InvalidDataException("The WebP image or metadata flags are malformed.");

            byte[] cleaned = FinishOutput(output, input.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(cleaned.AsSpan(4, 4), (uint)(cleaned.Length - 8));
            return cleaned;
        }
        finally
        {
            ZeroStream(output);
        }
    }

    private static void ValidateWebPAnimationFrame(ReadOnlySpan<byte> payload, CancellationToken ct)
    {
        if (payload.Length < 16)
            throw new InvalidDataException("The WebP animation frame header is truncated.");
        if ((payload[15] & 0x3F) != 0)
            throw new InvalidDataException("The WebP animation frame header uses reserved bits.");

        int offset = 16, subChunkCount = 0;
        bool sawFrameImage = false;
        while (offset < payload.Length)
        {
            ct.ThrowIfCancellationRequested();
            if (++subChunkCount > MaxContainerChunks || payload.Length - offset < 8)
                throw new InvalidDataException("The WebP animation frame sub-chunk is malformed.");
            ReadOnlySpan<byte> subType = payload.Slice(offset, 4);
            uint rawLength = BinaryPrimitives.ReadUInt32LittleEndian(payload.Slice(offset + 4, 4));
            int remaining = payload.Length - offset - 8;
            if (rawLength > int.MaxValue || rawLength > (uint)remaining)
                throw new InvalidDataException("The WebP animation frame sub-chunk is truncated.");
            int length = (int)rawLength;
            int paddedLength = length + (length & 1);
            if (paddedLength > remaining)
                throw new InvalidDataException("The WebP animation frame sub-chunk is truncated.");
            int subEnd = offset + 8 + paddedLength;
            if ((length & 1) != 0 && payload[subEnd - 1] != 0)
                throw new InvalidDataException("The WebP animation frame sub-chunk padding is invalid.");

            ReadOnlySpan<byte> subPayload = payload.Slice(offset + 8, length);
            if (subType.SequenceEqual("VP8 "u8))
            {
                if (length < 10 || subPayload[3] != 0x9D || subPayload[4] != 0x01 || subPayload[5] != 0x2A)
                    throw new InvalidDataException("The WebP animation frame lossy image is malformed.");
                sawFrameImage = true;
            }
            else if (subType.SequenceEqual("VP8L"u8))
            {
                if (length < 5 || subPayload[0] != 0x2F)
                    throw new InvalidDataException("The WebP animation frame lossless image is malformed.");
                sawFrameImage = true;
            }
            else if (subType.SequenceEqual("ALPH"u8))
            {
                if (length < 1)
                    throw new InvalidDataException("The WebP animation frame alpha chunk is malformed.");
            }
            else
            {
                throw new InvalidDataException("The WebP animation frame contains an unsupported sub-chunk.");
            }
            offset = subEnd;
        }
        if (!sawFrameImage)
            throw new InvalidDataException("The WebP animation frame has no image sub-chunk.");
    }

    private static void WriteWebPChunk(Stream output, ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload)
    {
        output.Write(type);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)payload.Length);
        output.Write(length);
        output.Write(payload);
        if ((payload.Length & 1) != 0) output.WriteByte(0);
    }
}
