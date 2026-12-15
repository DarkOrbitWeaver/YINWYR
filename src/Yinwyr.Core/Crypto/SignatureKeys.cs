using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;

namespace Yinwyr.Core.Crypto;

public enum SignatureAlgorithmKind : ushort
{
    Ed25519 = 0x0807,
    MlDsa44 = 0x0904,
    EcdsaP256Sha256 = 0x0403
}

public static class SignaturePrimitives
{
    public const int Ed25519KeySize = 32;
    public const int Ed25519SignatureSize = 64;

    public const int MlDsa44SeedSize = 32;
    public const int MlDsa44PublicKeySize = 1312;
    public const int MlDsa44SignatureSize = 2420;

    public static (byte[] PrivateSeed, byte[] PublicKey) Generate(SignatureAlgorithmKind kind)
    {
        return kind switch
        {
            SignatureAlgorithmKind.Ed25519 => GenerateEd25519(),
            SignatureAlgorithmKind.MlDsa44 => GenerateMlDsa44(),
            _ => throw new NotSupportedException($"Unsupported signature algorithm: {kind}")
        };
    }

    public static byte[] DerivePublicKey(SignatureAlgorithmKind kind, ReadOnlySpan<byte> privateKey)
    {
        return kind switch
        {
            SignatureAlgorithmKind.Ed25519 => DeriveEd25519Public(privateKey),
            SignatureAlgorithmKind.MlDsa44 => DeriveMlDsa44Public(privateKey),
            _ => throw new NotSupportedException($"Unsupported signature algorithm: {kind}")
        };
    }

    public static byte[] Sign(
        SignatureAlgorithmKind kind,
        ReadOnlySpan<byte> privateKey,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> context = default)
    {
        return kind switch
        {
            SignatureAlgorithmKind.Ed25519 => SignEd25519(privateKey, message),
            SignatureAlgorithmKind.MlDsa44 => SignMlDsa44(privateKey, message, context),
            _ => throw new NotSupportedException($"Unsupported signature algorithm: {kind}")
        };
    }

    public static bool Verify(
        SignatureAlgorithmKind kind,
        ReadOnlySpan<byte> publicKey,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> signature,
        ReadOnlySpan<byte> context = default)
    {
        return kind switch
        {
            SignatureAlgorithmKind.Ed25519 => VerifyEd25519(publicKey, message, signature),
            SignatureAlgorithmKind.MlDsa44 => VerifyMlDsa44(publicKey, message, signature, context),
            _ => false
        };
    }

    private static (byte[], byte[]) GenerateEd25519()
    {
        byte[] priv = RandomNumberGenerator.GetBytes(Ed25519KeySize);
        var key = new Ed25519PrivateKeyParameters(priv, 0);
        return (priv, key.GeneratePublicKey().GetEncoded());
    }

    private static byte[] DeriveEd25519Public(ReadOnlySpan<byte> privateKey)
    {
        if (privateKey.Length != Ed25519KeySize)
            throw new CryptographicException("Ed25519 private key must be 32 bytes.");

        byte[] copy = privateKey.ToArray();
        try
        {
            return new Ed25519PrivateKeyParameters(copy, 0).GeneratePublicKey().GetEncoded();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(copy);
        }
    }

    private static byte[] SignEd25519(ReadOnlySpan<byte> privateKey, ReadOnlySpan<byte> message)
    {
        if (privateKey.Length != Ed25519KeySize)
            throw new CryptographicException("Ed25519 private key must be 32 bytes.");

        byte[] privCopy = privateKey.ToArray();
        byte[] msgCopy = message.ToArray();
        try
        {
            var signer = new Ed25519Signer();
            signer.Init(true, new Ed25519PrivateKeyParameters(privCopy, 0));
            signer.BlockUpdate(msgCopy, 0, msgCopy.Length);
            return signer.GenerateSignature();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privCopy);
        }
    }

    private static bool VerifyEd25519(
        ReadOnlySpan<byte> publicKey,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> signature)
    {
        if (publicKey.Length != Ed25519KeySize || signature.Length != Ed25519SignatureSize)
            return false;

        try
        {
            var verifier = new Ed25519Signer();
            verifier.Init(false, new Ed25519PublicKeyParameters(publicKey.ToArray(), 0));
            byte[] msgCopy = message.ToArray();
            verifier.BlockUpdate(msgCopy, 0, msgCopy.Length);
            return verifier.VerifySignature(signature.ToArray());
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static (byte[], byte[]) GenerateMlDsa44()
    {
        byte[] seed = RandomNumberGenerator.GetBytes(MlDsa44SeedSize);
        return (seed, DeriveMlDsa44Public(seed));
    }

    private static byte[] DeriveMlDsa44Public(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != MlDsa44SeedSize)
            throw new CryptographicException("ML-DSA-44 seed must be 32 bytes.");

        byte[] seedCopy = seed.ToArray();
        try
        {
#pragma warning disable SYSLIB5006
            if (MLDsa.IsSupported)
            {
                using var native = MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa44, seedCopy);
                return native.ExportMLDsaPublicKey();
            }
#pragma warning restore SYSLIB5006

            var parameters = MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_44, seedCopy);
            return parameters.GetPublicKeyEncoded();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seedCopy);
        }
    }

    private static byte[] SignMlDsa44(
        ReadOnlySpan<byte> seed,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> context)
    {
        if (seed.Length != MlDsa44SeedSize)
            throw new CryptographicException("ML-DSA-44 seed must be 32 bytes.");

        byte[] seedCopy = seed.ToArray();
        try
        {
#pragma warning disable SYSLIB5006
            if (MLDsa.IsSupported)
            {
                using var native = MLDsa.ImportMLDsaPrivateSeed(MLDsaAlgorithm.MLDsa44, seedCopy);
                return native.SignData(message.ToArray(), context.ToArray());
            }
#pragma warning restore SYSLIB5006

            var keyParams = MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_44, seedCopy);
            var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_44, deterministic: false);
            var cipherParams = context.IsEmpty
                ? (Org.BouncyCastle.Crypto.ICipherParameters)new ParametersWithRandom(keyParams, new SecureRandom())
                : new ParametersWithRandom(new ParametersWithContext(keyParams, context.ToArray()), new SecureRandom());
            signer.Init(true, cipherParams);
            byte[] msgCopy = message.ToArray();
            signer.BlockUpdate(msgCopy, 0, msgCopy.Length);
            return signer.GenerateSignature();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seedCopy);
        }
    }

    private static bool VerifyMlDsa44(
        ReadOnlySpan<byte> publicKey,
        ReadOnlySpan<byte> message,
        ReadOnlySpan<byte> signature,
        ReadOnlySpan<byte> context)
    {
        if (publicKey.Length != MlDsa44PublicKeySize || signature.Length != MlDsa44SignatureSize)
            return false;

        if (context.Length > 255)
            return false;

        try
        {
#pragma warning disable SYSLIB5006
            if (MLDsa.IsSupported)
            {
                using var native = MLDsa.ImportMLDsaPublicKey(MLDsaAlgorithm.MLDsa44, publicKey);
                return native.VerifyData(message, signature, context);
            }
#pragma warning restore SYSLIB5006

            var pubParams = MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_44, publicKey.ToArray());
            var verifier = new MLDsaSigner(MLDsaParameters.ml_dsa_44, deterministic: false);
            var cipherParams = context.IsEmpty
                ? (Org.BouncyCastle.Crypto.ICipherParameters)pubParams
                : new ParametersWithContext(pubParams, context.ToArray());
            verifier.Init(false, cipherParams);
            byte[] msgCopy = message.ToArray();
            verifier.BlockUpdate(msgCopy, 0, msgCopy.Length);
            return verifier.VerifySignature(signature.ToArray());
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }
}
