using System.Security.Cryptography;
using System.Text;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Identity;

public sealed record DecodedRecoveryRecord(
    byte FormatVersion,
    byte[] AccountId,
    string ServiceOrigin,
    byte[] RootFingerprint,
    byte[] RecoverySeed) : IDisposable
{
    public void Dispose() => CryptographicOperations.ZeroMemory(RecoverySeed);
}

// Machine-readable and checksummed offline recovery key format:
// YINWYR-RK1-<grouped Base32 payload + 32-bit SHA-384 checksum>
public static class RecoveryKeyCodec
{
    public const byte CurrentVersion = 1;
    private const string Prefix = "YINWYR-RK1-";

    public static byte[] ComputeRootFingerprint(ReadOnlySpan<byte> recoveryMlDsa44PublicKey) =>
        SHA384.HashData(recoveryMlDsa44PublicKey)[..32];

    public static string FormatFingerprintGroups(ReadOnlySpan<byte> fingerprint)
    {
        string hex = Convert.ToHexString(fingerprint);
        var sb = new StringBuilder(hex.Length + hex.Length / 4);
        for (int i = 0; i < hex.Length; i++)
        {
            if (i > 0 && i % 4 == 0)
                sb.Append((i % 16 == 0) ? '\n' : ' ');
            sb.Append(hex[i]);
        }
        return sb.ToString();
    }

    public static string Encode(
        ReadOnlySpan<byte> accountId,
        string serviceOrigin,
        ReadOnlySpan<byte> recoveryMlDsa44PublicKey,
        ReadOnlySpan<byte> recoverySeed)
    {
        if (accountId.Length != 32) throw new ArgumentException("AccountId must be 32 bytes.", nameof(accountId));
        if (recoverySeed.Length != SignaturePrimitives.MlDsa44SeedSize)
            throw new ArgumentException("Recovery seed must be 32 bytes.", nameof(recoverySeed));

        byte[] rootFp = ComputeRootFingerprint(recoveryMlDsa44PublicKey);
        byte[] originBytes = System.Text.Encoding.UTF8.GetBytes(serviceOrigin.Trim().ToLowerInvariant());

        using var writer = new TlsWriter(192);
        writer.WriteUint8(CurrentVersion);
        writer.WriteBytes(accountId);
        writer.WriteVector(originBytes);
        writer.WriteBytes(rootFp);
        writer.WriteBytes(recoverySeed);

        byte[] body = writer.ToArray();
        byte[] checksum = SHA384.HashData(body)[..4];
        byte[] full = new byte[body.Length + 4];
        body.CopyTo(full, 0);
        checksum.CopyTo(full, body.Length);
        CryptographicOperations.ZeroMemory(body);

        string encoded = ToGroupedBase32(full);
        CryptographicOperations.ZeroMemory(full);
        return Prefix + encoded;
    }

    public static bool TryDecode(string text, string expectedServiceOrigin, out DecodedRecoveryRecord? record)
    {
        record = null;
        if (string.IsNullOrWhiteSpace(text) || text.Length > 1024)
            return false;

        string cleaned = text.Trim().ToUpperInvariant();
        if (!cleaned.StartsWith(Prefix, StringComparison.Ordinal))
            return false;

        string payloadPart = cleaned[Prefix.Length..].Replace("-", "").Replace(" ", "").Replace("\r", "").Replace("\n", "");
        if (!TryFromBase32(payloadPart, out byte[] full))
            return false;

        try
        {
            if (full.Length < 1 + 32 + 1 + 32 + 32 + 4) return false;
            ReadOnlySpan<byte> body = full.AsSpan(0, full.Length - 4);
            ReadOnlySpan<byte> tag = full.AsSpan(full.Length - 4);
            byte[] expectedTag = SHA384.HashData(body)[..4];
            if (!CryptographicOperations.FixedTimeEquals(tag, expectedTag))
                return false;

            var r = new TlsReader(body);
            byte ver = r.ReadUint8();
            if (ver != CurrentVersion) return false;
            byte[] accountId = r.ReadOpaque(32).ToArray();
            string origin = System.Text.Encoding.UTF8.GetString(r.ReadVector(255));
            byte[] fp = r.ReadOpaque(32).ToArray();
            var seed = r.ReadOpaque(32);
            r.EnsureConsumed();

            if (!string.Equals(origin, expectedServiceOrigin.Trim().ToLowerInvariant(), StringComparison.Ordinal))
            {
                return false;
            }

            byte[] derivedPub = SignaturePrimitives.DerivePublicKey(SignatureAlgorithmKind.MlDsa44, seed);
            byte[] derivedFp = ComputeRootFingerprint(derivedPub);
            if (!CryptographicOperations.FixedTimeEquals(derivedFp, fp))
            {
                return false;
            }

            record = new DecodedRecoveryRecord(ver, accountId, origin, fp, seed.ToArray());
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(full);
        }
    }

    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    private static string ToGroupedBase32(ReadOnlySpan<byte> bytes)
    {
        var raw = new StringBuilder((bytes.Length * 8 + 4) / 5);
        int buffer = 0;
        int bitsLeft = 0;
        foreach (byte b in bytes)
        {
            buffer = (buffer << 8) | b;
            bitsLeft += 8;
            while (bitsLeft >= 5)
            {
                bitsLeft -= 5;
                raw.Append(Alphabet[(buffer >> bitsLeft) & 31]);
            }
        }
        if (bitsLeft > 0)
            raw.Append(Alphabet[(buffer << (5 - bitsLeft)) & 31]);

        var grouped = new StringBuilder(raw.Length + raw.Length / 4);
        for (int i = 0; i < raw.Length; i++)
        {
            if (i > 0 && i % 4 == 0) grouped.Append('-');
            grouped.Append(raw[i]);
        }
        return grouped.ToString();
    }

    private static bool TryFromBase32(string s, out byte[] bytes)
    {
        bytes = [];
        if (s.Length == 0 || s.Length % 8 is 1 or 3 or 6) return false;
        Span<byte> output = stackalloc byte[s.Length * 5 / 8];
        int index = 0;
        try
        {
            int buffer = 0;
            int bitsLeft = 0;
            foreach (char c in s)
            {
                int val = Alphabet.IndexOf(c);
                if (val < 0) return false;
                buffer = (buffer << 5) | val;
                bitsLeft += 5;
                if (bitsLeft >= 8)
                {
                    bitsLeft -= 8;
                    output[index++] = (byte)((buffer >> bitsLeft) & 0xff);
                }
            }
            if ((buffer & ((1 << bitsLeft) - 1)) != 0) return false;
            bytes = output.ToArray();
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(output);
        }
    }
}
