using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Transport;

namespace Yinwyr.Desktop;

[SupportedOSPlatform("windows")]
internal sealed unsafe partial class WindowsPasskeys(nint windowHandle) : IAccountPasskeys
{
    private const uint UserVerificationRequired = 1;
    private const uint AttestationNone = 1;
    private static readonly SemaphoreSlim CeremonyGate = new(1, 1);

    public static bool PlatformAvailable
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            try { return WebAuthNGetApiVersionNumber() >= 3 && WebAuthNIsUserVerifyingPlatformAuthenticatorAvailable(out int ready) == 0 && ready != 0; }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return false; }
        }
    }

    public Task<PasskeyCreation> CreateAsync(string rpId, byte[] accountId, string handle, byte[] challenge, CancellationToken ct) =>
        RunCeremonyAsync(() => Create(rpId, accountId, handle, challenge, ct), ct);

    public Task<PasskeyAssertion> AssertAsync(string rpId, byte[] credentialId, byte[] challenge, CancellationToken ct) =>
        RunCeremonyAsync(() => Assert(rpId, credentialId, challenge, ct), ct);

    private Task<T> RunCeremonyAsync<T>(Func<T> action, CancellationToken ct) => Task.Run(() =>
    {
        CeremonyGate.Wait(ct);
        try { return action(); }
        finally { CeremonyGate.Release(); }
    }, ct);

    private PasskeyCreation Create(string rpId, byte[] accountId, string handle, byte[] challenge, CancellationToken ct)
    {
        EnsureReady(rpId, challenge, ct);
        if (accountId.Length != 32 || !HandleRules.IsValidNormalized(handle)) throw new ArgumentException("Invalid account.");
        byte[] clientData = ClientData("webauthn.create", rpId, challenge);
        CheckResult(WebAuthNGetCancellationId(out Guid cancellationId));
        Guid cancelCopy = cancellationId;
        using var registration = ct.Register(() => Cancel(ref cancelCopy));
        ct.ThrowIfCancellationRequested();
        fixed (char* rp = rpId, name = "YINWYR", userName = handle, credentialType = "public-key", sha = "SHA-256")
        fixed (byte* account = accountId, json = clientData)
        {
            var relyingParty = new RpEntity { Version = 1, Id = rp, Name = name };
            var user = new UserEntity { Version = 1, IdLength = (uint)accountId.Length, Id = account, Name = userName, DisplayName = userName };
            var algorithm = new CoseParameter { Version = 1, Type = credentialType, Algorithm = -7 };
            var algorithms = new CoseParameters { Count = 1, Parameters = &algorithm };
            var client = new ClientDataNative { Version = 1, Length = (uint)clientData.Length, Data = json, HashAlgorithm = sha };
            var options = new MakeOptions { Version = 2, Timeout = 90000, Attachment = 0, ResidentKey = 1,
                Verification = UserVerificationRequired, Attestation = AttestationNone, CancellationId = &cancellationId };
            AttestationNative* result = null;
            try
            {
                int hr = WebAuthNAuthenticatorMakeCredential(windowHandle, &relyingParty, &user, &algorithms, &client, &options, &result);
                ct.ThrowIfCancellationRequested();
                CheckResult(hr);
                if (result is null || result->Version < 1 || result->Format is null || new string(result->Format) != "none")
                    throw new InvalidDataException("Authenticator did not return a privacy-preserving registration.");
                byte[] authData = Copy(result->AuthData, result->AuthDataLength, 56, 4096);
                byte[] credentialId = Copy(result->CredentialId, result->CredentialIdLength, 1, 1023);
                byte[] publicKey = ReadCredential(authData, rpId, credentialId);
                using var empty = new CborCanonicalWriter();
                empty.WriteMapHeader(0);
                using var attestation = new CborCanonicalWriter();
                attestation.WriteCanonicalMap([
                    (CborCanonicalWriter.EncodeText("fmt"), CborCanonicalWriter.EncodeText("none")),
                    (CborCanonicalWriter.EncodeText("authData"), CborCanonicalWriter.EncodeBytes(authData)),
                    (CborCanonicalWriter.EncodeText("attStmt"), empty.ToArray())
                ]);
                return new PasskeyCreation(credentialId, publicKey, attestation.ToArray(), clientData);
            }
            finally { if (result is not null) WebAuthNFreeCredentialAttestation(result); }
        }
    }

    private PasskeyAssertion Assert(string rpId, byte[] credentialId, byte[] challenge, CancellationToken ct)
    {
        EnsureReady(rpId, challenge, ct);
        if (credentialId.Length is < 1 or > 1023) throw new ArgumentException("Invalid credential.");
        byte[] clientData = ClientData("webauthn.get", rpId, challenge);
        CheckResult(WebAuthNGetCancellationId(out Guid cancellationId));
        Guid cancelCopy = cancellationId;
        using var registration = ct.Register(() => Cancel(ref cancelCopy));
        ct.ThrowIfCancellationRequested();
        fixed (char* rp = rpId, credentialType = "public-key", sha = "SHA-256")
        fixed (byte* id = credentialId, json = clientData)
        {
            var allowed = new Credential { Version = 1, Length = (uint)credentialId.Length, Id = id, Type = credentialType };
            var client = new ClientDataNative { Version = 1, Length = (uint)clientData.Length, Data = json, HashAlgorithm = sha };
            var options = new GetOptions { Version = 3, Timeout = 90000, CredentialList = new CredentialList { Count = 1, Values = &allowed },
                Attachment = 0, Verification = UserVerificationRequired, CancellationId = &cancellationId };
            AssertionNative* result = null;
            try
            {
                int hr = WebAuthNAuthenticatorGetAssertion(windowHandle, rp, &client, &options, &result);
                ct.ThrowIfCancellationRequested();
                CheckResult(hr);
                if (result is null || result->Version < 1) throw new InvalidDataException("Missing authenticator assertion.");
                byte[] returnedId = Copy(result->Credential.Id, result->Credential.Length, 1, 1023);
                if (!returnedId.AsSpan().SequenceEqual(credentialId)) throw new InvalidDataException("Unexpected credential.");
                byte[] auth = Copy(result->AuthData, result->AuthDataLength, 37, 37);
                CheckAuthData(auth, rpId, false);
                return new PasskeyAssertion(returnedId, auth, clientData, Copy(result->Signature, result->SignatureLength, 8, 80));
            }
            finally { if (result is not null) WebAuthNFreeAssertion(result); }
        }
    }

    private void EnsureReady(string rpId, byte[] challenge, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows() || WebAuthNGetApiVersionNumber() < 3 || windowHandle == 0)
            throw new CryptographicException("A native Windows authenticator is required.");
        if (challenge.Length != 32 || rpId.Length > 253 || Uri.CheckHostName(rpId) != UriHostNameType.Dns ||
            rpId != rpId.ToLowerInvariant() || rpId.Any(c => c > 127))
            throw new ArgumentException("Invalid relying party or challenge.");
    }

    private static byte[] ClientData(string type, string rpId, byte[] challenge)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("type", type);
            json.WriteString("challenge", Convert.ToBase64String(challenge).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
            json.WriteString("origin", "https://" + rpId);
            json.WriteBoolean("crossOrigin", false);
            json.WriteEndObject();
        }
        return buffer.ToArray();
    }

    private static void CheckAuthData(ReadOnlySpan<byte> data, string rpId, bool creation)
    {
        if (data.Length < 37 || !data[..32].SequenceEqual(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(rpId))))
            throw new InvalidDataException("Authenticator returned another relying party.");
        byte flags = data[32];
        if ((flags & 5) != 5 || ((flags & 0x40) != 0) != creation || (flags & 0xa2) != 0 ||
            (flags & 0x18) == 0x10)
            throw new InvalidDataException("Authenticator did not verify the user or returned unsupported flags.");
    }

    private static byte[] ReadCredential(byte[] auth, string rpId, byte[] credentialId)
    {
        CheckAuthData(auth, rpId, true);
        int length = BinaryPrimitives.ReadUInt16BigEndian(auth.AsSpan(53, 2));
        if (length != credentialId.Length || 55 + length >= auth.Length || !auth.AsSpan(55, length).SequenceEqual(credentialId))
            throw new InvalidDataException("Invalid attested credential.");
        var r = new CborCanonicalReader(auth.AsSpan(55 + length));
        if (r.ReadMapHeader(5) != 5 || r.ReadInt32() != 1 || r.ReadInt32() != 2 ||
            r.ReadInt32() != 3 || r.ReadInt32() != -7 || r.ReadInt32() != -1 || r.ReadInt32() != 1 ||
            r.ReadInt32() != -2) throw new InvalidDataException("Unexpected credential key algorithm.");
        var x = r.ReadBytes(32);
        if (x.Length != 32 || r.ReadInt32() != -3) throw new InvalidDataException("Invalid credential key.");
        var y = r.ReadBytes(32);
        r.EnsureConsumed();
        if (y.Length != 32) throw new InvalidDataException("Invalid credential key.");
        byte[] key = new byte[65];
        key[0] = 4;
        x.CopyTo(key.AsSpan(1));
        y.CopyTo(key.AsSpan(33));
        return key;
    }

    private static byte[] Copy(byte* pointer, uint length, int min, int max)
    {
        if (pointer is null || length < min || length > max) throw new InvalidDataException("Invalid native authenticator result.");
        return new ReadOnlySpan<byte>(pointer, (int)length).ToArray();
    }

    private static void CheckResult(int hr)
    {
        if (unchecked((uint)hr) is 0x80090036 or 0x800704C7)
            throw new OperationCanceledException("Windows authentication cancelled.");
        if (hr != 0) throw new CryptographicException($"Windows authenticator operation failed (0x{hr:X8}).");
    }

    private static void Cancel(ref Guid id) => _ = WebAuthNCancelCurrentOperation(ref id);

    // Versioned prefixes from webauthn.h. No platform-owned pointer survives the native call.
    [StructLayout(LayoutKind.Sequential)] private struct RpEntity { public uint Version; public char* Id, Name, Icon; }
    [StructLayout(LayoutKind.Sequential)] private struct UserEntity { public uint Version, IdLength; public byte* Id; public char* Name, Icon, DisplayName; }
    [StructLayout(LayoutKind.Sequential)] private struct CoseParameter { public uint Version; public char* Type; public int Algorithm; }
    [StructLayout(LayoutKind.Sequential)] private struct CoseParameters { public uint Count; public CoseParameter* Parameters; }
    [StructLayout(LayoutKind.Sequential)] private struct ClientDataNative { public uint Version, Length; public byte* Data; public char* HashAlgorithm; }
    [StructLayout(LayoutKind.Sequential)] private struct Credential { public uint Version, Length; public byte* Id; public char* Type; }
    [StructLayout(LayoutKind.Sequential)] private struct CredentialList { public uint Count; public Credential* Values; }
    [StructLayout(LayoutKind.Sequential)] private struct Extensions { public uint Count; public nint Values; }
    [StructLayout(LayoutKind.Sequential)] private struct MakeOptions
    {
        public uint Version, Timeout;
        public CredentialList CredentialList;
        public Extensions Extensions;
        public uint Attachment;
        public int ResidentKey;
        public uint Verification, Attestation, Flags;
        public Guid* CancellationId;
    }
    [StructLayout(LayoutKind.Sequential)] private struct GetOptions
    {
        public uint Version, Timeout;
        public CredentialList CredentialList;
        public Extensions Extensions;
        public uint Attachment, Verification, Flags;
        public char* AppId;
        public int* AppIdUsed;
        public Guid* CancellationId;
    }
    [StructLayout(LayoutKind.Sequential)] private struct AttestationNative
    {
        public uint Version;
        public char* Format;
        public uint AuthDataLength;
        public byte* AuthData;
        public uint AttestationLength;
        public byte* Attestation;
        public uint DecodeType;
        public nint Decoded;
        public uint ObjectLength;
        public byte* Object;
        public uint CredentialIdLength;
        public byte* CredentialId;
    }
    [StructLayout(LayoutKind.Sequential)] private struct AssertionNative
    {
        public uint Version, AuthDataLength;
        public byte* AuthData;
        public uint SignatureLength;
        public byte* Signature;
        public Credential Credential;
    }

    [LibraryImport("webauthn.dll")] private static partial uint WebAuthNGetApiVersionNumber();
    [LibraryImport("webauthn.dll")] private static partial int WebAuthNIsUserVerifyingPlatformAuthenticatorAvailable(out int available);
    [LibraryImport("webauthn.dll")] private static partial int WebAuthNGetCancellationId(out Guid id);
    [LibraryImport("webauthn.dll")] private static partial int WebAuthNCancelCurrentOperation(ref Guid id);
    [LibraryImport("webauthn.dll")] private static partial int WebAuthNAuthenticatorMakeCredential(nint window, RpEntity* rp, UserEntity* user, CoseParameters* algorithms, ClientDataNative* client, MakeOptions* options, AttestationNative** result);
    [LibraryImport("webauthn.dll")] private static partial int WebAuthNAuthenticatorGetAssertion(nint window, char* rp, ClientDataNative* client, GetOptions* options, AssertionNative** result);
    [LibraryImport("webauthn.dll")] private static partial void WebAuthNFreeCredentialAttestation(AttestationNative* result);
    [LibraryImport("webauthn.dll")] private static partial void WebAuthNFreeAssertion(AssertionNative* result);
}
