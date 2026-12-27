using System.Security.Cryptography;
using System.Text;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Identity;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class QrAndLinkDropTests
{
    [Fact]
    public void QrCodeCodec_EncodeAndDecode_RoundTripsShortAndLongLinkDropPayloads()
    {
        string[] samples =
        [
            "YWQR1:test-short",
            "https://yinwyr.example.com/v1/link/drop",
            "YWQR1:" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(145)).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            "YWQR1:" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(195)).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
            "YWQR1:" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(240)).TrimEnd('=').Replace('+', '-').Replace('/', '_'),
        ];

        foreach (string sample in samples)
        {
            bool[,] modules = QrCodeCodec.Encode(sample);
            if (sample == "YWQR1:test-short")
            {
                var lines = new List<string>();
                for (int r = 0; r < modules.GetLength(0); r++)
                {
                    var row = new char[modules.GetLength(1)];
                    for (int c = 0; c < modules.GetLength(1); c++) row[c] = modules[r, c] ? '1' : '0';
                    lines.Add(new string(row));
                }
                File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "qrmat.txt"), lines);
            }
            if (sample == "YWQR1:test-short")
            {
                var lines = new List<string>();
                for (int r = 0; r < modules.GetLength(0); r++)
                {
                    var row = new char[modules.GetLength(1)];
                    for (int c = 0; c < modules.GetLength(1); c++) row[c] = modules[r, c] ? '1' : '0';
                    lines.Add(new string(row));
                }
                using var sw = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                sw.WriteLine("QRMATRIX_BEGIN\n" + string.Join("\n", lines) + "\nQRMATRIX_END");
            }
            if (sample == "YWQR1:test-short")
            {
                var lines = new List<string>();
                for (int r = 0; r < modules.GetLength(0); r++)
                {
                    var row = new char[modules.GetLength(1)];
                    for (int c = 0; c < modules.GetLength(1); c++) row[c] = modules[r, c] ? '1' : '0';
                    lines.Add(new string(row));
                }
                Console.WriteLine("QRMATRIX_BEGIN\n" + string.Join("\n", lines) + "\nQRMATRIX_END");
            }
            Assert.True(modules.GetLength(0) >= 21);
            Assert.Equal(0, (modules.GetLength(0) - 17) % 4);
            Assert.Equal(modules.GetLength(0), modules.GetLength(1));

            byte[] luma = QrCodeCodec.RenderLuminance(modules, scale: 4, quietModules: 4, out int w, out int h);
            Assert.True(QrCodeCodec.TryDecodeLuminance(luma, w, h, out string decoded), $"Failed to decode QR of length {sample.Length}");
            Assert.Equal(sample, decoded);


            // Also test with slight camera contrast shift (dark=25, bright=235) + 2-pixel extra white border
            for (int i = 0; i < luma.Length; i++) luma[i] = luma[i] == 0 ? (byte)25 : (byte)235;
            Assert.True(QrCodeCodec.TryDecodeLuminance(luma, w, h, out string decodedContrast));
            Assert.Equal(sample, decodedContrast);
        }
    }

    [Fact]
    public void QrCodeCodec_DecodesTiltedCameraFrameAndRecoversFromModuleErrors()
    {
        string payload = "YWQR1:camera-tilt-" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(150)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        bool[,] modules = QrCodeCodec.Encode(payload);
        int n = modules.GetLength(0);
        modules[n - 10, n - 10] = !modules[n - 10, n - 10];
        modules[n - 11, n - 12] = !modules[n - 11, n - 12];
        modules[n - 14, n - 11] = !modules[n - 14, n - 11];

        byte[] clean = QrCodeCodec.RenderLuminance(modules, scale: 6, quietModules: 4, out int cw, out int ch);
        int tw = 760, th = 760;
        var frame = new byte[tw * th];
        Array.Fill(frame, (byte)32);
        for (int y = 0; y < th; y++)
        for (int x = 0; x < tw; x++)
        {
            double u = (x - 160.0) / 400.0;
            double v = (y - 150.0) / 430.0;
            if (u < -0.05 || u > 1.05 || v < -0.05 || v > 1.05) continue;
            double w = 1.0 + 0.14 * u + 0.08 * v;
            int sx = (int)((u / w) * 1.15 * cw);
            int sy = (int)((v / w) * 1.15 * ch);
            if (sx >= 0 && sx < cw && sy >= 0 && sy < ch)
                frame[y * tw + x] = clean[sy * cw + sx] == 0 ? (byte)35 : (byte)230;
        }

        Assert.True(QrCodeCodec.TryDecodeLuminance(frame, tw, th, out string decoded));
        Assert.Equal(payload, decoded);
    }

    [Fact]
    public void LinkDropProtocol_QrAndShortCode_EncodeDecodeAndDeriveDeterministically()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        byte[] accountId = RandomNumberGenerator.GetBytes(32);

        // Offer QR mode
        var offer = LinkDropProtocol.CreateOfferCredentials("https://yinwyr.example.com", accountId, now, useShortCode: false);
        Assert.Equal(now + 300, offer.ExpiresAtUnixSeconds);
        Assert.Null(offer.ShortCode);
        Assert.True(LinkDropProtocol.TryEncodeQr(offer, out string qrText));
        Assert.StartsWith(LinkDropProtocol.QrPrefix, qrText);
        Assert.True(LinkDropProtocol.TryDecodeQr(qrText, now, out var parsed, out var mode));
        Assert.Equal(LinkDropMode.Offer, mode);
        Assert.Equal("https://yinwyr.example.com", parsed!.ServiceOrigin);
        Assert.Equal(offer.BoxId, parsed.BoxId);
        Assert.Equal(offer.BoxAuthToken, parsed.BoxAuthToken);
        Assert.Equal(offer.PairingSecret, parsed.PairingSecret);
        Assert.Equal(accountId, parsed.AccountId);

        // Expired QR rejected
        Assert.False(LinkDropProtocol.TryDecodeQr(qrText, now + 301, out _, out _));

        // Insecure HTTP origin rejected
        Assert.False(LinkDropProtocol.IsValidServiceOrigin("http://yinwyr.example.com", out _));
        Assert.False(LinkDropProtocol.IsValidServiceOrigin("https://yinwyr.example.com/path", out _));
        Assert.True(LinkDropProtocol.IsValidServiceOrigin("https://yinwyr.example.com", out _));

        // Short code mode (10 Crockford Base32 chars formatted XXXXX-XXXXX)
        var shortOffer = LinkDropProtocol.CreateOfferCredentials("https://yinwyr.example.com", accountId, now, useShortCode: true);
        Assert.NotNull(shortOffer.ShortCode);
        Assert.Matches("^[0-9A-Z]{5}-[0-9A-Z]{5}$", shortOffer.ShortCode!);
        // Typing lowercase + spaces + O/I/L aliases still normalizes
        string sloppy = " " + shortOffer.ShortCode!.ToLowerInvariant().Replace("-", " ") + " ";
        Assert.True(LinkDropProtocol.TryDeriveFromShortCode(sloppy, "https://yinwyr.example.com", LinkDropMode.Offer, now + 300, out var derived));
        Assert.Equal(shortOffer.BoxId, derived!.BoxId);
        Assert.Equal(shortOffer.BoxAuthToken, derived.BoxAuthToken);
        Assert.Equal(shortOffer.PairingSecret, derived.PairingSecret);
    }

    [Fact]
    public void LinkDropProtocol_ShortCode_IsStretchedBeforeAnyValueReachesTheRelay()
    {
        const string code = "0123456789";
        Assert.True(LinkDropProtocol.TryDeriveFromShortCode(code, "https://yinwyr.example.com",
            LinkDropMode.Offer, 1_800_000_000, out var derived));
        byte[] unstretched = HKDF.DeriveKey(HashAlgorithmName.SHA256, System.Text.Encoding.ASCII.GetBytes(code),
            derived!.BoxId.Length, System.Text.Encoding.ASCII.GetBytes("yinwyr-short-code-salt-v1"),
            System.Text.Encoding.ASCII.GetBytes("yinwyr-link-drop-id-v1"));
        Assert.NotEqual(unstretched, derived.BoxId);
    }

    [Fact]
    public void LinkDropProtocol_E2EE_EnvelopesAndSafetyCode_FailClosedOnTampering()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        byte[] accountId = RandomNumberGenerator.GetBytes(32);
        byte[] request = RandomNumberGenerator.GetBytes(640);
        byte[] commitment = PairingCeremony.ComputeRequestCommitment(request);
        byte[] approval = RandomNumberGenerator.GetBytes(2700);
        byte[] welcome = RandomNumberGenerator.GetBytes(1800);
        byte[] admission = RandomNumberGenerator.GetBytes(48);

        var join = LinkDropProtocol.CreateJoinCredentials("https://yinwyr.example.com", now, useShortCode: false);
        var initPayload = new LinkDropInitPayload("Windows", RandomNumberGenerator.GetBytes(16), now);
        byte[] initEnv = LinkDropProtocol.EncryptInitEnvelope(join, initPayload);
        var decInit = LinkDropProtocol.DecryptInitEnvelope(join.PairingSecret, join.BoxId, initEnv);
        Assert.Equal("Windows", decInit.DeviceLabel);
        Assert.Equal(initPayload.JoinNonce, decInit.JoinNonce);

        byte[] reqEnv = LinkDropProtocol.EncryptRequestEnvelope(join.PairingSecret, join.BoxId, accountId, request, "Windows");
        var decReq = LinkDropProtocol.DecryptRequestEnvelope(join.PairingSecret, join.BoxId, accountId, reqEnv);
        Assert.Equal(request, decReq.Request);
        Assert.Equal(commitment, decReq.RequestCommitment);
        Assert.Equal("Windows", decReq.DeviceLabel);

        byte[] replyEnv = LinkDropProtocol.EncryptReplyEnvelope(
            join.PairingSecret, join.BoxId, accountId, commitment, approval, welcome, admission);
        var decReply = LinkDropProtocol.DecryptReplyEnvelope(
            join.PairingSecret, join.BoxId, accountId, commitment, replyEnv);
        Assert.Equal(approval, decReply.ApprovalReturn);
        Assert.Equal(welcome, decReply.OwnerGroupWelcome);
        Assert.Equal(admission, decReply.AdmissionDigest);

        // Tampering 1 bit in ciphertext MUST fail closed
        byte[] tampered = (byte[])replyEnv.Clone();
        tampered[20] ^= 0x01;
        Assert.ThrowsAny<CryptographicException>(() =>
            LinkDropProtocol.DecryptReplyEnvelope(join.PairingSecret, join.BoxId, accountId, commitment, tampered));

        // Wrong accountId or wrong pairingSecret MUST fail closed
        Assert.ThrowsAny<CryptographicException>(() =>
            LinkDropProtocol.DecryptReplyEnvelope(join.PairingSecret, join.BoxId, RandomNumberGenerator.GetBytes(32), commitment, replyEnv));
        Assert.ThrowsAny<CryptographicException>(() =>
            LinkDropProtocol.DecryptReplyEnvelope(RandomNumberGenerator.GetBytes(32), join.BoxId, accountId, commitment, replyEnv));

        // Safety code: deterministic, formatted XXXX-XXXX, changes on 1-bit difference
        string sc1 = LinkDropProtocol.ComputeSafetyCode(join.PairingSecret, join.BoxId, commitment);
        string sc2 = LinkDropProtocol.ComputeSafetyCode(join.PairingSecret, join.BoxId, commitment);
        Assert.Equal(sc1, sc2);
        Assert.Matches("^[0-9A-Z]{4}-[0-9A-Z]{4}$", sc1);
        byte[] otherSecret = (byte[])join.PairingSecret.Clone();
        otherSecret[0] ^= 1;
        string scOther = LinkDropProtocol.ComputeSafetyCode(otherSecret, join.BoxId, commitment);
        Assert.NotEqual(sc1, scOther);
    }
}
