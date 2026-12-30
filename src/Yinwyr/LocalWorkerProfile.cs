#if DEBUG
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Avalonia.Threading;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Transport;
using Yinwyr.Views;

namespace Yinwyr;

internal sealed class LocalWorkerProfile(string directory, Uri endpoint, byte[] witnessSeed, byte[] witnessPublicKey,
    Uri? serviceOrigin = null, string? stagingAccessKey = null, bool deviceLocalTestProtection = false)
{
    internal static readonly Uri TestOrigin = new("https://yinwyr.test");
    internal static readonly Uri LoopbackEndpoint = new("http://127.0.0.1:8787");
    private static readonly Uri WitnessOrigin = new("https://witness.test");

    internal Uri ServiceOrigin { get; } = serviceOrigin ?? TestOrigin;
    internal string AccountDirectory => Path.Combine(directory, "account");
    internal IVaultKeyProtector CreateProtector() => new DevFileVaultProtector(Path.Combine(directory, "protector.key"), deviceLocalTestProtection);
    internal HttpMessageHandler CreateWireHandler() => new DevWireHandler(endpoint, ServiceOrigin, stagingAccessKey);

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
        bool autoUnlockAttempted = false;

        return new AccountHost.DebugHooks
        {
            CreateWireHandler = CreateWireHandler,
            CreateWitness = CreateWitness,
            OverrideProtector = _ => CreateProtector(),
            AllowImportedTestVault = allowImportedTestVault,
            AutoConfirmRecovery = Environment.GetEnvironmentVariable("YINWYR_SHOW_RECOVERY") != "1",
            OnEntryShown = host =>
            {
                if (!autoUnlock || autoUnlockAttempted) return;
                autoUnlockAttempted = true;
                if (host.DebugHasVault) Dispatcher.UIThread.Post(host.DebugStartOpen);
            },
            OnWorkspaceOpened = (shell, _, _) =>
            {
                if (getHost() is { } host && runAudit is not null) runAudit(host, shell);
            }
        };
    }
    // Local test vaults use a file key in place of platform key protection.
    private sealed class DevFileVaultProtector(string keyPath, bool deviceLocalTestProtection = false) : IVaultKeyProtector
    {
        public PlatformQualificationReport ProbeQualification() =>
            OperatingSystem.IsAndroid()
                ? deviceLocalTestProtection
                    ? new(KeyProtectionKind.DeviceLocalKey, false, false,
                        "Debug staging local file key (Debug only)", IsDeviceLocalProtectionQualified: true)
                    : new(KeyProtectionKind.SoftwareTestOnly, false, false, "Imported local Worker test key")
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

        public Task DestroyAsync(CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            if (File.Exists(keyPath)) File.Delete(keyPath);
            return Task.CompletedTask;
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

    // Debug requests go to a loopback dev Worker or a real HTTPS staging Worker.
    private sealed class DevWireHandler : DelegatingHandler
    {
        private readonly Uri endpoint;
        private readonly Uri serviceOrigin;
        private readonly string? stagingAccessKey;

        public DevWireHandler(Uri endpoint, Uri serviceOrigin, string? stagingAccessKey)
            : base(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            this.endpoint = endpoint;
            this.serviceOrigin = serviceOrigin;
            this.stagingAccessKey = stagingAccessKey;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri ?? throw new InvalidOperationException("Dev request had no URI.");
            if (!string.Equals(uri.Host, serviceOrigin.Host, StringComparison.OrdinalIgnoreCase) ||
                uri.Port != serviceOrigin.Port)
                throw new InvalidOperationException("Dev request escaped configured service origin.");

            if (endpoint.IsLoopback)
            {
                if (endpoint.Scheme != Uri.UriSchemeHttp)
                    throw new InvalidOperationException("Loopback dev endpoint must use HTTP.");
                // The wake socket upgrade is the only wss request. It reaches the loopback Worker as ws.
                if (request.Method == HttpMethod.Get && uri.AbsolutePath == "/v1/socket")
                    request.RequestUri = new UriBuilder(new Uri(endpoint, "/v1/socket")) { Scheme = "ws" }.Uri;
                else
                    request.RequestUri = new Uri(endpoint.GetLeftPart(UriPartial.Authority) + uri.PathAndQuery);
            }
            else
            {
                if (endpoint.Scheme != Uri.UriSchemeHttps || endpoint != serviceOrigin)
                    throw new InvalidOperationException("Staging dev endpoint must be HTTPS and match the service origin.");
                if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != "wss")
                    throw new InvalidOperationException("Staging dev requests must use HTTPS or WSS.");
            }
            if (!string.IsNullOrEmpty(stagingAccessKey))
            {
                request.Headers.Remove("X-Yinwyr-Staging");
                request.Headers.TryAddWithoutValidation("X-Yinwyr-Staging", stagingAccessKey);
            }
            return base.SendAsync(request, ct);
        }
    }

    // This test witness signs the same local Worker's view for the client.
    private sealed class LocalWitnessHandler(YinwyrWireClient directory, byte[] signingSeed) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string? path = request.RequestUri?.AbsoluteUri;
            if (path == "https://witness.test/v1/witness/heads")
                return await SignBatchAsync(await request.Content!.ReadAsByteArrayAsync(ct), ct).ConfigureAwait(false);
            if (path != "https://witness.test/v1/witness/head")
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

            byte[]? commitment = await SignHeadAsync(account, expectedHead, nonce, ct).ConfigureAwait(false);
            if (commitment is null) return new HttpResponseMessage(HttpStatusCode.Conflict);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(commitment)
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") }
                }
            };
        }

        private async Task<byte[]?> SignHeadAsync(byte[] account, byte[] expectedHead, byte[] nonce, CancellationToken ct)
        {
            var chain = ControlChainState.ReplayLog(await directory.LookupControlLogAsync(account, null, ct).ConfigureAwait(false));
            if (!chain.HeadDigest.SequenceEqual(expectedHead))
                return null;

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
            return w.ToArray();
        }

        private async Task<HttpResponseMessage> SignBatchAsync(byte[] body, CancellationToken ct)
        {
            // The reader is a ref struct, so every entry is read out before the first await.
            var asked = new List<(byte[] Account, byte[] ExpectedHead, byte[] Nonce)>();
            {
                var r = new CborCanonicalReader(body);
                if (r.ReadMapHeader(1) != 1 || r.ReadInt32() != 1) throw new InvalidDataException();
                int count = r.ReadArrayHeader(FreshnessEvaluator.MaxAccountsPerBatch);
                for (int i = 0; i < count; i++)
                {
                    if (r.ReadMapHeader(3) != 3 || r.ReadInt32() != 1) throw new InvalidDataException();
                    byte[] account = r.ReadBytes(32).ToArray();
                    if (r.ReadInt32() != 2) throw new InvalidDataException();
                    byte[] expectedHead = r.ReadBytes(48).ToArray();
                    if (r.ReadInt32() != 3) throw new InvalidDataException();
                    byte[] nonce = r.ReadBytes(16).ToArray();
                    asked.Add((account, expectedHead, nonce));
                }
                r.EnsureConsumed();
            }

            using var w = new CborCanonicalWriter();
            w.WriteMapHeader(1);
            w.WriteInt(1);
            w.WriteArrayHeader(asked.Count);
            foreach (var (account, expectedHead, nonce) in asked)
            {
                byte[]? commitment = await SignHeadAsync(account, expectedHead, nonce, ct).ConfigureAwait(false);
                if (commitment is null)
                {
                    w.WriteMapHeader(2);
                    w.WriteInt(1);
                    w.WriteInt((int)WitnessBatchStatus.HeadMismatch);
                    w.WriteInt(2);
                    w.WriteBytes(account);
                    continue;
                }
                w.WriteMapHeader(3);
                w.WriteInt(1);
                w.WriteInt((int)WitnessBatchStatus.Verified);
                w.WriteInt(2);
                w.WriteBytes(account);
                w.WriteInt(3);
                w.WriteBytes(commitment);
            }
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
