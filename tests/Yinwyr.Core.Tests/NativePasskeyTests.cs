using System.Security.Cryptography;
using System.Text.Json;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class NativePasskeyTests
{
    [Fact]
    public void IndependentUnlockRecordRoundTripsAndRejectsMalformedInput()
    {
        byte[] secret = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        string record = UnlockSecretText.Format(secret);
        Assert.Equal(71, record.Length);
        Assert.True(UnlockSecretText.TryParse(record.ToLowerInvariant(), out var parsed));
        Assert.Equal(secret, parsed);
        Assert.True(UnlockSecretText.TryParse(record.Replace("-", " \n"), out parsed));
        Assert.Equal(secret, parsed);
        Assert.False(UnlockSecretText.TryParse(record.AsSpan(0, record.Length - 1), out parsed));
        Assert.Empty(parsed);
        Assert.False(UnlockSecretText.TryParse(record + "00", out _));
        Assert.False(UnlockSecretText.TryParse(record.Replace('A', 'G'), out _));
    }

    [Fact]
    public void AndroidAssertionPreservesSignedBytesAndRejectsChangedBindings()
    {
        const string rp = "yinwyr.test";
        string origin = "android:apk-key-hash:" + NativePasskeyJson.Base64Url(new byte[32]);
        byte[] challenge = RandomNumberGenerator.GetBytes(32), id = RandomNumberGenerator.GetBytes(32);
        byte[] auth = new byte[37];
        SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rp)).CopyTo(auth, 0);
        auth[32] = 5;
        byte[] client = JsonSerializer.SerializeToUtf8Bytes(new { type = "webauthn.get",
            challenge = NativePasskeyJson.Base64Url(challenge), origin });
        byte[] signature = new byte[64];
        string Encode() => JsonSerializer.Serialize(new { type = "public-key",
            id = NativePasskeyJson.Base64Url(id), rawId = NativePasskeyJson.Base64Url(id),
            response = new { clientDataJSON = NativePasskeyJson.Base64Url(client),
                authenticatorData = NativePasskeyJson.Base64Url(auth), signature = NativePasskeyJson.Base64Url(signature) } });
        Assert.Throws<InvalidDataException>(() => NativePasskeyJson.ReadAssertion("{}", rp, origin, id, challenge));
        Assert.Throws<InvalidDataException>(() => NativePasskeyJson.ReadAssertion("{\"type\":\"public-key\",\"type\":\"public-key\"}", rp, origin, id, challenge));
        byte[] validClient = client;
        client = "{"u8.ToArray();
        Assert.Throws<InvalidDataException>(() => NativePasskeyJson.ReadAssertion(Encode(), rp, origin, id, challenge));
        client = JsonSerializer.SerializeToUtf8Bytes(new { type = "webauthn.get", challenge = NativePasskeyJson.Base64Url(challenge), origin, crossOrigin = true });
        Assert.Throws<InvalidDataException>(() => NativePasskeyJson.ReadAssertion(Encode(), rp, origin, id, challenge));
        client = validClient;
        var parsed = NativePasskeyJson.ReadAssertion(Encode(), rp, origin, id, challenge);
        Assert.Equal(client, parsed.ClientData);
        Assert.Equal(auth, parsed.AuthenticatorData);
        Assert.Equal(signature, parsed.Signature);
        Assert.Throws<InvalidDataException>(() => NativePasskeyJson.ReadAssertion(Encode(), rp, "https://" + rp, id, challenge));
        Assert.Throws<InvalidDataException>(() => NativePasskeyJson.ReadAssertion(Encode(), rp, origin, id, new byte[32]));
        Assert.Throws<InvalidDataException>(() => NativePasskeyJson.ReadAssertion(Encode(), "wrong.test", origin, id, challenge));
        auth[32] = 1;
        Assert.Throws<InvalidDataException>(() => NativePasskeyJson.ReadAssertion(Encode(), rp, origin, id, challenge));
        auth[32] = 0x25;
        Assert.Throws<InvalidDataException>(() => NativePasskeyJson.ReadAssertion(Encode(), rp, origin, id, challenge));
    }
}
