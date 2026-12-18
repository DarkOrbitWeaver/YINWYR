#if DEBUG
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Threading;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Transport;
using Yinwyr.Views;

namespace Yinwyr;

internal sealed class LocalWorkerProfile(string directory, Uri endpoint, byte[] witnessSeed, byte[] witnessPublicKey)
{
    internal static readonly Uri ServiceOrigin = new("https://yinwyr.test");
    internal static readonly Uri LoopbackEndpoint = new("http://127.0.0.1:8787");
    private static readonly Uri WitnessOrigin = new("https://witness.test");
    private const string RpId = "yinwyr.test";

    internal string AccountDirectory => Path.Combine(directory, "account");
    internal IAccountPasskeys CreatePasskeys() => new DevPasskeys(Path.Combine(directory, "passkey.json"));
    internal IVaultKeyProtector CreateProtector() => new DevFileVaultProtector(Path.Combine(directory, "protector.key"));
    internal HttpMessageHandler CreateWireHandler() => new LoopbackWireHandler(endpoint);

    internal HttpFreshnessWitness CreateWitness()
    {
        var directoryClient = new YinwyrWireClient(ServiceOrigin, handler: CreateWireHandler());
        return new HttpFreshnessWitness(WitnessOrigin, witnessPublicKey, handler: new LocalWitnessHandler(directoryClient, witnessSeed));
    }

    internal static (byte[] Seed, byte[] PublicKey) ReadWitnessKeys(string file)
    {
        string[] lines = File.ReadAllLines(file);
        if (lines.Length != 2) throw new InvalidDataException("Invalid local witness key file.");
        byte[] seed = Convert.FromBase64String(lines[0]);
        byte[] publicKey = Convert.FromBase64String(lines[1]);
        if (seed.Length != SignaturePrimitives.MlDsa44SeedSize || publicKey.Length != SignaturePrimitives.MlDsa44PublicKeySize)
            throw new InvalidDataException("Invalid local witness key length.");
        return (seed, publicKey);
    }

    internal AccountHost.DebugHooks CreateHooks(
        Func<AccountHost?> getHost, bool autoUnlock, Action<AccountHost, AppShellView>? runAudit = null,
        bool allowImportedTestVault = false)
    {
        Task? wakeTask = null;
        CancellationTokenSource? wakeCancellation = null;
        bool autoUnlockAttempted = false;

        void StopWakeChannel()
        {
            var cancellation = wakeCancellation;
            wakeCancellation = null;
            cancellation?.Cancel();
        }

        void StartWakeChannel(AccountHost host)
        {
            StopWakeChannel();
            wakeCancellation = new CancellationTokenSource();
            wakeTask = RunWakeChannelAsync(host, wakeTask, wakeCancellation);
        }

        async Task RunWakeChannelAsync(AccountHost host, Task? previous, CancellationTokenSource cancellation)
        {
            var ct = cancellation.Token;
            try
            {
                if (previous is not null) await previous;
                int retrySeconds = 2;
                while (!ct.IsCancellationRequested)
                {
                    long started = Environment.TickCount64;
                    try { await host.DebugListenForInboxAsync(ct); }
                    catch (Exception ex) when (ex is HttpRequestException or IOException or System.Net.WebSockets.WebSocketException or
                        InvalidOperationException or InvalidDataException or OperationCanceledException or CryptographicException)
                    {
                        if (!ct.IsCancellationRequested)
                            Trace.WriteLine($"Local Worker wake channel disconnected ({ex.GetType().Name}).");
                    }
                    if (Environment.TickCount64 - started >= 30_000) retrySeconds = 2;
                    await Task.Delay(TimeSpan.FromSeconds(retrySeconds), ct);
                    retrySeconds = Math.Min(30, retrySeconds * 2);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
            finally
            {
                if (ReferenceEquals(wakeCancellation, cancellation)) wakeCancellation = null;
                cancellation.Dispose();
            }
        }

        return new AccountHost.DebugHooks
        {
            CreateWireHandler = CreateWireHandler,
            CreateWitness = CreateWitness,
            OverrideProtector = _ => CreateProtector(),
            AllowImportedTestVault = allowImportedTestVault,
            AutoConfirmRecovery = true,
            OnEntryShown = host =>
            {
                StopWakeChannel();
                if (!autoUnlock || autoUnlockAttempted || !host.DebugHasVault) return;
                autoUnlockAttempted = true;
                Dispatcher.UIThread.Post(host.DebugStartOpen);
            },
            OnWorkspaceOpened = (shell, _, _) =>
            {
                if (getHost() is not { } host) return;
                if (runAudit is not null)
                {
                    runAudit(host, shell);
                    return;
                }
                shell.AttachedToVisualTree += (_, _) => StartWakeChannel(host);
                shell.DetachedFromVisualTree += (_, _) => StopWakeChannel();
                StartWakeChannel(host);
            }
        };
    }

    // Local test vaults use a file key in place of platform key protection.
    private sealed class DevFileVaultProtector(string keyPath) : IVaultKeyProtector
    {
        public PlatformQualificationReport ProbeQualification() =>
            OperatingSystem.IsAndroid()
                ? new(KeyProtectionKind.SoftwareTestOnly, false, false, "Imported local Worker test key")
                : new(KeyProtectionKind.ExternalSecret, false, false, "Debug-only local file protector", true);

        public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            byte[] kek = File.Exists(keyPath) ? ReadKey() : CreateKey();
            try
            {
                byte[] output = new byte[12 + 16 + secretKey.Length];
                RandomNumberGenerator.Fill(output.AsSpan(0, 12));
                using var aes = new AesGcm(kek, 16);
                aes.Encrypt(output.AsSpan(0, 12), secretKey, output.AsSpan(12 + 16), output.AsSpan(12, 16), purposeContext);
                return Task.FromResult(output);
            }
            finally { CryptographicOperations.ZeroMemory(kek); }
        }

        public Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (wrappedBlob.Length < 29) throw new CryptographicException("Invalid dev key envelope.");
            byte[] kek = ReadKey();
            try
            {
                byte[] plain = new byte[wrappedBlob.Length - 28];
                using var aes = new AesGcm(kek, 16);
                aes.Decrypt(wrappedBlob.AsSpan(0, 12), wrappedBlob.AsSpan(28), wrappedBlob.AsSpan(12, 16), plain, purposeContext);
                return Task.FromResult(plain);
            }
            finally { CryptographicOperations.ZeroMemory(kek); }
        }

        private byte[] ReadKey()
        {
            byte[] bytes = Convert.FromBase64String(File.ReadAllText(keyPath).Trim());
            if (bytes.Length == 32) return bytes;
            CryptographicOperations.ZeroMemory(bytes);
            throw new CryptographicException("Invalid local test protector key.");
        }

        private byte[] CreateKey()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
            byte[] generated = RandomNumberGenerator.GetBytes(32);
            File.WriteAllText(keyPath, Convert.ToBase64String(generated));
            return generated;
        }
    }

    // Each test profile keeps its own software passkey on disk.
    private sealed class DevPasskeys(string path) : IAccountPasskeys
    {
        public Task<PasskeyCreation> CreateAsync(string rpId, byte[] accountId, string handle, byte[] challenge, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (rpId != RpId) throw new InvalidOperationException("Unexpected RP ID.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            byte[] credId = RandomNumberGenerator.GetBytes(32);
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            File.WriteAllLines(path, [
                Convert.ToBase64String(credId),
                Convert.ToBase64String(key.ExportPkcs8PrivateKey())
            ]);

            var p = key.ExportParameters(false);
            byte[] raw = [4, .. p.Q.X!, .. p.Q.Y!];
            using var cose = new CborCanonicalWriter();
            cose.WriteMapHeader(5);
            cose.WriteInt(1); cose.WriteInt(2); cose.WriteInt(3); cose.WriteInt(-7);
            cose.WriteInt(-1); cose.WriteInt(1); cose.WriteInt(-2); cose.WriteBytes(p.Q.X!);
            cose.WriteInt(-3); cose.WriteBytes(p.Q.Y!);

            byte[] prefix = new byte[55];
            AuthData(creation: true).CopyTo(prefix, 0);
            BinaryPrimitives.WriteUInt16BigEndian(prefix.AsSpan(53), (ushort)credId.Length);
            byte[] auth = [.. prefix, .. credId, .. cose.ToArray()];
            using var att = new CborCanonicalWriter();
            using var empty = new CborCanonicalWriter(); empty.WriteMapHeader(0);
            att.WriteCanonicalMap([
                (CborCanonicalWriter.EncodeText("fmt"), CborCanonicalWriter.EncodeText("none")),
                (CborCanonicalWriter.EncodeText("authData"), CborCanonicalWriter.EncodeBytes(auth)),
                (CborCanonicalWriter.EncodeText("attStmt"), empty.ToArray())
            ]);
            return Task.FromResult(new PasskeyCreation(credId, raw, att.ToArray(), ClientData("webauthn.create", challenge)));
        }

        public Task<PasskeyAssertion> AssertAsync(string rpId, byte[] credentialId, byte[] challenge, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (rpId != RpId) throw new InvalidOperationException("Unexpected RP ID.");
            string[] lines = File.ReadAllLines(path);
            if (lines.Length != 2) throw new InvalidOperationException("Missing dev passkey.");
            if (!Convert.FromBase64String(lines[0]).SequenceEqual(credentialId))
                throw new InvalidOperationException("Passkey credential mismatch.");
            using var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(lines[1]), out _);
            byte[] auth = AuthData(creation: false);
            byte[] data = ClientData("webauthn.get", challenge);
            byte[] signed = [.. auth, .. SHA256.HashData(data)];
            byte[] sig = key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return Task.FromResult(new PasskeyAssertion(credentialId, auth, data, sig));
        }

        private static byte[] AuthData(bool creation)
        {
            byte[] auth = new byte[37];
            SHA256.HashData(Encoding.UTF8.GetBytes(RpId)).CopyTo(auth, 0);
            auth[32] = creation ? (byte)0x45 : (byte)0x05;
            return auth;
        }

        private static byte[] ClientData(string type, byte[] challenge)
        {
            using var output = new MemoryStream();
            using (var w = new Utf8JsonWriter(output))
            {
                w.WriteStartObject();
                w.WriteString("type", type);
                w.WriteString("challenge", Convert.ToBase64String(challenge).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
                w.WriteString("origin", "https://" + RpId);
                w.WriteEndObject();
            }
            return output.ToArray();
        }
    }

    // Send local Worker requests directly so a system proxy cannot see them.
    private sealed class LoopbackWireHandler(Uri endpoint) : DelegatingHandler(
        new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri;
            if (uri is null || !endpoint.IsLoopback || endpoint.Scheme != Uri.UriSchemeHttp)
                throw new InvalidOperationException("Dev request escaped configured loopback endpoint.");

            // The wake socket upgrade is the only wss request. It reaches the loopback Worker as ws.
            if (request.Method == HttpMethod.Get && uri.AbsoluteUri == "wss://yinwyr.test/v1/socket")
            {
                request.RequestUri = new UriBuilder(new Uri(endpoint, "/v1/socket")) { Scheme = "ws" }.Uri;
                return base.SendAsync(request, ct);
            }

            if (uri.GetLeftPart(UriPartial.Authority) != ServiceOrigin.GetLeftPart(UriPartial.Authority))
                throw new InvalidOperationException("Dev request escaped configured loopback endpoint.");
            request.RequestUri = new Uri(endpoint.GetLeftPart(UriPartial.Authority) + uri.PathAndQuery);
            return base.SendAsync(request, ct);
        }
    }

    // This test witness signs the same local Worker's view for the client.
    private sealed class LocalWitnessHandler(YinwyrWireClient directory, byte[] signingSeed) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsoluteUri != "https://witness.test/v1/witness/head")
                throw new InvalidOperationException("Unexpected witness request.");
            byte[] body = await request.Content!.ReadAsByteArrayAsync(ct);
            var r = new CborCanonicalReader(body);
            if (r.ReadMapHeader(3) != 3 || r.ReadInt32() != 1) throw new InvalidDataException();
            byte[] account = r.ReadBytes(32).ToArray();
            if (r.ReadInt32() != 2) throw new InvalidDataException();
            byte[] expectedHead = r.ReadBytes(48).ToArray();
            if (r.ReadInt32() != 3) throw new InvalidDataException();
            byte[] nonce = r.ReadBytes(16).ToArray();
            r.EnsureConsumed();

            var chain = ControlChainState.ReplayLog(await directory.LookupControlLogAsync(account, null, ct));
            if (!chain.HeadDigest.SequenceEqual(expectedHead))
                return new HttpResponseMessage(HttpStatusCode.Conflict);

            var commitment = new WitnessHeadCommitment(account, chain.RecoveryGeneration, chain.Sequence, chain.HeadDigest,
                chain.DeletionFloor, null, nonce, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), []);
            byte[] sig = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, signingSeed,
                FreshnessEvaluator.EncodeWitnessCommitmentBody(commitment));
            using var w = new CborCanonicalWriter();
            w.WriteCanonicalMap([
                (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(account)),
                (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeUInt(chain.RecoveryGeneration)),
                (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeUInt(chain.Sequence)),
                (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeBytes(chain.HeadDigest)),
                (CborCanonicalWriter.EncodeInt(5), CborCanonicalWriter.EncodeUInt(chain.DeletionFloor)),
                (CborCanonicalWriter.EncodeInt(7), CborCanonicalWriter.EncodeBytes(nonce)),
                (CborCanonicalWriter.EncodeInt(8), CborCanonicalWriter.EncodeInt(commitment.WitnessTimestampUnixSeconds)),
                (CborCanonicalWriter.EncodeInt(9), CborCanonicalWriter.EncodeBytes(sig))
            ]);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(w.ToArray())
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") }
                }
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) directory.Dispose();
            base.Dispose(disposing);
        }
    }
}
#endif
