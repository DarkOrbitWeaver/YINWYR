using System.Text;

namespace Yinwyr.Core.Messaging;

public static class AttachmentTextPreview
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static string DecodePage(ReadOnlySpan<byte> verifiedBytes, int offset, out int nextOffset)
    {
        const int pageBytes = 4096;
        if ((uint)offset > (uint)verifiedBytes.Length) throw new ArgumentOutOfRangeException(nameof(offset));
        nextOffset = offset + Math.Min(pageBytes, verifiedBytes.Length - offset);
        if (nextOffset < verifiedBytes.Length)
        {
            int boundary = nextOffset;
            // Finish before a scalar that crosses the page boundary. An invalid run of
            // continuation bytes fails decoding instead of rewinding into a prior page.
            while (nextOffset > boundary - 3 && (verifiedBytes[nextOffset] & 0xc0) == 0x80) nextOffset--;
            if ((verifiedBytes[nextOffset] & 0xc0) == 0x80) throw new InvalidDataException("Invalid UTF-8 boundary.");
        }
        try { return Utf8.GetString(verifiedBytes[offset..nextOffset]); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("The file contains invalid UTF-8.", ex); }
    }

}
