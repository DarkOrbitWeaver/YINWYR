using System.Buffers.Binary;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Yinwyr.Core.Crypto;

namespace Yinwyr.Core.Transport;

public sealed record OhttpKeyConfig(
    byte KeyId,
    HpkeKemId KemId,
    HpkeKdfId KdfId,
    HpkeAeadId AeadId,
    byte[] PublicKey)
{
    public HpkeSuite CreateSuite() => new(KemId, KdfId, AeadId);

    public byte[] BuildRequestInfo()
    {
        byte[] info = new byte["message/bhttp request\0"u8.Length + 7];
        "message/bhttp request\0"u8.CopyTo(info);
        int o = "message/bhttp request\0"u8.Length;
        info[o] = KeyId;
        BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(o + 1), (ushort)KemId);
        BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(o + 3), (ushort)KdfId);
        BinaryPrimitives.WriteUInt16BigEndian(info.AsSpan(o + 5), (ushort)AeadId);
        return info;
    }
}

public sealed class OhttpSenderContext : IDisposable
{
    private readonly HpkeSuite suite;
    private readonly byte[] enc;
    private readonly byte[] exporterSecret;
    private bool disposed;

    internal OhttpSenderContext(HpkeSuite suite, byte[] enc, byte[] exporterSecret)
    {
        this.suite = suite;
        this.enc = enc;
        this.exporterSecret = exporterSecret;
    }

    public byte[] DecapsulateResponse(ReadOnlySpan<byte> encapsulatedResponse)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        int nn = Math.Max(suite.Nk, suite.Nn);
        if (encapsulatedResponse.Length < nn + suite.Nt)
            throw new CryptographicException("Truncated OHTTP response.");

        ReadOnlySpan<byte> responseNonce = encapsulatedResponse[..nn];
        ReadOnlySpan<byte> ciphertext = encapsulatedResponse[nn..];

        var (aeadKey, aeadNonce) = OhttpCodec.DeriveResponseKeyAndNonce(suite, exporterSecret, enc, responseNonce);
        try
        {
            return suite.AeadOpen(aeadKey, aeadNonce, [], ciphertext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aeadKey);
            CryptographicOperations.ZeroMemory(aeadNonce);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        CryptographicOperations.ZeroMemory(exporterSecret);
        CryptographicOperations.ZeroMemory(enc);
        disposed = true;
    }
}

// RFC 9458 Oblivious HTTP + RFC 9292 Known-Length Binary HTTP (bhttp) codec.
public static class OhttpCodec
{
    private static ReadOnlySpan<byte> ResponseLabel => "message/bhttp response"u8;

    public static (byte[] EncapsulatedRequest, OhttpSenderContext Context) EncapsulateRequest(
        OhttpKeyConfig config,
        ReadOnlySpan<byte> binaryHttpRequest)
    {
        var suite = config.CreateSuite();
        var (enc, sharedSecret) = suite.Encap(config.PublicKey);
        byte[] info = config.BuildRequestInfo();
        var (key, nonce, exporter) = suite.KeyScheduleBase(sharedSecret, info, exportOnly: true);
        CryptographicOperations.ZeroMemory(sharedSecret);
        try
        {
            byte[] ct = suite.AeadSeal(key, nonce, [], binaryHttpRequest);
            byte[] output = new byte[7 + enc.Length + ct.Length];
            output[0] = config.KeyId;
            BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(1), (ushort)config.KemId);
            BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(3), (ushort)config.KdfId);
            BinaryPrimitives.WriteUInt16BigEndian(output.AsSpan(5), (ushort)config.AeadId);
            enc.CopyTo(output, 7);
            ct.CopyTo(output, 7 + enc.Length);
            return (output, new OhttpSenderContext(suite, enc, exporter));
        }
        catch
        {
            CryptographicOperations.ZeroMemory(exporter);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(nonce);
        }
    }

    public static (byte[] BinaryHttpRequest, Func<byte[], byte[]> SealResponse) DecapsulateRequest(
        OhttpKeyConfig config,
        ReadOnlySpan<byte> gatewayPrivateKey,
        ReadOnlySpan<byte> encapsulatedRequest)
    {
        var suite = config.CreateSuite();
        if (encapsulatedRequest.Length < 7 + suite.Nenc + suite.Nt)
            throw new CryptographicException("Truncated OHTTP request.");

        byte keyId = encapsulatedRequest[0];
        ushort kem = BinaryPrimitives.ReadUInt16BigEndian(encapsulatedRequest[1..3]);
        ushort kdf = BinaryPrimitives.ReadUInt16BigEndian(encapsulatedRequest[3..5]);
        ushort aead = BinaryPrimitives.ReadUInt16BigEndian(encapsulatedRequest[5..7]);
        if (keyId != config.KeyId || kem != (ushort)config.KemId || kdf != (ushort)config.KdfId || aead != (ushort)config.AeadId)
            throw new CryptographicException("OHTTP key configuration mismatch.");

        byte[] enc = encapsulatedRequest.Slice(7, suite.Nenc).ToArray();
        ReadOnlySpan<byte> ct = encapsulatedRequest[(7 + suite.Nenc)..];

        byte[] sharedSecret = suite.Decap(enc, gatewayPrivateKey);
        byte[] info = config.BuildRequestInfo();
        var (key, nonce, exporter) = suite.KeyScheduleBase(sharedSecret, info, exportOnly: true);
        CryptographicOperations.ZeroMemory(sharedSecret);
        try
        {
            byte[] plain = suite.AeadOpen(key, nonce, [], ct);
            return (plain, responsePlain => SealGatewayResponse(suite, exporter, enc, responsePlain));
        }
        catch
        {
            CryptographicOperations.ZeroMemory(exporter);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(nonce);
        }
    }

    private static byte[] SealGatewayResponse(HpkeSuite suite, byte[] exporterSecret, byte[] enc, ReadOnlySpan<byte> bhttpResponse)
    {
        try
        {
            int nn = Math.Max(suite.Nk, suite.Nn);
            byte[] responseNonce = RandomNumberGenerator.GetBytes(nn);
            var (aeadKey, aeadNonce) = DeriveResponseKeyAndNonce(suite, exporterSecret, enc, responseNonce);
            try
            {
                byte[] ct = suite.AeadSeal(aeadKey, aeadNonce, [], bhttpResponse);
                byte[] output = new byte[responseNonce.Length + ct.Length];
                responseNonce.CopyTo(output, 0);
                ct.CopyTo(output, responseNonce.Length);
                return output;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(aeadKey);
                CryptographicOperations.ZeroMemory(aeadNonce);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(exporterSecret);
        }
    }

    internal static (byte[] Key, byte[] Nonce) DeriveResponseKeyAndNonce(
        HpkeSuite suite,
        ReadOnlySpan<byte> exporterSecret,
        ReadOnlySpan<byte> enc,
        ReadOnlySpan<byte> responseNonce)
    {
        int nn = Math.Max(suite.Nk, suite.Nn);
        byte[] secret = suite.ExportSecret(exporterSecret, ResponseLabel, nn);
        byte[] salt = new byte[enc.Length + responseNonce.Length];
        enc.CopyTo(salt.AsSpan(0));
        responseNonce.CopyTo(salt.AsSpan(enc.Length));
        HashAlgorithmName hash = suite.Kdf == HpkeKdfId.HkdfSha384 ? HashAlgorithmName.SHA384 : HashAlgorithmName.SHA256;
        try
        {
            byte[] prk = HKDF.Extract(hash, secret, salt);
            try
            {
                byte[] key = HKDF.Expand(hash, prk, suite.Nk, "key"u8.ToArray());
                byte[] nonce = HKDF.Expand(hash, prk, suite.Nn, "nonce"u8.ToArray());
                return (key, nonce);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(prk);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            CryptographicOperations.ZeroMemory(salt);
        }
    }

    // RFC 9292 Known-Length Binary HTTP Request (framing indicator 0)
    public static byte[] EncodeBinaryHttpRequest(string method, Uri targetUri, string contentType, ReadOnlySpan<byte> content)
    {
        using var ms = new MemoryStream(256 + content.Length);
        WriteVarInt(ms, 0); // Known-length Request
        WriteVectorText(ms, method.ToUpperInvariant());
        WriteVectorText(ms, targetUri.Scheme);
        WriteVectorText(ms, targetUri.Authority);
        WriteVectorText(ms, targetUri.PathAndQuery);

        using var hdr = new MemoryStream(64);
        WriteVectorText(hdr, "content-type");
        WriteVectorText(hdr, contentType);
        byte[] hdrBytes = hdr.ToArray();
        WriteVarInt(ms, hdrBytes.Length);
        ms.Write(hdrBytes);

        WriteVarInt(ms, content.Length);
        ms.Write(content);
        return ms.ToArray();
    }

    public static (string Method, string Scheme, string Authority, string PathAndQuery, byte[] Body) DecodeBinaryHttpRequest(ReadOnlySpan<byte> bytes)
    {
        int offset = 0;
        int framing = ReadVarInt(bytes, ref offset);
        if (framing != 0) throw new InvalidDataException("Expected known-length bhttp request.");
        string method = ReadVectorText(bytes, ref offset, 16);
        string scheme = ReadVectorText(bytes, ref offset, 16);
        string authority = ReadVectorText(bytes, ref offset, 256);
        string path = ReadVectorText(bytes, ref offset, 1024);
        int hdrLen = ReadVarInt(bytes, ref offset);
        if (hdrLen < 0 || offset + hdrLen > bytes.Length) throw new InvalidDataException("Invalid bhttp headers.");
        offset += hdrLen;
        int bodyLen = ReadVarInt(bytes, ref offset);
        if (bodyLen < 0 || offset + bodyLen > bytes.Length) throw new InvalidDataException("Invalid bhttp body.");
        byte[] body = bytes.Slice(offset, bodyLen).ToArray();
        offset += bodyLen;
        // RFC 9292 allows optional trailing padding (zeros only) and zero-length trailers
        if (offset < bytes.Length)
        {
            int trailerLen = ReadVarInt(bytes, ref offset);
            if (trailerLen < 0 || offset + trailerLen > bytes.Length) throw new InvalidDataException("Invalid bhttp trailers.");
            offset += trailerLen;
            if (bytes[offset..].IndexOfAnyExcept((byte)0) >= 0)
                throw new InvalidDataException("Non-zero bhttp padding.");
        }
        return (method, scheme, authority, path, body);
    }

    // RFC 9292 Known-Length Binary HTTP Response (framing indicator 1)
    public static byte[] EncodeBinaryHttpResponse(int statusCode, string contentType, ReadOnlySpan<byte> content,
        string? retryAfter = null)
    {
        using var ms = new MemoryStream(128 + content.Length);
        WriteVarInt(ms, 1); // Known-length Response
        WriteVarInt(ms, statusCode);
        using var hdr = new MemoryStream(64);
        WriteVectorText(hdr, "content-type");
        WriteVectorText(hdr, contentType);
        if (!string.IsNullOrWhiteSpace(retryAfter))
        {
            WriteVectorText(hdr, "retry-after");
            WriteVectorText(hdr, retryAfter);
        }
        byte[] hdrBytes = hdr.ToArray();
        WriteVarInt(ms, hdrBytes.Length);
        ms.Write(hdrBytes);
        WriteVarInt(ms, content.Length);
        ms.Write(content);
        return ms.ToArray();
    }

    public static (int StatusCode, byte[] Body) DecodeBinaryHttpResponse(ReadOnlySpan<byte> bytes) =>
        DecodeBinaryHttpResponse(bytes, out _);

    public static (int StatusCode, byte[] Body) DecodeBinaryHttpResponse(ReadOnlySpan<byte> bytes, out long? retryAfterSeconds)
    {
        retryAfterSeconds = null;
        int offset = 0;
        int framing = ReadVarInt(bytes, ref offset);
        if (framing != 1) throw new InvalidDataException("Expected known-length bhttp response.");
        int status = ReadVarInt(bytes, ref offset);
        int hdrLen = ReadVarInt(bytes, ref offset);
        if (hdrLen < 0 || offset + hdrLen > bytes.Length) throw new InvalidDataException("Invalid bhttp response headers.");
        int headerEnd = offset + hdrLen;
        int headerOffset = offset;
        while (headerOffset < headerEnd)
        {
            string name = ReadVectorText(bytes, ref headerOffset, 64);
            if (headerOffset > headerEnd) throw new InvalidDataException("Invalid bhttp response headers.");
            string value = ReadVectorText(bytes, ref headerOffset, 1024);
            if (headerOffset > headerEnd) throw new InvalidDataException("Invalid bhttp response headers.");
            if (string.Equals(name, "retry-after", StringComparison.OrdinalIgnoreCase))
                retryAfterSeconds = ParseRetryAfterSeconds(value);
        }
        if (headerOffset != headerEnd) throw new InvalidDataException("Invalid bhttp response headers.");
        offset = headerEnd;
        int bodyLen = ReadVarInt(bytes, ref offset);
        if (bodyLen < 0 || offset + bodyLen > bytes.Length) throw new InvalidDataException("Invalid bhttp response body.");
        byte[] body = bytes.Slice(offset, bodyLen).ToArray();
        offset += bodyLen;
        if (offset < bytes.Length)
        {
            int trailerLen = ReadVarInt(bytes, ref offset);
            if (trailerLen < 0 || offset + trailerLen > bytes.Length) throw new InvalidDataException("Invalid bhttp response trailers.");
            offset += trailerLen;
            if (bytes[offset..].IndexOfAnyExcept((byte)0) >= 0)
                throw new InvalidDataException("Non-zero bhttp padding.");
        }
        return (status, body);
    }

    private static long? ParseRetryAfterSeconds(string value)
    {
        if (!RetryConditionHeaderValue.TryParse(value, out var parsed) || parsed is null) return null;
        if (parsed.Delta is TimeSpan delta)
            return Math.Max(0, (long)Math.Ceiling(delta.TotalSeconds));
        if (parsed.Date is DateTimeOffset date)
            return Math.Max(0, (long)Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds));
        return null;
    }

    private static void WriteVectorText(Stream s, string value)
    {
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(value);
        WriteVarInt(s, utf8.Length);
        s.Write(utf8);
    }

    private static string ReadVectorText(ReadOnlySpan<byte> bytes, ref int offset, int maxLen)
    {
        int len = ReadVarInt(bytes, ref offset);
        if (len < 0 || len > maxLen || offset + len > bytes.Length)
            throw new InvalidDataException("Invalid bhttp string length.");
        string s = System.Text.Encoding.UTF8.GetString(bytes.Slice(offset, len));
        offset += len;
        return s;
    }

    private static void WriteVarInt(Stream s, int value)
    {
        Span<byte> buf = stackalloc byte[4];
        int len = Encoding.TlsWriter.WriteLength(buf, value);
        s.Write(buf[..len]);
    }

    private static int ReadVarInt(ReadOnlySpan<byte> bytes, ref int offset)
    {
        if (offset >= bytes.Length) throw new InvalidDataException("Unexpected end of bhttp.");
        byte first = bytes[offset];
        int prefix = first >> 6;
        int len = 1 << prefix;
        if (offset + len > bytes.Length) throw new InvalidDataException("Truncated bhttp varint.");
        int value = prefix switch
        {
            0 => first & 0x3f,
            1 => ((first & 0x3f) << 8) | bytes[offset + 1],
            2 => ((first & 0x3f) << 24) | (bytes[offset + 1] << 16) | (bytes[offset + 2] << 8) | bytes[offset + 3],
            _ => throw new InvalidDataException("62-bit bhttp varint exceeds supported range.")
        };
        offset += len;
        return value;
    }
}