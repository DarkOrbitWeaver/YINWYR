using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Yinwyr.Core.Media;

public enum SFrameCipherSuite : ushort
{
    Aes128GcmSha256 = 0x0004,
    Aes256GcmSha512 = 0x0005,
}

// One sender owns one key and a monotonically increasing frame counter. The
// receiver owns only decrypt keys; the two roles must never share a base key.
public sealed class SFrameSender : IDisposable
{
    private readonly SFrameCipherSuite suite;
    private readonly ulong kid;
    private readonly byte[] key;
    private readonly byte[] salt;
    private ulong nextCounter;
    private bool exhausted;
    private bool disposed;

    public SFrameSender(SFrameCipherSuite suite, ulong kid, ReadOnlySpan<byte> baseKey)
    {
        SFrameCipher.ValidateSuite(suite);
        SFrameCipher.ValidateBaseKey(baseKey);
        this.suite = suite;
        this.kid = kid;
        SFrameCipher.DeriveKeySalt(suite, kid, baseKey, out _, out key, out salt);
    }

    public ulong NextCounter => nextCounter;

    public byte[] Encrypt(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> metadata = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (exhausted) throw new InvalidOperationException("SFrame counter exhausted; rotate the key.");
        ulong counter = nextCounter;
        byte[] result = SFrameCipher.EncryptWithKeys(suite, kid, counter, key, salt, plaintext, metadata);
        if (nextCounter == ulong.MaxValue) exhausted = true;
        else nextCounter++;
        return result;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        CryptographicOperations.ZeroMemory(key);
        CryptographicOperations.ZeroMemory(salt);
    }
}

public sealed class SFrameReceiver : IDisposable
{
    private readonly Dictionary<ulong, KeyEntry> keys = [];
    private bool disposed;

    public void AddKey(ulong kid, SFrameCipherSuite suite, ReadOnlySpan<byte> baseKey)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        SFrameCipher.ValidateSuite(suite);
        SFrameCipher.ValidateBaseKey(baseKey);
        if (keys.ContainsKey(kid)) throw new InvalidOperationException("SFrame key id already exists.");
        SFrameCipher.DeriveKeySalt(suite, kid, baseKey, out _, out byte[] key, out byte[] salt);
        keys.Add(kid, new KeyEntry(suite, key, salt));
    }

    public byte[] Decrypt(ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> metadata = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        SFrameCipher.DecodeHeader(ciphertext, out ulong kid, out ulong counter, out int headerLength);
        if (!keys.TryGetValue(kid, out KeyEntry? entry))
            throw new CryptographicException("No SFrame key is available for this frame.");
        if (entry.IsReplay(counter))
            throw new CryptographicException("SFrame replay rejected.");
        byte[] plaintext = SFrameCipher.DecryptWithKeys(entry.Suite, kid, counter, entry.Key, entry.Salt,
            ciphertext, headerLength, metadata);
        // Only an authenticated frame may advance the replay window.
        entry.Accept(counter);
        return plaintext;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        foreach (KeyEntry entry in keys.Values)
        {
            CryptographicOperations.ZeroMemory(entry.Key);
            CryptographicOperations.ZeroMemory(entry.Salt);
        }
        keys.Clear();
    }

    private sealed class KeyEntry(SFrameCipherSuite suite, byte[] key, byte[] salt)
    {
        private const int ReplayWindowBits = 1024;
        private readonly object gate = new();
        private readonly ulong[] replayWindow = new ulong[ReplayWindowBits / 64];
        private bool hasHighest;
        private ulong highest;

        public SFrameCipherSuite Suite { get; } = suite;
        public byte[] Key { get; } = key;
        public byte[] Salt { get; } = salt;

        public bool IsReplay(ulong counter)
        {
            lock (gate)
            {
                if (!hasHighest || counter > highest) return false;
                ulong distance = highest - counter;
                if (distance >= ReplayWindowBits) return true;
                return (replayWindow[distance >> 6] & (1UL << (int)(distance & 63))) != 0;
            }
        }

        public void Accept(ulong counter)
        {
            lock (gate)
            {
                if (!hasHighest)
                {
                    hasHighest = true;
                    highest = counter;
                    replayWindow[0] = 1;
                    return;
                }

                if (counter > highest)
                {
                    ulong shift = counter - highest;
                    if (shift >= ReplayWindowBits)
                    {
                        Array.Clear(replayWindow);
                    }
                    else
                    {
                        ShiftLeft((int)shift);
                    }
                    highest = counter;
                    replayWindow[0] |= 1;
                    return;
                }

                ulong distance = highest - counter;
                if (distance >= ReplayWindowBits)
                    throw new CryptographicException("SFrame replay rejected.");
                ulong bit = 1UL << (int)(distance & 63);
                int word = (int)(distance >> 6);
                if ((replayWindow[word] & bit) != 0)
                    throw new CryptographicException("SFrame replay rejected.");
                replayWindow[word] |= bit;
            }
        }

        private void ShiftLeft(int shift)
        {
            int wordShift = shift / 64;
            int bitShift = shift % 64;
            for (int i = replayWindow.Length - 1; i >= 0; i--)
            {
                int source = i - wordShift;
                ulong value = source >= 0 ? replayWindow[source] << bitShift : 0;
                if (bitShift != 0 && source - 1 >= 0)
                    value |= replayWindow[source - 1] >> (64 - bitShift);
                replayWindow[i] = value;
            }
        }
    }
}

// RFC 9605 primitives. Exposed to tests for byte-for-byte verification against
// the published test vectors; application code should use the sender/receiver.
internal static class SFrameCipher
{
    public const int TagLength = 16;
    public const int KeyLength = 32;
    public const int SaltLength = 12;
    public const int MaxHeaderLength = 17;
    private const string KeyLabelPrefix = "SFrame 1.0 Secret key ";
    private const string SaltLabelPrefix = "SFrame 1.0 Secret salt ";

    public static void ValidateSuite(SFrameCipherSuite suite)
    {
        if (suite is not (SFrameCipherSuite.Aes128GcmSha256 or SFrameCipherSuite.Aes256GcmSha512))
            throw new NotSupportedException("Unsupported SFrame cipher suite.");
    }

    public static void ValidateBaseKey(ReadOnlySpan<byte> baseKey)
    {
        if (baseKey.Length is < 16 or > 64)
            throw new ArgumentException("SFrame base key must be 16-64 bytes.", nameof(baseKey));
    }

    public static byte[] EncryptAt(SFrameCipherSuite suite, ulong kid, ulong counter, ReadOnlySpan<byte> baseKey,
        ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> metadata = default)
    {
        ValidateSuite(suite);
        ValidateBaseKey(baseKey);
        DeriveKeySalt(suite, kid, baseKey, out _, out byte[] key, out byte[] salt);
        try
        {
            return EncryptWithKeys(suite, kid, counter, key, salt, plaintext, metadata);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(salt);
        }
    }

    public static byte[] DecryptAt(SFrameCipherSuite suite, ulong kid, ulong counter, ReadOnlySpan<byte> baseKey,
        ReadOnlySpan<byte> ciphertext, ReadOnlySpan<byte> metadata = default)
    {
        ValidateSuite(suite);
        ValidateBaseKey(baseKey);
        DeriveKeySalt(suite, kid, baseKey, out _, out byte[] key, out byte[] salt);
        try
        {
            DecodeHeader(ciphertext, out ulong actualKid, out ulong actualCounter, out int headerLength);
            if (actualKid != kid || actualCounter != counter)
                throw new InvalidDataException("SFrame header does not match the expected key and counter.");
            return DecryptWithKeys(suite, kid, counter, key, salt, ciphertext, headerLength, metadata);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(salt);
        }
    }

    public static byte[] EncryptWithKeys(SFrameCipherSuite suite, ulong kid, ulong counter, ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> salt, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> metadata)
    {
        byte[] header = new byte[MaxHeaderLength];
        int headerLength = EncodeHeader(header, kid, counter);
        byte[] aad = BuildAad(header.AsSpan(0, headerLength), metadata);
        byte[] nonce = BuildNonce(salt, counter);
        byte[] output = new byte[headerLength + plaintext.Length + TagLength];
        header.AsSpan(0, headerLength).CopyTo(output);
        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Encrypt(nonce, plaintext, output.AsSpan(headerLength, plaintext.Length),
                output.AsSpan(headerLength + plaintext.Length, TagLength), aad);
            return output;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aad);
            CryptographicOperations.ZeroMemory(nonce);
        }
    }

    public static byte[] DecryptWithKeys(SFrameCipherSuite suite, ulong kid, ulong counter, ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> salt, ReadOnlySpan<byte> ciphertext, int headerLength, ReadOnlySpan<byte> metadata)
    {
        if (ciphertext.Length < headerLength + TagLength)
            throw new InvalidDataException("SFrame ciphertext is too short.");
        int plaintextLength = ciphertext.Length - headerLength - TagLength;
        byte[] aad = BuildAad(ciphertext[..headerLength], metadata);
        byte[] nonce = BuildNonce(salt, counter);
        byte[] plaintext = new byte[plaintextLength];
        try
        {
            using var aes = new AesGcm(key, TagLength);
            aes.Decrypt(nonce, ciphertext.Slice(headerLength, plaintextLength),
                ciphertext.Slice(headerLength + plaintextLength, TagLength), plaintext, aad);
            return plaintext;
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new CryptographicException("SFrame authentication failed.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(aad);
            CryptographicOperations.ZeroMemory(nonce);
        }
    }

    public static void DeriveKeySalt(SFrameCipherSuite suite, ulong kid, ReadOnlySpan<byte> baseKey,
        out byte[] secret, out byte[] key, out byte[] salt)
    {
        HashAlgorithmName hash = suite == SFrameCipherSuite.Aes128GcmSha256
            ? HashAlgorithmName.SHA256 : HashAlgorithmName.SHA512;
        int keyLength = suite == SFrameCipherSuite.Aes128GcmSha256 ? 16 : KeyLength;
        secret = HKDF.Extract(hash, baseKey.ToArray());
        byte[] keyLabel = BuildLabel(KeyLabelPrefix, kid, (ushort)suite);
        byte[] saltLabel = BuildLabel(SaltLabelPrefix, kid, (ushort)suite);
        key = HKDF.Expand(hash, secret, keyLength, keyLabel);
        salt = HKDF.Expand(hash, secret, SaltLength, saltLabel);
        CryptographicOperations.ZeroMemory(keyLabel);
        CryptographicOperations.ZeroMemory(saltLabel);
    }

    public static int EncodeHeader(Span<byte> destination, ulong kid, ulong counter)
    {
        bool extendedKid = kid >= 8;
        bool extendedCounter = counter >= 8;
        int kidLength = extendedKid ? BigEndianLength(kid) : 0;
        int counterLength = extendedCounter ? BigEndianLength(counter) : 0;
        int length = 1 + kidLength + counterLength;
        if (destination.Length < length) throw new ArgumentException("SFrame header buffer is too small.");
        byte config = (byte)((extendedKid ? 0x80 : 0) |
            ((extendedKid ? kidLength - 1 : (int)kid) << 4) |
            (extendedCounter ? 0x08 : 0) |
            (extendedCounter ? counterLength - 1 : (int)counter));
        destination[0] = config;
        int offset = 1;
        if (extendedKid) WriteBigEndian(destination.Slice(offset, kidLength), kid);
        offset += kidLength;
        if (extendedCounter) WriteBigEndian(destination.Slice(offset, counterLength), counter);
        return length;
    }

    public static void DecodeHeader(ReadOnlySpan<byte> data, out ulong kid, out ulong counter, out int headerLength)
    {
        if (data.IsEmpty) throw new InvalidDataException("SFrame header is missing.");
        byte config = data[0];
        bool extendedKid = (config & 0x80) != 0;
        int kidField = (config >> 4) & 0x07;
        bool extendedCounter = (config & 0x08) != 0;
        int counterField = config & 0x07;
        int kidLength = extendedKid ? kidField + 1 : 0;
        int counterLength = extendedCounter ? counterField + 1 : 0;
        headerLength = 1 + kidLength + counterLength;
        if (data.Length < headerLength) throw new InvalidDataException("SFrame header is truncated.");
        int offset = 1;
        if (extendedKid)
        {
            kid = ReadMinimalBigEndian(data.Slice(offset, kidLength));
            if (kid < 8) throw new InvalidDataException("SFrame kid is not minimally encoded.");
            offset += kidLength;
        }
        else kid = (ulong)kidField;
        if (extendedCounter)
        {
            counter = ReadMinimalBigEndian(data.Slice(offset, counterLength));
            if (counter < 8) throw new InvalidDataException("SFrame counter is not minimally encoded.");
        }
        else counter = (ulong)counterField;
    }

    private static byte[] BuildLabel(string prefix, ulong kid, ushort suite)
    {
        byte[] label = new byte[prefix.Length + 10];
        System.Text.Encoding.ASCII.GetBytes(prefix, label);
        BinaryPrimitives.WriteUInt64BigEndian(label.AsSpan(prefix.Length), kid);
        BinaryPrimitives.WriteUInt16BigEndian(label.AsSpan(prefix.Length + 8), suite);
        return label;
    }

    private static byte[] BuildAad(ReadOnlySpan<byte> header, ReadOnlySpan<byte> metadata)
    {
        byte[] aad = new byte[header.Length + metadata.Length];
        header.CopyTo(aad);
        metadata.CopyTo(aad.AsSpan(header.Length));
        return aad;
    }

    private static byte[] BuildNonce(ReadOnlySpan<byte> salt, ulong counter)
    {
        if (salt.Length != SaltLength) throw new InvalidDataException("Invalid SFrame salt length.");
        byte[] nonce = salt.ToArray();
        Span<byte> counterBytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(counterBytes, counter);
        for (int i = 0; i < 8; i++) nonce[4 + i] ^= counterBytes[i];
        return nonce;
    }

    private static int BigEndianLength(ulong value)
    {
        int length = 0;
        while (value != 0) { length++; value >>= 8; }
        return Math.Clamp(length, 1, 8);
    }

    private static void WriteBigEndian(Span<byte> destination, ulong value)
    {
        for (int i = destination.Length - 1; i >= 0; i--)
        {
            destination[i] = (byte)value;
            value >>= 8;
        }
    }

    private static ulong ReadMinimalBigEndian(ReadOnlySpan<byte> value)
    {
        if (value.Length > 8 || value[0] == 0) throw new InvalidDataException("Invalid SFrame integer encoding.");
        ulong result = 0;
        foreach (byte b in value) result = (result << 8) | b;
        return result;
    }
}