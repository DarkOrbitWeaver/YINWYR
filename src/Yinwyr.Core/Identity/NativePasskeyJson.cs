using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

// Only the signed authenticator bytes are forwarded; JSON is never reconstructed.
public static class NativePasskeyJson
{
    public static string Base64Url(ReadOnlySpan<byte> value) =>
        Convert.ToBase64String(value).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string CreationOptions(string rp, byte[] account, string handle, byte[] challenge)
    {
        if (account.Length != 32 || challenge.Length != 32) throw new ArgumentException("Invalid registration binding.");
        return Write(w =>
        {
            w.WriteString("challenge", Base64Url(challenge));
            w.WriteStartObject("rp"); w.WriteString("id", rp); w.WriteString("name", "YINWYR"); w.WriteEndObject();
            w.WriteStartObject("user"); w.WriteString("id", Base64Url(account)); w.WriteString("name", handle);
            w.WriteString("displayName", handle); w.WriteEndObject();
            w.WriteStartArray("pubKeyCredParams"); w.WriteStartObject(); w.WriteString("type", "public-key");
            w.WriteNumber("alg", -7); w.WriteEndObject(); w.WriteEndArray();
            w.WriteStartObject("authenticatorSelection"); w.WriteString("residentKey", "required");
            w.WriteBoolean("requireResidentKey", true); w.WriteString("userVerification", "required"); w.WriteEndObject();
            w.WriteString("attestation", "none"); w.WriteNumber("timeout", 90000);
        });
    }

    public static string AssertionOptions(string rp, byte[] id, byte[] challenge)
    {
        if (id.Length is < 1 or > 1023 || challenge.Length != 32) throw new ArgumentException("Invalid assertion binding.");
        return Write(w =>
        {
            w.WriteString("rpId", rp); w.WriteString("challenge", Base64Url(challenge));
            w.WriteString("userVerification", "required"); w.WriteNumber("timeout", 90000);
            w.WriteStartArray("allowCredentials"); w.WriteStartObject(); w.WriteString("type", "public-key");
            w.WriteString("id", Base64Url(id)); w.WriteEndObject(); w.WriteEndArray();
        });
    }

    public static PasskeyCreation ReadCreation(string json, string rp, string origin, byte[] challenge)
    {
        if (challenge.Length != 32) throw Invalid();
        using var doc = Parse(json);
        var response = Fields(doc.RootElement);
        byte[] id = ReadId(response);
        var fields = Fields(Required(response, "response"));
        byte[] client = Decode(Required(fields, "clientDataJSON"), 1, 4096);
        CheckClient(client, "webauthn.create", origin, challenge);
        byte[] att = Decode(Required(fields, "attestationObject"), 1, 8192);
        var r = new CborCanonicalReader(att);
        if (r.ReadMapHeader(3) != 3) throw Invalid();
        byte[]? auth = null;
        bool none = false, empty = false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < 3; i++)
        {
            string key = r.ReadText(16);
            if (!seen.Add(key)) throw Invalid();
            switch (key)
            {
                case "fmt": none = r.ReadText(16) == "none"; break;
                case "attStmt": empty = r.ReadMapHeader(0) == 0; break;
                case "authData": auth = r.ReadBytes(4096).ToArray(); break;
                default: throw Invalid();
            }
        }
        r.EnsureConsumed();
        if (!none || !empty || auth is null || auth.Length < 56) throw Invalid();
        CheckAuth(auth, rp, true);
        int len = BinaryPrimitives.ReadUInt16BigEndian(auth.AsSpan(53, 2));
        if (len != id.Length || 55 + len >= auth.Length || !auth.AsSpan(55, len).SequenceEqual(id)) throw Invalid();
        var cose = new CborCanonicalReader(auth.AsSpan(55 + len));
        if (cose.ReadMapHeader(5) != 5 || cose.ReadInt32() != 1 || cose.ReadInt32() != 2 ||
            cose.ReadInt32() != 3 || cose.ReadInt32() != -7 || cose.ReadInt32() != -1 || cose.ReadInt32() != 1 ||
            cose.ReadInt32() != -2) throw Invalid();
        byte[] x = cose.ReadBytes(32).ToArray();
        if (cose.ReadInt32() != -3) throw Invalid();
        byte[] y = cose.ReadBytes(32).ToArray();
        cose.EnsureConsumed();
        if (x.Length != 32 || y.Length != 32) throw Invalid();
        using var writer = new CborCanonicalWriter();
        writer.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeText("fmt"), CborCanonicalWriter.EncodeText("none")),
            (CborCanonicalWriter.EncodeText("attStmt"), new byte[] { 0xa0 }),
            (CborCanonicalWriter.EncodeText("authData"), CborCanonicalWriter.EncodeBytes(auth))
        ]);
        return new PasskeyCreation(id, [4, ..x, ..y], writer.ToArray(), client);
    }

    public static PasskeyAssertion ReadAssertion(string json, string rp, string origin, byte[] id, byte[] challenge)
    {
        if (challenge.Length != 32 || id.Length is < 1 or > 1023) throw Invalid();
        using var doc = Parse(json);
        var response = Fields(doc.RootElement);
        if (!ReadId(response).AsSpan().SequenceEqual(id)) throw Invalid();
        var fields = Fields(Required(response, "response"));
        byte[] client = Decode(Required(fields, "clientDataJSON"), 1, 4096);
        CheckClient(client, "webauthn.get", origin, challenge);
        byte[] auth = Decode(Required(fields, "authenticatorData"), 37, 37);
        CheckAuth(auth, rp, false);
        return new PasskeyAssertion(id, auth, client, Decode(Required(fields, "signature"), 8, 80));
    }

    private static string Write(Action<Utf8JsonWriter> action)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        { w.WriteStartObject(); action(w); w.WriteEndObject(); }
        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static JsonDocument Parse(string json)
    {
        if (json.Length is < 1 or > 32768) throw Invalid();
        try { return JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 12 }); }
        catch (JsonException) { throw Invalid(); }
    }

    private static Dictionary<string, JsonElement> Fields(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) throw Invalid();
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var field in value.EnumerateObject())
            if (!fields.TryAdd(field.Name, field.Value)) throw Invalid();
        return fields;
    }

    private static JsonElement Required(Dictionary<string, JsonElement> fields, string key) =>
        fields.TryGetValue(key, out var value) ? value : throw Invalid();

    private static byte[] ReadId(Dictionary<string, JsonElement> fields)
    {
        if (String(Required(fields, "type")) != "public-key") throw Invalid();
        byte[] id = Decode(Required(fields, "rawId"), 1, 1023);
        if (String(Required(fields, "id")) != Base64Url(id)) throw Invalid();
        return id;
    }

    private static string String(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? value.GetString()! : throw Invalid();

    private static byte[] Decode(JsonElement value, int min, int max)
    {
        string text = String(value);
        if (text.Length > (max * 4 + 2) / 3) throw Invalid();
        byte[] bytes;
        try { bytes = Convert.FromBase64String(text.Replace('-', '+').Replace('_', '/') + new string('=', (4 - text.Length % 4) % 4)); }
        catch (FormatException) { throw Invalid(); }
        if (bytes.Length < min || bytes.Length > max || Base64Url(bytes) != text) throw Invalid();
        return bytes;
    }

    private static JsonDocument ParseClient(byte[] data)
    {
        try { return JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 12 }); }
        catch (JsonException) { throw Invalid(); }
    }

    private static void CheckClient(byte[] data, string type, string origin, byte[] challenge)
    {
        using var doc = ParseClient(data);
        var fields = Fields(doc.RootElement);
        if (String(Required(fields, "type")) != type || String(Required(fields, "origin")) != origin ||
            String(Required(fields, "challenge")) != Base64Url(challenge) ||
            (fields.TryGetValue("crossOrigin", out var cross) && cross.ValueKind != JsonValueKind.False) ||
            fields.ContainsKey("topOrigin")) throw Invalid();
    }

    private static void CheckAuth(ReadOnlySpan<byte> auth, string rp, bool creation)
    {
        byte flags = auth[32];
        if (!auth[..32].SequenceEqual(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rp))) ||
            (flags & 5) != 5 || ((flags & 0x40) != 0) != creation || (flags & 0xa2) != 0 ||
            (flags & 0x18) == 0x10) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("Invalid native passkey response.");
}
