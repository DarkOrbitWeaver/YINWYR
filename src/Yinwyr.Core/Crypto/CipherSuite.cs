using System.Buffers.Binary;
using System.Security.Cryptography;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Crypto;

public enum MlsCipherSuiteId : ushort
{
    ClassicalControl0x0001 = 0x0001,
    ChaChaControl0x0003 = 0x0003,
    PqHybrid0x0020 = 0x0020
}

public sealed class MlsCipherSuite
{
    public static MlsCipherSuite ClassicalControl0x0001 { get; } = new(
        MlsCipherSuiteId.ClassicalControl0x0001,
        HashAlgorithmName.SHA256,
        32,
        16,
        12,
        HpkeKemId.DhkemX25519HkdfSha256,
        HpkeKdfId.HkdfSha256,
        HpkeAeadId.Aes128Gcm,
        SignatureAlgorithmKind.Ed25519,
        isProductionCandidate: false);

    public static MlsCipherSuite ChaChaControl0x0003 { get; } = new(
        MlsCipherSuiteId.ChaChaControl0x0003,
        HashAlgorithmName.SHA256,
        32,
        32,
        12,
        HpkeKemId.DhkemX25519HkdfSha256,
        HpkeKdfId.HkdfSha256,
        HpkeAeadId.ChaCha20Poly1305,
        SignatureAlgorithmKind.Ed25519,
        isProductionCandidate: false);

    // draft-ietf-mls-pq-ciphersuites-08 row 0x0020
    public static MlsCipherSuite PqHybrid0x0020 { get; } = new(
        MlsCipherSuiteId.PqHybrid0x0020,
        HashAlgorithmName.SHA384,
        48,
        32,
        12,
        HpkeKemId.MlKem768X25519,
        HpkeKdfId.HkdfSha384,
        HpkeAeadId.ChaCha20Poly1305,
        SignatureAlgorithmKind.MlDsa44,
        isProductionCandidate: true);

    public MlsCipherSuiteId Id { get; }
    public HashAlgorithmName HashAlgorithm { get; }
    public int HashSize { get; }
    public int AeadKeySize { get; }
    public int AeadNonceSize { get; }
    public int AeadTagSize => 16;
    public HpkeSuite Hpke { get; }
    public SignatureAlgorithmKind SignatureAlgorithm { get; }
    public bool IsProductionCandidate { get; }

    public int SignatureSize => SignatureAlgorithm switch
    {
        SignatureAlgorithmKind.Ed25519 => SignaturePrimitives.Ed25519SignatureSize,
        SignatureAlgorithmKind.MlDsa44 => SignaturePrimitives.MlDsa44SignatureSize,
        _ => throw new NotSupportedException()
    };

    public int SignaturePublicKeySize => SignatureAlgorithm switch
    {
        SignatureAlgorithmKind.Ed25519 => SignaturePrimitives.Ed25519KeySize,
        SignatureAlgorithmKind.MlDsa44 => SignaturePrimitives.MlDsa44PublicKeySize,
        _ => throw new NotSupportedException()
    };

    private MlsCipherSuite(
        MlsCipherSuiteId id,
        HashAlgorithmName hashAlgorithm,
        int hashSize,
        int aeadKeySize,
        int aeadNonceSize,
        HpkeKemId kem,
        HpkeKdfId kdf,
        HpkeAeadId aead,
        SignatureAlgorithmKind signatureAlgorithm,
        bool isProductionCandidate)
    {
        Id = id;
        HashAlgorithm = hashAlgorithm;
        HashSize = hashSize;
        AeadKeySize = aeadKeySize;
        AeadNonceSize = aeadNonceSize;
        Hpke = new HpkeSuite(kem, kdf, aead);
        SignatureAlgorithm = signatureAlgorithm;
        IsProductionCandidate = isProductionCandidate;
    }

    public static MlsCipherSuite FromId(ushort id, bool allowControlSuites = false)
    {
        if (id == (ushort)MlsCipherSuiteId.PqHybrid0x0020)
            return PqHybrid0x0020;

        if (allowControlSuites)
        {
            if (id == (ushort)MlsCipherSuiteId.ClassicalControl0x0001)
                return ClassicalControl0x0001;
            if (id == (ushort)MlsCipherSuiteId.ChaChaControl0x0003)
                return ChaChaControl0x0003;
        }

        throw new InvalidDataException($"Unsupported or disallowed MLS cipher suite: 0x{id:x4}");
    }

    public byte[] Hash(ReadOnlySpan<byte> data)
    {
        return HashAlgorithm == HashAlgorithmName.SHA384
            ? SHA384.HashData(data)
            : SHA256.HashData(data);
    }

    public byte[] Hmac(ReadOnlySpan<byte> key, ReadOnlySpan<byte> data)
    {
        return HashAlgorithm == HashAlgorithmName.SHA384
            ? HMACSHA384.HashData(key, data)
            : HMACSHA256.HashData(key, data);
    }

    public byte[] HkdfExtract(ReadOnlySpan<byte> salt, ReadOnlySpan<byte> ikm)
    {
        return HKDF.Extract(HashAlgorithm, ikm.ToArray(), salt.ToArray());
    }

    public byte[] HkdfExpand(ReadOnlySpan<byte> prk, ReadOnlySpan<byte> info, int length)
    {
        byte[] output = new byte[length];
        HKDF.Expand(HashAlgorithm, prk, output, info);
        return output;
    }

    public byte[] RefHash(string label, ReadOnlySpan<byte> value)
    {
        using var writer = new TlsWriter(64 + value.Length);
        writer.WriteVector(System.Text.Encoding.UTF8.GetBytes(label));
        writer.WriteVector(value);
        return Hash(writer.WrittenSpan);
    }

    public byte[] ExpandWithLabel(ReadOnlySpan<byte> secret, string label, ReadOnlySpan<byte> context, int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(length);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(length, 255 * HashSize);
        if (secret.Length != HashSize)
            throw new ArgumentException($"Expected a {HashSize}-byte KDF secret, got {secret.Length}.", nameof(secret));

        byte[] labelBytes = System.Text.Encoding.UTF8.GetBytes("MLS 1.0 " + label);
        using var writer = new TlsWriter(16 + labelBytes.Length + context.Length);
        writer.WriteUint16(checked((ushort)length));
        writer.WriteVector(labelBytes);
        writer.WriteVector(context);
        return HkdfExpand(secret, writer.WrittenSpan, length);
    }

    public byte[] DeriveSecret(ReadOnlySpan<byte> secret, string label) =>
        ExpandWithLabel(secret, label, [], HashSize);

    public byte[] DeriveTreeSecret(ReadOnlySpan<byte> secret, string label, uint generation, int length)
    {
        Span<byte> context = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(context, generation);
        return ExpandWithLabel(secret, label, context, length);
    }

    public static byte[] EncodeLabeledContent(string label, ReadOnlySpan<byte> content)
    {
        byte[] labelBytes = System.Text.Encoding.UTF8.GetBytes("MLS 1.0 " + label);
        using var writer = new TlsWriter(16 + labelBytes.Length + content.Length);
        writer.WriteVector(labelBytes);
        writer.WriteVector(content);
        return writer.ToArray();
    }

    public byte[] SignWithLabel(ReadOnlySpan<byte> privateKey, string label, ReadOnlySpan<byte> content)
    {
        byte[] tbs = EncodeLabeledContent(label, content);
        try
        {
            return SignaturePrimitives.Sign(SignatureAlgorithm, privateKey, tbs);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tbs);
        }
    }

    public bool VerifyWithLabel(
        ReadOnlySpan<byte> publicKey,
        string label,
        ReadOnlySpan<byte> content,
        ReadOnlySpan<byte> signature)
    {
        byte[] tbs = EncodeLabeledContent(label, content);
        try
        {
            return SignaturePrimitives.Verify(SignatureAlgorithm, publicKey, tbs, signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tbs);
        }
    }

    public (byte[] KemOutput, byte[] Ciphertext) EncryptWithLabel(
        ReadOnlySpan<byte> publicKey,
        string label,
        ReadOnlySpan<byte> context,
        ReadOnlySpan<byte> plaintext)
    {
        byte[] info = EncodeLabeledContent(label, context);
        try
        {
            return Hpke.SealBase(publicKey, info, [], plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(info);
        }
    }

    public byte[] DecryptWithLabel(
        ReadOnlySpan<byte> privateKey,
        ReadOnlySpan<byte> kemOutput,
        string label,
        ReadOnlySpan<byte> context,
        ReadOnlySpan<byte> ciphertext)
    {
        byte[] info = EncodeLabeledContent(label, context);
        try
        {
            return Hpke.OpenBase(kemOutput, privateKey, info, [], ciphertext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(info);
        }
    }
}
