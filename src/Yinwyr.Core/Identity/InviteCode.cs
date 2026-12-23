using System.Security.Cryptography;
using System.Text;

namespace Yinwyr.Core.Identity;

// Shareable invite text: base64url(code 16 || recovery fingerprint 32 ||
// SHA-256 checksum 4). The server stores only SHA-256(code). The fingerprint
// lets the recipient pin the right recovery key, so the account ID alone is
// never trusted; the checksum catches paste typos before any service call.
public static class InviteCodeCodec
{
    private const int CodeLength = 16;
    private const int FingerprintLength = 32;
    private const int ChecksumLength = 4;
    private const int PayloadLength = CodeLength + FingerprintLength;

    public static string Encode(byte[] code, byte[] recoveryFingerprint)
    {
        if (code.Length != CodeLength || recoveryFingerprint.Length != FingerprintLength)
            throw new ArgumentException("Invalid invite material.");
        byte[] payload = new byte[PayloadLength + ChecksumLength];
        code.CopyTo(payload, 0);
        recoveryFingerprint.CopyTo(payload, CodeLength);
        SHA256.HashData(payload.AsSpan(0, PayloadLength)).AsSpan(0, ChecksumLength).CopyTo(payload.AsSpan(PayloadLength));
        return Convert.ToBase64String(payload).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static bool TryDecode(string? text, out byte[] code, out byte[] recoveryFingerprint)
    {
        code = [];
        recoveryFingerprint = [];
        if (string.IsNullOrWhiteSpace(text))
            return false;
        var builder = new StringBuilder(text.Length);
        foreach (char c in text.Trim())
        {
            if (!char.IsWhiteSpace(c))
                builder.Append(c);
        }
        string cleaned = builder.ToString().Replace('-', '+').Replace('_', '/');
        int remainder = cleaned.Length % 4;
        if (remainder == 1)
            return false;
        if (remainder > 0)
            cleaned += new string('=', 4 - remainder);
        byte[] decoded;
        try
        {
            decoded = Convert.FromBase64String(cleaned);
        }
        catch (FormatException)
        {
            return false;
        }
        if (decoded.Length != PayloadLength + ChecksumLength)
            return false;
        byte[] checksum = SHA256.HashData(decoded.AsSpan(0, PayloadLength));
        if (!CryptographicOperations.FixedTimeEquals(checksum.AsSpan(0, ChecksumLength), decoded.AsSpan(PayloadLength)))
            return false;
        code = decoded[..CodeLength];
        recoveryFingerprint = decoded[CodeLength..PayloadLength];
        return true;
    }
}
