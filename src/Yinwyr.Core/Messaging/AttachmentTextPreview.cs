using System.Text;

namespace Yinwyr.Core.Messaging;

public static class AttachmentTextPreview
{
    public const int MaxPreviewBytes = 64 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static string Decode(ReadOnlySpan<byte> verifiedBytes, out bool truncated)
    {
        truncated = verifiedBytes.Length > MaxPreviewBytes;
        int length = Math.Min(verifiedBytes.Length, MaxPreviewBytes);
        char[] characters = new char[length];
        try
        {
            // A scalar may cross the preview boundary. Leave its incomplete bytes out.
            int count = Utf8.GetDecoder().GetChars(verifiedBytes[..length], characters, flush: !truncated);
            return new string(characters, 0, count);
        }
        finally { Array.Clear(characters); }
    }
}
