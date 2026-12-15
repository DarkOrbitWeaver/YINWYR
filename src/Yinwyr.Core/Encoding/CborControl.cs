using System.Security.Cryptography;
using Yinwyr.Core.Crypto;

namespace Yinwyr.Core.Encoding;

// COSE_Sign1 (RFC 9052 / RFC 9964 ML-DSA-44) using deterministic CBOR.
public static class CoseControl
{
    public const int MaxNestingDepth = 8;
    public const int AlgMlDsa44 = -48; // RFC 9964
    private const ulong CoseSign1Tag = 18;

    private const int HeaderAlg = 1;
    private const int HeaderCrit = 2;
    private const int HeaderPurpose = -65537;
    private const int HeaderVersion = -65538;

    public static byte[] Sign(
        ReadOnlySpan<byte> mlDsa44PrivateSeed,
        int purpose,
        int schemaVersion,
        ReadOnlySpan<byte> payload,
        ReadOnlySpan<byte> externalAad = default)
    {
        byte[] protectedHeader = EncodeProtectedHeader(purpose, schemaVersion);
        byte[] sigStructure = EncodeSigStructure(protectedHeader, externalAad, payload);
        byte[] signature;
        try
        {
            // RFC 9964 binds COSE ML-DSA-44 with empty FIPS 204 context.
            signature = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, mlDsa44PrivateSeed, sigStructure);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sigStructure);
        }

        using var writer = new CborCanonicalWriter();
        writer.WriteTag(CoseSign1Tag);
        writer.WriteArrayHeader(4);
        writer.WriteBytes(protectedHeader);
        writer.WriteMapHeader(0);
        writer.WriteBytes(payload);
        writer.WriteBytes(signature);
        return writer.ToArray();
    }

    public static bool TryVerifyAndUnwrap(
        ReadOnlySpan<byte> coseBytes,
        ReadOnlySpan<byte> mlDsa44PublicKey,
        int expectedPurpose,
        int expectedMinVersion,
        out int schemaVersion,
        out byte[] payload,
        ReadOnlySpan<byte> externalAad = default)
    {
        schemaVersion = 0;
        payload = [];

        if (coseBytes.Length is < 64 or > 131_072)
            return false;

        try
        {
            var reader = new CborCanonicalReader(coseBytes);
            if (reader.ReadTag() != CoseSign1Tag)
                return false;

            if (reader.ReadArrayHeader() != 4)
                return false;

            byte[] protectedHeader = reader.ReadBytes(512).ToArray();
            if (!TryParseProtectedHeader(protectedHeader, out int alg, out int purpose, out int version))
                return false;

            if (alg != AlgMlDsa44 || purpose != expectedPurpose || version < expectedMinVersion)
                return false;

            // Unprotected headers must be empty so unsigned parameters cannot alter semantics.
            if (reader.ReadMapHeader() != 0)
                return false;

            byte[] rawPayload = reader.ReadBytes(65_536).ToArray();
            byte[] signature = reader.ReadBytes(SignaturePrimitives.MlDsa44SignatureSize).ToArray();
            reader.EnsureConsumed();

            if (signature.Length != SignaturePrimitives.MlDsa44SignatureSize)
                return false;

            byte[] sigStructure = EncodeSigStructure(protectedHeader, externalAad, rawPayload);
            try
            {
                if (!SignaturePrimitives.Verify(SignatureAlgorithmKind.MlDsa44, mlDsa44PublicKey, sigStructure, signature))
                    return false;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(sigStructure);
            }

            schemaVersion = version;
            payload = rawPayload;
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    public static bool TryExtractUnverifiedPayload(
        ReadOnlySpan<byte> coseBytes,
        out int purpose,
        out int schemaVersion,
        out byte[] payload,
        out byte[] protectedHeader)
    {
        purpose = 0;
        schemaVersion = 0;
        payload = [];
        protectedHeader = [];

        if (coseBytes.Length is < 64 or > 131_072)
            return false;

        try
        {
            var reader = new CborCanonicalReader(coseBytes);
            if (reader.ReadTag() != CoseSign1Tag)
                return false;
            if (reader.ReadArrayHeader() != 4)
                return false;

            protectedHeader = reader.ReadBytes(512).ToArray();
            if (!TryParseProtectedHeader(protectedHeader, out int alg, out purpose, out schemaVersion) || alg != AlgMlDsa44)
                return false;

            if (reader.ReadMapHeader() != 0)
                return false;

            payload = reader.ReadBytes(65_536).ToArray();
            _ = reader.ReadBytes(SignaturePrimitives.MlDsa44SignatureSize);
            reader.EnsureConsumed();
            return true;
        }
        catch (InvalidDataException)
        {
            return false;
        }
        catch (OverflowException)
        {
            return false;
        }
    }

    private static byte[] EncodeProtectedHeader(int purpose, int schemaVersion)
    {
        using var critWriter = new CborCanonicalWriter();
        critWriter.WriteArrayHeader(2);
        critWriter.WriteInt(HeaderPurpose);
        critWriter.WriteInt(HeaderVersion);

        using var writer = new CborCanonicalWriter();
        writer.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(HeaderAlg), CborCanonicalWriter.EncodeInt(AlgMlDsa44)),
            (CborCanonicalWriter.EncodeInt(HeaderCrit), critWriter.ToArray()),
            (CborCanonicalWriter.EncodeInt(HeaderPurpose), CborCanonicalWriter.EncodeInt(purpose)),
            (CborCanonicalWriter.EncodeInt(HeaderVersion), CborCanonicalWriter.EncodeInt(schemaVersion)),
        ]);
        return writer.ToArray();
    }

    private static bool TryParseProtectedHeader(ReadOnlySpan<byte> bytes, out int alg, out int purpose, out int version)
    {
        alg = 0;
        purpose = 0;
        version = 0;

        if (bytes.Length is 0 or > 512)
            return false;

        var reader = new CborCanonicalReader(bytes);
        int count = reader.ReadMapHeader(16);

        bool sawAlg = false, sawCrit = false, sawPurpose = false, sawVersion = false;
        byte[]? prevKeyBytes = null;

        for (int i = 0; i < count; i++)
        {
            var keyBytes = reader.ReadEncodedMapKeyAndAdvance(out long keyLong);
            if (prevKeyBytes is not null && CborCanonicalWriter.CompareCanonicalBytes(prevKeyBytes, keyBytes) >= 0)
                return false; // Non-canonical order or duplicate key
            prevKeyBytes = keyBytes.ToArray();

            switch (keyLong)
            {
                case HeaderAlg:
                    alg = reader.ReadInt32();
                    sawAlg = true;
                    break;
                case HeaderCrit:
                    int critLen = reader.ReadArrayHeader(16);
                    if (critLen == 0) return false;
                    for (int j = 0; j < critLen; j++)
                    {
                        int critKey = reader.ReadInt32();
                        if (critKey != HeaderPurpose && critKey != HeaderVersion)
                            return false;
                    }
                    sawCrit = true;
                    break;
                case HeaderPurpose:
                    purpose = reader.ReadInt32();
                    sawPurpose = true;
                    break;
                case HeaderVersion:
                    version = reader.ReadInt32();
                    sawVersion = true;
                    break;
                default:
                    return false;
            }
        }

        reader.EnsureConsumed();
        return sawAlg && sawCrit && sawPurpose && sawVersion;
    }

    private static byte[] EncodeSigStructure(
        ReadOnlySpan<byte> protectedHeader,
        ReadOnlySpan<byte> externalAad,
        ReadOnlySpan<byte> payload)
    {
        using var writer = new CborCanonicalWriter();
        writer.WriteArrayHeader(4);
        writer.WriteText("Signature1");
        writer.WriteBytes(protectedHeader);
        writer.WriteBytes(externalAad);
        writer.WriteBytes(payload);
        return writer.ToArray();
    }
}
