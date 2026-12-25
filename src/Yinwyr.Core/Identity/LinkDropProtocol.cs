using System.Security.Cryptography;
using System.Text;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Identity;

public enum LinkDropMode
{
    Offer, // approving device creates the drop; new device submits its request
    Join   // new device creates the drop; approving device claims and approves it
}

public enum NewDeviceDropPollState
{
    Waiting,
    ClaimedReadyForRequest,
    WaitingForApproval,
    ReplyReady
}

public sealed record LinkDropCredentials(
    string ServiceOrigin,
    LinkDropMode Mode,
    byte[] BoxId,
    byte[] BoxAuthToken,
    byte[] PairingSecret,
    byte[]? AccountId,
    long ExpiresAtUnixSeconds,
    string? ShortCode)
{
    public void Zero()
    {
        CryptographicOperations.ZeroMemory(BoxId);
        CryptographicOperations.ZeroMemory(BoxAuthToken);
        CryptographicOperations.ZeroMemory(PairingSecret);
        if (AccountId is not null) CryptographicOperations.ZeroMemory(AccountId);
    }
}

public sealed record LinkDropQrPayload(
    string ServiceOrigin,
    byte[] BoxId,
    byte[] BoxAuthToken,
    byte[] PairingSecret,
    byte[]? AccountId,
    long ExpiresAtUnixSeconds);

public sealed record LinkDropInitPayload(
    string DeviceLabel,
    byte[] JoinNonce,
    long CreatedAtUnixSeconds);

public sealed record LinkDropRequestEnvelopePayload(
    byte[] Request,
    byte[] RequestCommitment,
    string DeviceLabel);

public sealed record LinkDropReplyEnvelopePayload(
    byte[] AccountId,
    byte[] RequestCommitment,
    byte[] ApprovalReturn,
    byte[] OwnerGroupWelcome,
    byte[] AdmissionDigest);

public static class LinkDropProtocol
{
    public const int TtlSeconds = 300; // Strict 5-minute expiry
    public const int BoxIdLength = 16;
    public const int AuthTokenLength = 32;
    public const int PairingSecretLength = 32;
    public const int AccountIdLength = 32;
    public const int SafetyCodeLength = 8; // XXXX-XXXX Crockford Base32 (40 bits)
    public const int ShortCodeRawLength = 10; // XXXXX-XXXXX Crockford Base32 (50 bits)
    public const int ShortCodeKdfIterations = 600_000;
    public const int MaxInitEnvelopeBytes = 2_048;
    public const int MaxRequestEnvelopeBytes = 24_576;
    public const int MaxReplyEnvelopeBytes = 49_152;
    public const string QrPrefix = "YWQR1:";
    public const string ShortCodeAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private const string InitKeyInfo = "yinwyr-link-drop-init-v1";
    private const string InitAadPrefix = "yinwyr-link-drop-init-v1";
    private const string ReqKeyInfo = "yinwyr-link-drop-req-v1";
    private const string ReqAadPrefix = "yinwyr-link-drop-req-v1";
    private const string ReplyKeyInfoPrefix = "yinwyr-link-drop-reply-v1";
    private const string ReplyAadPrefix = "yinwyr-link-drop-reply-v1";
    private const string SafetyCodePrefix = "yinwyr-link-safety-v1";

    public static bool IsValidServiceOrigin(string? origin, out string canonicalOrigin)
    {
        canonicalOrigin = "";
        if (string.IsNullOrWhiteSpace(origin)) return false;
        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return false;
        string left = uri.GetLeftPart(UriPartial.Authority);
        if (!string.Equals(origin.Trim(), left, StringComparison.Ordinal)) return false;
        if (uri.Port is < 1 or > 65535) return false;
        string host = uri.IdnHost;
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253) return false;
#if DEBUG
        // Allow canonical HTTPS DNS host, or strict loopback ONLY for debug local tests.
        bool isLoopback = host is "127.0.0.1" or "localhost" || host is "[::1]";
        if (!isLoopback && Uri.CheckHostName(host) != UriHostNameType.Dns) return false;
#else
        if (Uri.CheckHostName(host) != UriHostNameType.Dns) return false;
#endif
        canonicalOrigin = left;
        return true;
    }

    public static LinkDropCredentials CreateOfferCredentials(string serviceOrigin, byte[] accountId, long nowUnixSeconds, bool useShortCode)
    {
        if (!IsValidServiceOrigin(serviceOrigin, out string canonical))
            throw new ArgumentException("A canonical HTTPS service origin is required.", nameof(serviceOrigin));
        if (accountId.Length != AccountIdLength)
            throw new ArgumentException("A 32-byte account ID is required.", nameof(accountId));
        return CreateCredentialsCore(canonical, LinkDropMode.Offer, accountId.ToArray(), nowUnixSeconds, useShortCode);
    }

    public static LinkDropCredentials CreateJoinCredentials(string serviceOrigin, long nowUnixSeconds, bool useShortCode)
    {
        if (!IsValidServiceOrigin(serviceOrigin, out string canonical))
            throw new ArgumentException("A canonical HTTPS service origin is required.", nameof(serviceOrigin));
        return CreateCredentialsCore(canonical, LinkDropMode.Join, null, nowUnixSeconds, useShortCode);
    }

    private static LinkDropCredentials CreateCredentialsCore(
        string serviceOrigin, LinkDropMode mode, byte[]? accountId, long nowUnixSeconds, bool useShortCode)
    {
        long expiresAt = nowUnixSeconds + TtlSeconds;
        if (!useShortCode)
        {
            return new LinkDropCredentials(
                serviceOrigin, mode,
                RandomNumberGenerator.GetBytes(BoxIdLength),
                RandomNumberGenerator.GetBytes(AuthTokenLength),
                RandomNumberGenerator.GetBytes(PairingSecretLength),
                accountId, expiresAt, null);
        }

        string shortCode = GenerateShortCode();
        DeriveFromShortCode(shortCode, out byte[] boxId, out byte[] authToken, out byte[] pairingSecret);
        return new LinkDropCredentials(serviceOrigin, mode, boxId, authToken, pairingSecret, accountId, expiresAt, FormatShortCode(shortCode));
    }

    public static string FormatShortCode(string raw10) =>
        raw10.Length == ShortCodeRawLength ? $"{raw10[..5]}-{raw10[5..]}" : raw10;

    public static bool TryNormalizeShortCode(string? input, out string normalized10)
    {
        normalized10 = "";
        if (string.IsNullOrWhiteSpace(input)) return false;
        var sb = new StringBuilder(ShortCodeRawLength);
        foreach (char raw in input.Trim())
        {
            if (raw is '-' or ' ' or '\t' or '\r' or '\n') continue;
            char c = char.ToUpperInvariant(raw) switch
            {
                'O' => '0',
                'I' or 'L' => '1',
                var ch => ch
            };
            if (ShortCodeAlphabet.IndexOf(c) < 0) return false;
            sb.Append(c);
            if (sb.Length > ShortCodeRawLength) return false;
        }
        if (sb.Length != ShortCodeRawLength) return false;
        normalized10 = sb.ToString();
        return true;
    }

    public static bool TryDeriveFromShortCode(string? input, string serviceOrigin, LinkDropMode mode,
        long expiresAtUnixSeconds, out LinkDropCredentials? credentials)
    {
        credentials = null;
        if (!IsValidServiceOrigin(serviceOrigin, out string canonical)) return false;
        if (!TryNormalizeShortCode(input, out string normalized)) return false;
        DeriveFromShortCode(normalized, out byte[] boxId, out byte[] authToken, out byte[] pairingSecret);
        credentials = new LinkDropCredentials(canonical, mode, boxId, authToken, pairingSecret, null, expiresAtUnixSeconds, FormatShortCode(normalized));
        return true;
    }

    public static bool TryEncodeQr(LinkDropCredentials creds, out string qrText)
    {
        qrText = "";
        if (!IsValidServiceOrigin(creds.ServiceOrigin, out string canonical)) return false;
        if (creds.BoxId.Length != BoxIdLength || creds.BoxAuthToken.Length != AuthTokenLength ||
            creds.PairingSecret.Length != PairingSecretLength) return false;
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(7);
        w.WriteInt(1); // version 1
        w.WriteInt(creds.Mode == LinkDropMode.Offer ? 1 : 2);
        w.WriteText(canonical);
        w.WriteBytes(creds.BoxId);
        w.WriteBytes(creds.BoxAuthToken);
        w.WriteBytes(creds.PairingSecret);
        w.WriteInt(creds.ExpiresAtUnixSeconds);
        // Append optional accountId (32B) if present (offer mode)
        if (creds.AccountId is { Length: AccountIdLength } acct)
        {
            using var w2 = new CborCanonicalWriter();
            w2.WriteArrayHeader(8);
            w2.WriteInt(1);
            w2.WriteInt(creds.Mode == LinkDropMode.Offer ? 1 : 2);
            w2.WriteText(canonical);
            w2.WriteBytes(creds.BoxId);
            w2.WriteBytes(creds.BoxAuthToken);
            w2.WriteBytes(creds.PairingSecret);
            w2.WriteInt(creds.ExpiresAtUnixSeconds);
            w2.WriteBytes(acct);
            qrText = QrPrefix + ToBase64Url(w2.ToArray());
            return true;
        }
        qrText = QrPrefix + ToBase64Url(w.ToArray());
        return true;
    }

    public static bool TryDecodeQr(string? text, long nowUnixSeconds, out LinkDropQrPayload? payload, out LinkDropMode mode)
    {
        payload = null;
        mode = LinkDropMode.Offer;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        if (!trimmed.StartsWith(QrPrefix, StringComparison.Ordinal)) return false;
        string b64 = trimmed[QrPrefix.Length..];
        if (b64.Length is < 40 or > 700) return false;
        byte[] cbor;
        try { cbor = FromBase64Url(b64); }
        catch (FormatException) { return false; }

        try
        {
            var r = new CborCanonicalReader(cbor);
            int len = r.ReadArrayHeader(8);
            if (len is not (7 or 8)) return false;
            int version = r.ReadInt32();
            int modeVal = r.ReadInt32();
            string origin = r.ReadText(260);
            byte[] boxId = r.ReadBytes(BoxIdLength).ToArray();
            byte[] authToken = r.ReadBytes(AuthTokenLength).ToArray();
            byte[] pairingSecret = r.ReadBytes(PairingSecretLength).ToArray();
            long expiresAt = r.ReadInt64();
            byte[]? accountId = len == 8 ? r.ReadBytes(AccountIdLength).ToArray() : null;
            r.EnsureConsumed();

            if (version != 1 || modeVal is not (1 or 2)) return false;
            if (!IsValidServiceOrigin(origin, out string canonical)) return false;
            if (boxId.All(b => b == 0) || authToken.All(b => b == 0) || pairingSecret.All(b => b == 0)) return false;
            if (accountId is not null && accountId.All(b => b == 0)) return false;
            if (expiresAt <= nowUnixSeconds || expiresAt > nowUnixSeconds + TtlSeconds + 60) return false;
            mode = modeVal == 1 ? LinkDropMode.Offer : LinkDropMode.Join;
            if (mode == LinkDropMode.Offer && accountId is null) return false;
            payload = new LinkDropQrPayload(canonical, boxId, authToken, pairingSecret, accountId, expiresAt);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    public static byte[] HashAuthToken(ReadOnlySpan<byte> authToken)
    {
        if (authToken.Length != AuthTokenLength)
            throw new ArgumentException("Invalid link drop auth token length.", nameof(authToken));
        return SHA256.HashData(authToken);
    }

    // 8-character human-comparable Safety Code (XXXX-XXXX, 40-bit commitment to pairingSecret + boxId + requestCommitment).
    public static string ComputeSafetyCode(ReadOnlySpan<byte> pairingSecret, ReadOnlySpan<byte> boxId, ReadOnlySpan<byte> requestCommitment)
    {
        if (pairingSecret.Length != PairingSecretLength || boxId.Length != BoxIdLength || requestCommitment.Length != 48)
            throw new ArgumentException("Invalid safety code inputs.");
        byte[] prefix = System.Text.Encoding.UTF8.GetBytes(SafetyCodePrefix);
        byte[] input = new byte[prefix.Length + pairingSecret.Length + boxId.Length + requestCommitment.Length];
        int pos = 0;
        prefix.CopyTo(input, pos); pos += prefix.Length;
        pairingSecret.CopyTo(input.AsSpan(pos)); pos += pairingSecret.Length;
        boxId.CopyTo(input.AsSpan(pos)); pos += boxId.Length;
        requestCommitment.CopyTo(input.AsSpan(pos));
        byte[] digest = SHA384.HashData(input);
        CryptographicOperations.ZeroMemory(input);
        try
        {
            // 5 bytes = 40 bits -> 8 Crockford Base32 characters formatted XXXX-XXXX.
            ulong bits = 0;
            for (int i = 0; i < 5; i++) bits = (bits << 8) | digest[i];
            Span<char> chars = stackalloc char[SafetyCodeLength];
            for (int i = SafetyCodeLength - 1; i >= 0; i--)
            {
                chars[i] = ShortCodeAlphabet[(int)(bits & 31)];
                bits >>= 5;
            }
            return $"{new string(chars[..4])}-{new string(chars[4..])}";
        }
        finally
        {
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    public static byte[] EncryptInitEnvelope(LinkDropCredentials creds, LinkDropInitPayload payload)
    {
        string label = HandleRules.SanitizeDisplayText(payload.DeviceLabel, 64);
        if (label.Length == 0 || payload.JoinNonce.Length != 16)
            throw new ArgumentException("Invalid link drop init payload.");
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(3);
        w.WriteText(label);
        w.WriteBytes(payload.JoinNonce);
        w.WriteInt(payload.CreatedAtUnixSeconds);
        byte[] aad = BuildAad(InitAadPrefix, creds.BoxId);
        return SealAesGcm(creds.PairingSecret, creds.BoxId, InitKeyInfo, w.ToArray(), aad);
    }

    public static LinkDropInitPayload DecryptInitEnvelope(byte[] pairingSecret, byte[] boxId, byte[] envelope)
    {
        if (envelope.Length > MaxInitEnvelopeBytes) throw new CryptographicException("Init envelope too large.");
        byte[] aad = BuildAad(InitAadPrefix, boxId);
        byte[] plain = OpenAesGcm(pairingSecret, boxId, InitKeyInfo, envelope, aad);
        try
        {
            var r = new CborCanonicalReader(plain);
            if (r.ReadArrayHeader(3) != 3) throw new CryptographicException("Malformed init payload.");
            string label = HandleRules.SanitizeDisplayText(r.ReadText(128), 64);
            byte[] nonce = r.ReadBytes(16).ToArray();
            long createdAt = r.ReadInt64();
            r.EnsureConsumed();
            if (label.Length == 0 || nonce.All(b => b == 0)) throw new CryptographicException("Invalid init payload.");
            return new LinkDropInitPayload(label, nonce, createdAt);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static byte[] EncryptRequestEnvelope(
        byte[] pairingSecret, byte[] boxId, byte[] accountId,
        ReadOnlySpan<byte> request, string deviceLabel)
    {
        if (request.Length is < 1 or > 18_000) throw new ArgumentException("Invalid link request length.");
        if (accountId.Length != AccountIdLength || boxId.Length != BoxIdLength)
            throw new ArgumentException("Invalid link drop identity.");
        string label = HandleRules.SanitizeDisplayText(deviceLabel, 64);
        if (label.Length == 0) throw new ArgumentException("Device label required.", nameof(deviceLabel));
        byte[] commitment = PairingCeremony.ComputeRequestCommitment(request);
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(3);
        w.WriteBytes(request);
        w.WriteBytes(commitment);
        w.WriteText(label);
        byte[] aad = BuildAad(ReqAadPrefix, boxId, accountId);
        return SealAesGcm(pairingSecret, boxId, ReqKeyInfo, w.ToArray(), aad);
    }

    public static LinkDropRequestEnvelopePayload DecryptRequestEnvelope(
        byte[] pairingSecret, byte[] boxId, byte[] accountId, byte[] envelope)
    {
        if (envelope.Length is < 1 or > MaxRequestEnvelopeBytes)
            throw new CryptographicException("Link request envelope out of bounds.");
        byte[] aad = BuildAad(ReqAadPrefix, boxId, accountId);
        byte[] plain = OpenAesGcm(pairingSecret, boxId, ReqKeyInfo, envelope, aad);
        try
        {
            var r = new CborCanonicalReader(plain);
            if (r.ReadArrayHeader(3) != 3) throw new CryptographicException("Malformed request envelope.");
            byte[] request = r.ReadBytes(24_000).ToArray();
            byte[] commitment = r.ReadBytes(48).ToArray();
            string label = HandleRules.SanitizeDisplayText(r.ReadText(128), 64);
            r.EnsureConsumed();
            if (label.Length == 0 || !SHA384.HashData(request).AsSpan().SequenceEqual(commitment))
                throw new CryptographicException("Link request commitment mismatch.");
            return new LinkDropRequestEnvelopePayload(request, commitment, label);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    public static byte[] EncryptReplyEnvelope(
        byte[] pairingSecret, byte[] boxId, byte[] accountId,
        byte[] requestCommitment, byte[] approvalReturn,
        byte[] ownerGroupWelcome, byte[] admissionDigest)
    {
        if (boxId.Length != BoxIdLength || accountId.Length != AccountIdLength ||
            requestCommitment.Length != 48 || admissionDigest.Length != 48 ||
            approvalReturn.Length is < 1 or > 4096 || ownerGroupWelcome.Length is < 1 or > 65_536)
            throw new ArgumentException("Invalid link reply parameters.");
        using var w = new CborCanonicalWriter();
        w.WriteArrayHeader(5);
        w.WriteBytes(accountId);
        w.WriteBytes(requestCommitment);
        w.WriteBytes(approvalReturn);
        w.WriteBytes(ownerGroupWelcome);
        w.WriteBytes(admissionDigest);
        byte[] aad = BuildAad(ReplyAadPrefix, boxId, accountId, requestCommitment);
        string keyInfo = ReplyKeyInfoPrefix + ":" + Convert.ToHexStringLower(requestCommitment);
        byte[] sealedReply = SealAesGcm(pairingSecret, boxId, keyInfo, w.ToArray(), aad);
        if (sealedReply.Length > MaxReplyEnvelopeBytes)
            throw new ArgumentException("Approval reply is too large for one link drop.", nameof(ownerGroupWelcome));
        return sealedReply;
    }

    public static LinkDropReplyEnvelopePayload DecryptReplyEnvelope(
        byte[] pairingSecret, byte[] boxId, byte[] accountId,
        byte[] expectedRequestCommitment, byte[] envelope)
    {
        if (envelope.Length is < 1 or > MaxReplyEnvelopeBytes)
            throw new CryptographicException("Link reply envelope out of bounds.");
        byte[] aad = BuildAad(ReplyAadPrefix, boxId, accountId, expectedRequestCommitment);
        string keyInfo = ReplyKeyInfoPrefix + ":" + Convert.ToHexStringLower(expectedRequestCommitment);
        byte[] plain = OpenAesGcm(pairingSecret, boxId, keyInfo, envelope, aad);
        try
        {
            var r = new CborCanonicalReader(plain);
            if (r.ReadArrayHeader(5) != 5) throw new CryptographicException("Malformed reply envelope.");
            byte[] acct = r.ReadBytes(32).ToArray();
            byte[] comm = r.ReadBytes(48).ToArray();
            byte[] approval = r.ReadBytes(4096).ToArray();
            byte[] welcome = r.ReadBytes(65_536).ToArray();
            byte[] admission = r.ReadBytes(48).ToArray();
            r.EnsureConsumed();
            if (!acct.AsSpan().SequenceEqual(accountId) || !comm.AsSpan().SequenceEqual(expectedRequestCommitment))
                throw new CryptographicException("Link reply binding mismatch.");
            return new LinkDropReplyEnvelopePayload(acct, comm, approval, welcome, admission);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    private static string GenerateShortCode()
    {
        byte[] rnd = RandomNumberGenerator.GetBytes(ShortCodeRawLength);
        try
        {
            Span<char> chars = stackalloc char[ShortCodeRawLength];
            for (int i = 0; i < ShortCodeRawLength; i++) chars[i] = ShortCodeAlphabet[rnd[i] & 31];
            return new string(chars);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(rnd);
        }
    }

    private static void DeriveFromShortCode(string normalized10, out byte[] boxId, out byte[] authToken, out byte[] pairingSecret)
    {
        // Stretch the 50-bit short code before deriving relay-visible values so
        // offline guesses cost as much as password guesses.
        byte[] salt = System.Text.Encoding.ASCII.GetBytes("yinwyr-short-code-salt-v2");
        byte[] code = System.Text.Encoding.ASCII.GetBytes(normalized10);
        byte[] ikm = Rfc2898DeriveBytes.Pbkdf2(code, salt, ShortCodeKdfIterations, HashAlgorithmName.SHA256, 32);
        CryptographicOperations.ZeroMemory(code);
        try
        {
            boxId = new byte[BoxIdLength];
            authToken = new byte[AuthTokenLength];
            pairingSecret = new byte[PairingSecretLength];
            HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, boxId, salt, System.Text.Encoding.ASCII.GetBytes("yinwyr-link-drop-id-v1"));
            HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, authToken, salt, System.Text.Encoding.ASCII.GetBytes("yinwyr-link-drop-auth-v1"));
            HKDF.DeriveKey(HashAlgorithmName.SHA256, ikm, pairingSecret, salt, System.Text.Encoding.ASCII.GetBytes("yinwyr-link-drop-key-v1"));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(ikm);
        }
    }

    private static byte[] DeriveAesKey(ReadOnlySpan<byte> pairingSecret, ReadOnlySpan<byte> salt, string info)
    {
        byte[] key = new byte[32];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, pairingSecret, key, salt, System.Text.Encoding.UTF8.GetBytes(info));
        return key;
    }

    private static byte[] BuildAad(string prefix, params ReadOnlySpan<byte[]> parts)
    {
        byte[] p = System.Text.Encoding.UTF8.GetBytes(prefix);
        int total = p.Length;
        foreach (var part in parts) total += part.Length;
        byte[] aad = new byte[total];
        p.CopyTo(aad, 0);
        int pos = p.Length;
        foreach (var part in parts) { part.CopyTo(aad, pos); pos += part.Length; }
        return aad;
    }

    private static byte[] SealAesGcm(
        ReadOnlySpan<byte> pairingSecret, ReadOnlySpan<byte> salt, string info, byte[] plaintext, byte[] aad)
    {
        byte[] key = DeriveAesKey(pairingSecret, salt, info);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] cipher = new byte[plaintext.Length];
        byte[] tag = new byte[16];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plaintext, cipher, tag, aad);
            byte[] result = new byte[12 + cipher.Length + 16];
            nonce.CopyTo(result, 0);
            cipher.CopyTo(result, 12);
            tag.CopyTo(result, 12 + cipher.Length);
            return result;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static byte[] OpenAesGcm(
        ReadOnlySpan<byte> pairingSecret, ReadOnlySpan<byte> salt, string info, ReadOnlySpan<byte> envelope, byte[] aad)
    {
        if (envelope.Length < 12 + 1 + 16) throw new CryptographicException("Ciphertext truncated.");
        byte[] key = DeriveAesKey(pairingSecret, salt, info);
        byte[] nonce = envelope[..12].ToArray();
        int cipherLen = envelope.Length - 12 - 16;
        byte[] plain = new byte[cipherLen];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, envelope.Slice(12, cipherLen), envelope[(12 + cipherLen)..], plain, aad);
            return plain;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromBase64Url(string input)
    {
        string padded = input.Replace('-', '+').Replace('_', '/') + ((input.Length % 4) switch { 2 => "==", 3 => "=", _ => "" });
        return Convert.FromBase64String(padded);
    }
}
