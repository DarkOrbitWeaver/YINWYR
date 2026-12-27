using System.Buffers.Binary;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Digests;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Security;

namespace Yinwyr.Core.Crypto;

public enum HpkeKemId : ushort
{
    DhkemX25519HkdfSha256 = 0x0020,
    MlKem768X25519 = 0x647a
}

public enum HpkeKdfId : ushort
{
    HkdfSha256 = 0x0001,
    HkdfSha384 = 0x0002
}

public enum HpkeAeadId : ushort
{
    Aes128Gcm = 0x0001,
    ChaCha20Poly1305 = 0x0003
}

public sealed class HpkeSuite
{
    private readonly byte[] suiteId;

    public HpkeKemId Kem { get; }
    public HpkeKdfId Kdf { get; }
    public HpkeAeadId Aead { get; }

    public int Nsecret { get; }
    public int Nenc { get; }
    public int Npk { get; }
    public int Nsk { get; }
    public int Nh { get; }
    public int Nk { get; }
    public int Nn { get; }
    public int Nt => 16;

    public HpkeSuite(HpkeKemId kem, HpkeKdfId kdf, HpkeAeadId aead)
    {
        Kem = kem;
        Kdf = kdf;
        Aead = aead;

        switch (kem)
        {
            case HpkeKemId.DhkemX25519HkdfSha256:
                Nsecret = 32;
                Nenc = 32;
                Npk = 32;
                Nsk = 32;
                break;
            case HpkeKemId.MlKem768X25519:
                Nsecret = 32;
                Nenc = 1120;
                Npk = 1216;
                Nsk = 32;
                break;
            default:
                throw new NotSupportedException($"Unsupported HPKE KEM: 0x{(ushort)kem:x4}");
        }

        Nh = kdf switch
        {
            HpkeKdfId.HkdfSha256 => 32,
            HpkeKdfId.HkdfSha384 => 48,
            _ => throw new NotSupportedException($"Unsupported HPKE KDF: 0x{(ushort)kdf:x4}")
        };

        Nk = aead switch
        {
            HpkeAeadId.Aes128Gcm => 16,
            HpkeAeadId.ChaCha20Poly1305 => 32,
            _ => throw new NotSupportedException($"Unsupported HPKE AEAD: 0x{(ushort)aead:x4}")
        };

        Nn = 12;

        suiteId = new byte[10];
        "HPKE"u8.CopyTo(suiteId);
        BinaryPrimitives.WriteUInt16BigEndian(suiteId.AsSpan(4), (ushort)kem);
        BinaryPrimitives.WriteUInt16BigEndian(suiteId.AsSpan(6), (ushort)kdf);
        BinaryPrimitives.WriteUInt16BigEndian(suiteId.AsSpan(8), (ushort)aead);
    }

    private byte[] KemSuiteId()
    {
        byte[] id = new byte[5];
        "KEM"u8.CopyTo(id);
        BinaryPrimitives.WriteUInt16BigEndian(id.AsSpan(3), (ushort)Kem);
        return id;
    }

    public (byte[] PrivateKey, byte[] PublicKey) GenerateKeyPair()
    {
        byte[] ikm = RandomNumberGenerator.GetBytes(Nsk);
        try
        {
            return DeriveKeyPair(ikm);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ikm);
        }
    }

    public (byte[] PrivateKey, byte[] PublicKey) DeriveKeyPair(ReadOnlySpan<byte> ikm)
    {
        if (Kem == HpkeKemId.DhkemX25519HkdfSha256)
        {
            byte[] kemSuite = KemSuiteId();
            byte[] prk = LabeledExtract(HashAlgorithmName.SHA256, kemSuite, [], "dkp_prk"u8, ikm);
            try
            {
                byte[] sk = LabeledExpand(HashAlgorithmName.SHA256, kemSuite, prk, "sk"u8, [], 32);
                byte[] pk = DeriveX25519Public(sk);
                return (sk, pk);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(prk);
            }
        }

        // MLKEM768-X25519: draft-ietf-hpke-pq-05
        byte[] seed = DeriveHybridSeed(ikm);
        byte[] hybridPk = DeriveHybridPublicKey(seed);
        return (seed, hybridPk);
    }

    public byte[] DerivePublicKey(ReadOnlySpan<byte> privateKey)
    {
        if (privateKey.Length != Nsk)
            throw new CryptographicException($"Invalid KEM private key length: expected {Nsk}, got {privateKey.Length}.");

        return Kem switch
        {
            HpkeKemId.DhkemX25519HkdfSha256 => DeriveX25519Public(privateKey),
            HpkeKemId.MlKem768X25519 => DeriveHybridPublicKey(privateKey),
            _ => throw new NotSupportedException()
        };
    }

    public (byte[] Enc, byte[] Ciphertext) SealBase(
        ReadOnlySpan<byte> recipientPublicKey,
        ReadOnlySpan<byte> info,
        ReadOnlySpan<byte> aad,
        ReadOnlySpan<byte> plaintext)
    {
        var (enc, sharedSecret) = Encap(recipientPublicKey);
        try
        {
            var (key, nonce, _) = KeyScheduleBase(sharedSecret, info, exportOnly: false);
            try
            {
                byte[] ciphertext = AeadSeal(key, nonce, aad, plaintext);
                return (enc, ciphertext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(nonce);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sharedSecret);
        }
    }

    public byte[] OpenBase(
        ReadOnlySpan<byte> enc,
        ReadOnlySpan<byte> recipientPrivateKey,
        ReadOnlySpan<byte> info,
        ReadOnlySpan<byte> aad,
        ReadOnlySpan<byte> ciphertext)
    {
        byte[] sharedSecret = Decap(enc, recipientPrivateKey);
        try
        {
            var (key, nonce, _) = KeyScheduleBase(sharedSecret, info, exportOnly: false);
            try
            {
                return AeadOpen(key, nonce, aad, ciphertext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(nonce);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(sharedSecret);
        }
    }

    public (byte[] Enc, byte[] SharedSecret) Encap(ReadOnlySpan<byte> recipientPublicKey)
    {
        if (recipientPublicKey.Length != Npk)
            throw new CryptographicException($"Invalid KEM public key length: expected {Npk}.");

        if (Kem == HpkeKemId.DhkemX25519HkdfSha256)
        {
            byte[] ephPriv = RandomNumberGenerator.GetBytes(32);
            try
            {
                byte[] enc = DeriveX25519Public(ephPriv);
                byte[] shared = X25519KemShared(ephPriv, recipientPublicKey, enc, recipientPublicKey);
                return (enc, shared);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(ephPriv);
            }
        }

        // Hybrid MLKEM768-X25519
        byte[] mlCt;
        byte[] mlSs;
        if (MLKem.IsSupported)
        {
            using var ml = MLKem.ImportEncapsulationKey(MLKemAlgorithm.MLKem768, recipientPublicKey[..1184]);
            ml.Encapsulate(out mlCt, out mlSs);
        }
        else
        {
            var bcPub = MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, recipientPublicKey[..1184].ToArray());
            var encapsulator = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
            encapsulator.Init(new ParametersWithRandom(bcPub, new SecureRandom()));
            mlCt = new byte[encapsulator.EncapsulationLength];
            mlSs = new byte[encapsulator.SecretLength];
            encapsulator.Encapsulate(mlCt, 0, mlCt.Length, mlSs, 0, mlSs.Length);
        }

        byte[] xEph = RandomNumberGenerator.GetBytes(32);
        byte[] dh = new byte[32];
        try
        {
            var xPriv = new X25519PrivateKeyParameters(xEph, 0);
            byte[] xPub = xPriv.GeneratePublicKey().GetEncoded();
            xPriv.GenerateSecret(new X25519PublicKeyParameters(recipientPublicKey[1184..].ToArray(), 0), dh, 0);

            byte[] enc = new byte[Nenc];
            mlCt.CopyTo(enc, 0);
            xPub.CopyTo(enc, 1088);

            byte[] ss = HybridCombine(mlSs, dh, xPub, recipientPublicKey[1184..]);
            return (enc, ss);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(mlSs);
            CryptographicOperations.ZeroMemory(xEph);
            CryptographicOperations.ZeroMemory(dh);
        }
    }

    public byte[] Decap(ReadOnlySpan<byte> enc, ReadOnlySpan<byte> recipientPrivateKey)
    {
        if (enc.Length != Nenc)
            throw new CryptographicException($"Invalid KEM encapsulation length: expected {Nenc}.");
        if (recipientPrivateKey.Length != Nsk)
            throw new CryptographicException($"Invalid KEM private key length: expected {Nsk}.");

        if (Kem == HpkeKemId.DhkemX25519HkdfSha256)
        {
            byte[] recipientPub = DeriveX25519Public(recipientPrivateKey);
            return X25519KemShared(recipientPrivateKey, enc, enc, recipientPub);
        }

        byte[] expanded = ComputeShake256(recipientPrivateKey, 96);
        byte[]? mlSs = null;
        byte[] dh = new byte[32];
        try
        {
            if (MLKem.IsSupported)
            {
                using var ml = MLKem.ImportPrivateSeed(MLKemAlgorithm.MLKem768, expanded.AsSpan(0, 64));
                mlSs = ml.Decapsulate(enc[..1088].ToArray());
            }
            else
            {
                var bcPriv = MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, expanded[..64]);
                var decapsulator = new MLKemDecapsulator(MLKemParameters.ml_kem_768);
                decapsulator.Init(bcPriv);
                mlSs = new byte[decapsulator.SecretLength];
                decapsulator.Decapsulate(enc[..1088].ToArray(), 0, 1088, mlSs, 0, mlSs.Length);
            }

            var xPriv = new X25519PrivateKeyParameters(expanded, 64);
            byte[] xPub = xPriv.GeneratePublicKey().GetEncoded();
            xPriv.GenerateSecret(new X25519PublicKeyParameters(enc[1088..].ToArray(), 0), dh, 0);

            return HybridCombine(mlSs, dh, enc[1088..], xPub);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expanded);
            if (mlSs is not null) CryptographicOperations.ZeroMemory(mlSs);
            CryptographicOperations.ZeroMemory(dh);
        }
    }

    public (byte[] Key, byte[] BaseNonce, byte[] ExporterSecret) KeyScheduleBase(
        ReadOnlySpan<byte> sharedSecret,
        ReadOnlySpan<byte> info,
        bool exportOnly = true)
    {
        HashAlgorithmName hash = KdfHash();
        byte[] pskIdHash = LabeledExtract(hash, suiteId, [], "psk_id_hash"u8, []);
        byte[] infoHash = LabeledExtract(hash, suiteId, [], "info_hash"u8, info);
        byte[] context = new byte[1 + Nh + Nh];
        context[0] = 0; // mode_base
        pskIdHash.CopyTo(context, 1);
        infoHash.CopyTo(context, 1 + Nh);

        byte[] secret = LabeledExtract(hash, suiteId, sharedSecret, "secret"u8, []);
        try
        {
            byte[] key = LabeledExpand(hash, suiteId, secret, "key"u8, context, Nk);
            byte[] baseNonce = LabeledExpand(hash, suiteId, secret, "base_nonce"u8, context, Nn);
            byte[] exporter = exportOnly
                ? LabeledExpand(hash, suiteId, secret, "exp"u8, context, Nh)
                : [];
            return (key, baseNonce, exporter);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    public byte[] ExportSecret(ReadOnlySpan<byte> exporterSecret, ReadOnlySpan<byte> exporterContext, int length)
    {
        return LabeledExpand(KdfHash(), suiteId, exporterSecret, "sec"u8, exporterContext, length);
    }

    public byte[] AeadSeal(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> aad,
        ReadOnlySpan<byte> plaintext)
    {
        if (key.Length != Nk || nonce.Length != Nn)
            throw new CryptographicException("Invalid AEAD key or nonce length.");

        byte[] ciphertext = new byte[checked(plaintext.Length + Nt)];
        if (Aead == HpkeAeadId.Aes128Gcm)
        {
            using var aes = new AesGcm(key, Nt);
            aes.Encrypt(nonce, plaintext, ciphertext.AsSpan(0, plaintext.Length), ciphertext.AsSpan(plaintext.Length), aad);
        }
        else
        {
            using var chacha = new ChaCha20Poly1305(key);
            chacha.Encrypt(nonce, plaintext, ciphertext.AsSpan(0, plaintext.Length), ciphertext.AsSpan(plaintext.Length), aad);
        }
        return ciphertext;
    }

    public byte[] AeadOpen(
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> aad,
        ReadOnlySpan<byte> ciphertext)
    {
        if (key.Length != Nk || nonce.Length != Nn || ciphertext.Length < Nt)
            throw new CryptographicException("Invalid AEAD input lengths.");

        int plainLen = ciphertext.Length - Nt;
        byte[] plaintext = new byte[plainLen];
        try
        {
            if (Aead == HpkeAeadId.Aes128Gcm)
            {
                using var aes = new AesGcm(key, Nt);
                aes.Decrypt(nonce, ciphertext[..plainLen], ciphertext[plainLen..], plaintext, aad);
            }
            else
            {
                using var chacha = new ChaCha20Poly1305(key);
                chacha.Decrypt(nonce, ciphertext[..plainLen], ciphertext[plainLen..], plaintext, aad);
            }
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }

    private HashAlgorithmName KdfHash() => Kdf switch
    {
        HpkeKdfId.HkdfSha256 => HashAlgorithmName.SHA256,
        HpkeKdfId.HkdfSha384 => HashAlgorithmName.SHA384,
        _ => throw new NotSupportedException()
    };

    private static byte[] DeriveX25519Public(ReadOnlySpan<byte> privateKey)
    {
        byte[] copy = privateKey.ToArray();
        try
        {
            return new X25519PrivateKeyParameters(copy, 0).GeneratePublicKey().GetEncoded();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    private byte[] X25519KemShared(
        ReadOnlySpan<byte> privateKey,
        ReadOnlySpan<byte> peerPublicKey,
        ReadOnlySpan<byte> enc,
        ReadOnlySpan<byte> recipientPublicKey)
    {
        if (privateKey.Length != 32 || peerPublicKey.Length != 32 || enc.Length != 32 || recipientPublicKey.Length != 32)
            throw new CryptographicException("Invalid X25519 key length.");

        byte[] privCopy = privateKey.ToArray();
        byte[] dh = new byte[32];
        byte[] kemContext = new byte[64];
        enc.CopyTo(kemContext);
        recipientPublicKey.CopyTo(kemContext.AsSpan(32));

        try
        {
            var xPriv = new X25519PrivateKeyParameters(privCopy, 0);
            xPriv.GenerateSecret(new X25519PublicKeyParameters(peerPublicKey.ToArray(), 0), dh, 0);

            // Reject RFC 7748 all-zero shared secret from low-order points.
            if (CryptographicOperations.FixedTimeEquals(dh, stackalloc byte[32]))
                throw new CryptographicException("X25519 low-order point rejected.");

            byte[] kemSuite = KemSuiteId();
            byte[] prk = LabeledExtract(HashAlgorithmName.SHA256, kemSuite, [], "eae_prk"u8, dh);
            try
            {
                return LabeledExpand(HashAlgorithmName.SHA256, kemSuite, prk, "shared_secret"u8, kemContext, 32);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(prk);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privCopy);
            CryptographicOperations.ZeroMemory(dh);
        }
    }

    private static byte[] DeriveHybridSeed(ReadOnlySpan<byte> ikm)
    {
        ReadOnlySpan<byte> label = "DeriveKeyPair"u8;
        byte[] input = new byte[ikm.Length + 7 + 5 + 2 + label.Length + 2];
        int offset = 0;
        ikm.CopyTo(input.AsSpan(offset));
        offset += ikm.Length;
        "HPKE-v1"u8.CopyTo(input.AsSpan(offset));
        offset += 7;
        "KEM"u8.CopyTo(input.AsSpan(offset));
        offset += 3;
        input[offset++] = 0x64;
        input[offset++] = 0x7a;
        BinaryPrimitives.WriteUInt16BigEndian(input.AsSpan(offset), (ushort)label.Length);
        offset += 2;
        label.CopyTo(input.AsSpan(offset));
        offset += label.Length;
        BinaryPrimitives.WriteUInt16BigEndian(input.AsSpan(offset), 32);

        try
        {
            return ComputeShake256(input, 32);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }

    private static byte[] DeriveHybridPublicKey(ReadOnlySpan<byte> seed)
    {
        byte[] expanded = ComputeShake256(seed, 96);
        try
        {
            byte[] mlPk;
            if (MLKem.IsSupported)
            {
                using var ml = MLKem.ImportPrivateSeed(MLKemAlgorithm.MLKem768, expanded.AsSpan(0, 64));
                mlPk = ml.ExportEncapsulationKey();
            }
            else
            {
                var bcPriv = MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, expanded[..64]);
                mlPk = bcPriv.GetPublicKeyEncoded();
            }

            var xPriv = new X25519PrivateKeyParameters(expanded, 64);
            byte[] xPk = xPriv.GeneratePublicKey().GetEncoded();

            byte[] combined = new byte[1216];
            mlPk.CopyTo(combined, 0);
            xPk.CopyTo(combined, 1184);
            return combined;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expanded);
        }
    }

    private static byte[] HybridCombine(
        ReadOnlySpan<byte> pqShared,
        ReadOnlySpan<byte> dhShared,
        ReadOnlySpan<byte> ephemeralX25519,
        ReadOnlySpan<byte> recipientX25519)
    {
        Span<byte> input = stackalloc byte[134];
        pqShared.CopyTo(input);
        dhShared.CopyTo(input[32..]);
        ephemeralX25519.CopyTo(input[64..]);
        recipientX25519.CopyTo(input[96..]);
        input[128] = 0x5c;
        input[129] = 0x2e;
        input[130] = 0x2f;
        input[131] = 0x2f;
        input[132] = 0x5e;
        input[133] = 0x5c;
        try
        {
            return ComputeSha3_256(input);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }

    // Android's .NET runtime lacks OS Shake256 and SHA3-256, so fall back to BouncyCastle.
    internal static byte[] ComputeShake256(ReadOnlySpan<byte> input, int outputLength)
    {
        if (Shake256.IsSupported)
            return Shake256.HashData(input, outputLength);
        var digest = new ShakeDigest(256);
        digest.BlockUpdate(input);
        byte[] output = new byte[outputLength];
        digest.OutputFinal(output, 0, outputLength);
        return output;
    }

    internal static byte[] ComputeSha3_256(ReadOnlySpan<byte> input)
    {
        if (SHA3_256.IsSupported)
            return SHA3_256.HashData(input);
        var digest = new Sha3Digest(256);
        digest.BlockUpdate(input);
        byte[] output = new byte[32];
        digest.DoFinal(output, 0);
        return output;
    }

    private static byte[] LabeledExtract(
        HashAlgorithmName hash,
        ReadOnlySpan<byte> suite,
        ReadOnlySpan<byte> salt,
        ReadOnlySpan<byte> label,
        ReadOnlySpan<byte> ikm)
    {
        byte[] labeled = new byte[7 + suite.Length + label.Length + ikm.Length];
        "HPKE-v1"u8.CopyTo(labeled);
        suite.CopyTo(labeled.AsSpan(7));
        label.CopyTo(labeled.AsSpan(7 + suite.Length));
        ikm.CopyTo(labeled.AsSpan(7 + suite.Length + label.Length));
        try
        {
            return HKDF.Extract(hash, labeled, salt.ToArray());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(labeled);
        }
    }

    private static byte[] LabeledExpand(
        HashAlgorithmName hash,
        ReadOnlySpan<byte> suite,
        ReadOnlySpan<byte> prk,
        ReadOnlySpan<byte> label,
        ReadOnlySpan<byte> info,
        int length)
    {
        byte[] labeledInfo = new byte[2 + 7 + suite.Length + label.Length + info.Length];
        BinaryPrimitives.WriteUInt16BigEndian(labeledInfo, checked((ushort)length));
        "HPKE-v1"u8.CopyTo(labeledInfo.AsSpan(2));
        suite.CopyTo(labeledInfo.AsSpan(9));
        label.CopyTo(labeledInfo.AsSpan(9 + suite.Length));
        info.CopyTo(labeledInfo.AsSpan(9 + suite.Length + label.Length));
        byte[] output = new byte[length];
        try
        {
            HKDF.Expand(hash, prk, output, labeledInfo);
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(labeledInfo);
        }
    }
}
