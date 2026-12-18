using System.Security.Cryptography;
using Yinwyr.Core.Media;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class SFrameTests
{
    private static readonly byte[] BaseKey = Convert.FromHexString("000102030405060708090a0b0c0d0e0f");
    private const ulong Kid = 0x123;
    private const ulong Counter = 0x4567;

    [Theory]
    [InlineData(0UL, 0UL, "00")]
    [InlineData(0UL, 1UL, "01")]
    [InlineData(0UL, 0xffUL, "08ff")]
    [InlineData(0UL, 0x100UL, "090100")]
    [InlineData(1UL, 0UL, "10")]
    [InlineData(0x123UL, 0x4567UL, "9901234567")]
    [InlineData(0UL, ulong.MaxValue, "0fffffffffffffffff")]
    public void Header_Encoding_Matches_Rfc9605(ulong kid, ulong counter, string expectedHex)
    {
        byte[] expected = Convert.FromHexString(expectedHex);
        byte[] buffer = new byte[SFrameCipher.MaxHeaderLength];
        int length = SFrameCipher.EncodeHeader(buffer, kid, counter);
        Assert.Equal(expected, buffer.AsSpan(0, length).ToArray());
        SFrameCipher.DecodeHeader(expected, out ulong decodedKid, out ulong decodedCounter, out int headerLength);
        Assert.Equal(kid, decodedKid);
        Assert.Equal(counter, decodedCounter);
        Assert.Equal(expected.Length, headerLength);
    }

    [Fact]
    public void KeyDerivation_Matches_Rfc9605()
    {
        SFrameCipher.DeriveKeySalt(SFrameCipherSuite.Aes128GcmSha256, Kid, BaseKey, out byte[] secret128, out byte[] key128, out byte[] salt128);
        Assert.Equal("d926952ca8b7ec4a95941d1ada3a5203ceff8cceee34f574d23909eb314c40c0", Convert.ToHexString(secret128).ToLowerInvariant());
        Assert.Equal("d34f547f4ca4f9a7447006fe7fcbf768", Convert.ToHexString(key128).ToLowerInvariant());
        Assert.Equal("75234edefe07819026751816", Convert.ToHexString(salt128).ToLowerInvariant());

        SFrameCipher.DeriveKeySalt(SFrameCipherSuite.Aes256GcmSha512, Kid, BaseKey, out byte[] secret256, out byte[] key256, out byte[] salt256);
        Assert.Equal("0fc3ea6de6aac97a35f194cf9bed94d4b5230f1cb45a785c9fe5dce9c188938ab6ba005bc4c0a19181599e9d1bcf7b74aca48b60bf5e254e546d809313e083a3", Convert.ToHexString(secret256).ToLowerInvariant());
        Assert.Equal("d3e27b0d4a5ae9e55df01a70e6d4d28d969b246e2936f4b7a5d9b494da6b9633", Convert.ToHexString(key256).ToLowerInvariant());
        Assert.Equal("84991c167b8cd23c93708ec7", Convert.ToHexString(salt256).ToLowerInvariant());
    }

    [Theory]
    [InlineData(SFrameCipherSuite.Aes128GcmSha256,
        "9901234567b7412c2513a1b66dbb48841bbaf17f598751176ad847681a69c6d0b091c07018ce4adb34eb")]
    [InlineData(SFrameCipherSuite.Aes256GcmSha512,
        "990123456794f509d36e9beacb0e261d99c7d1e972f1fed787d4049f17ca21353c1cc24d56ceabced279")]
    public void Encryption_Matches_Rfc9605(SFrameCipherSuite suite, string expectedHex)
    {
        byte[] metadata = Convert.FromHexString("4945544620534672616d65205747");
        byte[] plaintext = Convert.FromHexString("64726166742d696574662d736672616d652d656e63");
        byte[] expected = Convert.FromHexString(expectedHex);

        byte[] ciphertext = SFrameCipher.EncryptAt(suite, Kid, Counter, BaseKey, plaintext, metadata);
        Assert.Equal(expected, ciphertext);
        Assert.Equal(plaintext, SFrameCipher.DecryptAt(suite, Kid, Counter, BaseKey, expected, metadata));
    }

    [Fact]
    public void Tampering_And_Wrong_Key_Fail_Closed()
    {
        byte[] plaintext = "voice frame"u8.ToArray();
        byte[] metadata = "frame"u8.ToArray();
        byte[] ciphertext = SFrameCipher.EncryptAt(SFrameCipherSuite.Aes256GcmSha512, 7, 42, BaseKey, plaintext, metadata);

        byte[] tampered = ciphertext.ToArray();
        tampered[^1] ^= 1;
        Assert.Throws<CryptographicException>(() => SFrameCipher.DecryptAt(SFrameCipherSuite.Aes256GcmSha512, 7, 42, BaseKey, tampered, metadata));

        byte[] otherKey = (byte[])BaseKey.Clone();
        otherKey[0] ^= 1;
        Assert.Throws<CryptographicException>(() => SFrameCipher.DecryptAt(SFrameCipherSuite.Aes256GcmSha512, 7, 42, otherKey, ciphertext, metadata));
        Assert.Throws<CryptographicException>(() => SFrameCipher.DecryptAt(SFrameCipherSuite.Aes256GcmSha512, 7, 42, BaseKey, ciphertext, "other"u8.ToArray()));
    }

    [Fact]
    public void Sender_And_Receiver_Roundtrip_With_Independent_Direction()
    {
        using var sender = new SFrameSender(SFrameCipherSuite.Aes256GcmSha512, 9, BaseKey);
        using var receiver = new SFrameReceiver();
        receiver.AddKey(9, SFrameCipherSuite.Aes256GcmSha512, BaseKey);
        byte[] firstPlaintext = "first"u8.ToArray();
        byte[] secondPlaintext = "second"u8.ToArray();
        byte[] first = sender.Encrypt(firstPlaintext);
        byte[] second = sender.Encrypt(secondPlaintext);
        Assert.Equal(2UL, sender.NextCounter);
        Assert.Equal(firstPlaintext, receiver.Decrypt(first));
        Assert.Equal(secondPlaintext, receiver.Decrypt(second));
        Assert.NotEqual(Convert.ToHexString(first), Convert.ToHexString(second));
    }

    [Fact]
    public void Receiver_Rejects_Replay_And_Accepts_Reordering_Within_Window()
    {
        using var sender = new SFrameSender(SFrameCipherSuite.Aes256GcmSha512, 3, BaseKey);
        using var receiver = new SFrameReceiver();
        receiver.AddKey(3, SFrameCipherSuite.Aes256GcmSha512, BaseKey);
        byte[] frame0 = sender.Encrypt("zero"u8);
        byte[] frame1 = sender.Encrypt("one"u8);
        byte[] frame2 = sender.Encrypt("two"u8);

        Assert.Equal("zero"u8.ToArray(), receiver.Decrypt(frame0));
        Assert.Throws<CryptographicException>(() => receiver.Decrypt(frame0));
        Assert.Equal("two"u8.ToArray(), receiver.Decrypt(frame2));
        Assert.Equal("one"u8.ToArray(), receiver.Decrypt(frame1));
        Assert.Throws<CryptographicException>(() => receiver.Decrypt(frame1));
    }

    [Fact]
    public void Receiver_Does_Not_Advance_Window_On_Authentication_Failure()
    {
        using var sender = new SFrameSender(SFrameCipherSuite.Aes256GcmSha512, 4, BaseKey);
        using var receiver = new SFrameReceiver();
        receiver.AddKey(4, SFrameCipherSuite.Aes256GcmSha512, BaseKey);
        byte[] valid = sender.Encrypt("authentic"u8);
        byte[] tampered = valid.ToArray();
        tampered[^1] ^= 0x80;

        Assert.Throws<CryptographicException>(() => receiver.Decrypt(tampered));
        Assert.Equal("authentic"u8.ToArray(), receiver.Decrypt(valid));
    }

    [Fact]
    public void Receiver_Rejects_Frames_Older_Than_The_Replay_Window()
    {
        using var sender = new SFrameSender(SFrameCipherSuite.Aes256GcmSha512, 5, BaseKey);
        using var receiver = new SFrameReceiver();
        receiver.AddKey(5, SFrameCipherSuite.Aes256GcmSha512, BaseKey);
        byte[] oldest = sender.Encrypt("old"u8);
        for (int i = 1; i < 1024; i++) sender.Encrypt("skip"u8);
        byte[] newest = sender.Encrypt("new"u8);

        Assert.Equal("new"u8.ToArray(), receiver.Decrypt(newest));
        Assert.Throws<CryptographicException>(() => receiver.Decrypt(oldest));
    }
}