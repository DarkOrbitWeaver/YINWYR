using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Tests;

// In-memory stand-in for the Worker routes a first conversation uses, plus the
// witness. It keeps the rules that matter to a client: which routes need a
// session, single-use KeyPackages, one waiting introduction per sender (the
// newest) and write-once delivery IDs. The Worker's own tests cover the real service.
internal sealed class ContactServiceFixture : HttpMessageHandler
{
    internal const string Origin = "https://api.yinwyr.test";
    private static readonly Uri WitnessUri = new("https://witness.yinwyr.test");

    internal sealed record Introduction(byte[] Record, byte[] DeliveryId, byte[] Digest, long ExpiresAt, byte[] Sender);
    private sealed record Envelope(byte[] DeliveryId, long Sequence, byte[] Ciphertext, byte[] Digest, long ExpiresAt);
    private sealed record Session(string Account, string Device);

    private readonly object sync = new();
    private readonly byte[] witnessSeed;
    private readonly byte[] witnessKey;
    private readonly Dictionary<string, (string Kind, string Account)> challenges = [];
    private readonly Dictionary<string, Session> sessions = [];
    private readonly Dictionary<string, List<byte[]>> logs = [];
    private readonly Dictionary<string, (byte[] Package, string? ClaimedBy)> packages = [];
    private readonly Dictionary<string, List<string>> packagesByDevice = [];
    private readonly Dictionary<string, List<Introduction>> introductions = [];
    private readonly Dictionary<string, (string Account, int Uses)> invites = [];
    private readonly HashSet<string> capabilities = [];
    private readonly Dictionary<string, List<Envelope>> inboxes = [];
    private readonly Dictionary<string, (string Device, SortedDictionary<long, byte[]> Chunks)> uploads = [];
    private long sequence;

    internal ContactServiceFixture() => (witnessSeed, witnessKey) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);

    internal bool Offline { get; set; }
    internal bool GroupOrdering { get; set; } = true;
    // Requests to this path fail as if the connection dropped, after the service stored them when AfterStore is set.
    internal string? FailPath { get; set; }
    internal bool FailAfterStore { get; set; }
    internal List<string> Paths { get; } = [];

    internal int PackagesLeft(byte[] device)
    {
        lock (sync)
            return packagesByDevice.TryGetValue(Hex(device), out var refs) ? refs.Count(r => packages[r].ClaimedBy is null) : 0;
    }

    internal bool CanWrite(byte[] device)
    {
        lock (sync) return capabilities.Any(c => c.StartsWith(Hex(device), StringComparison.Ordinal));
    }

    internal List<Introduction> Waiting(byte[] account)
    {
        lock (sync) return introductions.TryGetValue(Hex(account), out var list) ? [.. list] : [];
    }

    internal void ReplaceWaiting(byte[] account, params Introduction[] items)
    {
        lock (sync) introductions[Hex(account)] = [.. items];
    }

    internal Task<TestAccount> CreateAccountAsync(string handle) => CreateAccountAsync(handle, this, witnessKey);

    internal static async Task<TestAccount> CreateAccountAsync(string handle, HttpMessageHandler service, byte[] witnessKey)
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-contact-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
        var wire = new YinwyrWireClient(new Uri(Origin), service);
        var lifecycle = new AccountLifecycle(vault, wire, Origin, new HttpFreshnessWitness(WitnessUri, witnessKey, handler: service));
        await lifecycle.RegisterAsync(handle, handle, "Test device", "correct horse battery staple", new PlainKeyProtector(),
            (_, _) => Task.FromResult(true));
        var account = vault.LoadAccountState()!;
        return new TestAccount(directory.FullName, key, vault, wire, lifecycle, account.AccountId, account.OwnDeviceId);
    }

    // The account with the lower ID creates the group and claims a KeyPackage;
    // the other one sends a request and waits for the reply.
    internal async Task<(TestAccount Creator, TestAccount Requester)> CreatePairAsync()
    {
        var first = await CreateAccountAsync("mira");
        var second = await CreateAccountAsync("jonas");
        return PairingCeremony.ShouldCreateCanonicalGroup(first.Id, second.Id) ? (first, second) : (second, first);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        byte[] body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken);
        string path = request.RequestUri!.AbsolutePath;
        string? token = request.Headers.Authorization?.Parameter;
        lock (sync)
        {
            Paths.Add(path);
            if (Offline || (path == FailPath && !FailAfterStore)) throw new HttpRequestException("Connection lost.");
            var response = path == "/v1/witness/head" ? Witness(body) : Route(path, body, token);
            if (path == FailPath) throw new HttpRequestException("Connection lost.");
            return response;
        }
    }

    private HttpResponseMessage Route(string path, byte[] body, string? token)
    {
        var fields = body.Length == 0 ? [] : (Dictionary<long, object>)Decode(body);
        var session = token is not null && sessions.TryGetValue(token, out var found) ? found : null;
        bool anonymous = path is "/v1/auth/start" or "/v1/accounts" or "/v1/auth/device" or "/v1/lookup" or "/v1/invites/resolve" or "/v1/inbox/put";
        if (!anonymous && session is null) return Error(HttpStatusCode.Unauthorized, "missing_auth");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        switch (path)
        {
            case "/v1/auth/start":
            {
                string id = Guid.NewGuid().ToString("D");
                challenges[id] = ((string)fields[1], Hex(fields[2]));
                return Ok(Map((1, id), (2, RandomNumberGenerator.GetBytes(32)), (3, now + 120)));
            }
            case "/v1/accounts":
            {
                byte[] genesis = (byte[])fields[2];
                var chain = ControlChainState.FromGenesis(genesis);
                logs[Hex(chain.AccountId)] = [genesis];
                return Ok(Map((1, SHA384.HashData(genesis)), (2, NewSession(chain)), (3, now + 900)));
            }
            case "/v1/lookup":
            {
                string? account = fields.TryGetValue(1, out var id) ? Hex(id)
                    : logs.FirstOrDefault(l => ControlChainState.ReplayLog(l.Value).Handle == (string)fields[2]).Key;
                if (account is null || !logs.TryGetValue(account, out var log)) return Error(HttpStatusCode.NotFound, "not_found");
                return Ok(Map((1, log.Select(object (r) => r).ToList()), (2, (long)log.Count), (3, 0L)));
            }
            case "/v1/packages/upload":
            {
                var items = ((List<object>)fields[1]).Cast<Dictionary<long, object>>().ToList();
                if (!packagesByDevice.TryGetValue(session!.Device, out var own)) packagesByDevice[session.Device] = own = [];
                if (items.Any(i => packages.ContainsKey(Hex(i[1]))) || items.Count + own.Count(r => packages[r].ClaimedBy is null) > 16)
                    return Error(HttpStatusCode.Conflict, "package_conflict");
                foreach (var item in items)
                {
                    packages.Add(Hex(item[1]), ((byte[])item[2], null));
                    own.Add(Hex(item[1]));
                }
                return Ok(Map((1, (long)items.Count)));
            }
            case "/v1/packages/claim":
            {
                string request = session!.Account + Hex(fields[2]);
                var own = packagesByDevice.GetValueOrDefault(Hex(fields[1])) ?? [];
                string? reference = own.FirstOrDefault(r => packages[r].ClaimedBy == request) ?? own.FirstOrDefault(r => packages[r].ClaimedBy is null);
                if (reference is null) return Error(HttpStatusCode.NotFound, "no_packages");
                packages[reference] = packages[reference] with { ClaimedBy = request };
                return Ok(Map((1, packages[reference].Package)));
            }
            case "/v1/introductions/put":
            {
                string recipient = Hex(fields[1]);
                byte[] delivery = (byte[])fields[2], digest = (byte[])fields[3], record = (byte[])fields[5];
                if (!introductions.TryGetValue(recipient, out var waiting)) introductions[recipient] = waiting = [];
                if (waiting.FirstOrDefault(i => i.DeliveryId.AsSpan().SequenceEqual(delivery)) is { } same)
                    return Hex(same.Sender) == session!.Account && same.Digest.AsSpan().SequenceEqual(digest)
                        ? Ok(Map((1, 1L))) : Error(HttpStatusCode.Conflict, "delivery_conflict");
                waiting.RemoveAll(i => Hex(i.Sender) == session!.Account);
                waiting.Add(new Introduction(record, delivery, digest, Math.Min((long)fields[4], now + 7 * 24 * 3600), Convert.FromHexString(session!.Account)));
                return Ok(Map((1, 1L)));
            }
            case "/v1/introductions/list":
                return Ok((introductions.GetValueOrDefault(session!.Account) ?? []).Select(object (i) =>
                    Map((1, i.Record), (2, i.DeliveryId), (3, i.Digest), (4, i.ExpiresAt), (5, i.Sender))).ToList());
            case "/v1/introductions/ack":
            {
                var ids = ((List<object>)fields[1]).Select(Hex).ToHashSet();
                int removed = introductions.GetValueOrDefault(session!.Account)?.RemoveAll(i => ids.Contains(Hex(i.DeliveryId))) ?? 0;
                return Ok(Map((1, (long)removed)));
            }
            case "/v1/invites/create":
            {
                byte[] code = RandomNumberGenerator.GetBytes(16);
                invites[Hex(code)] = (session!.Account, (int)(long)fields[2]);
                return Ok(Map((1, code), (2, now + (long)fields[1] * 86400)));
            }
            case "/v1/invites/resolve":
            {
                string code = Hex(fields[1]);
                if (!invites.TryGetValue(code, out var invite) || invite.Uses == 0) return Error(HttpStatusCode.NotFound, "not_found");
                invites[code] = invite with { Uses = invite.Uses - 1 };
                return Ok(Map((1, Convert.FromHexString(invite.Account))));
            }
            case "/v1/inbox/capability":
                if ((bool)fields[4]) capabilities.Add(session!.Device + Hex(fields[3]));
                else capabilities.Remove(session!.Device + Hex(fields[3]));
                return Ok(fields.ToDictionary());
            case "/v1/inbox/put":
            {
                string device = Hex(fields[1]);
                if (!capabilities.Contains(device + Hex(SHA256.HashData((byte[])fields[2])))) return Error(HttpStatusCode.Forbidden, "invalid_capability");
                if (!inboxes.TryGetValue(device, out var inbox)) inboxes[device] = inbox = [];
                byte[] delivery = (byte[])fields[3];
                if (!inbox.Any(e => e.DeliveryId.AsSpan().SequenceEqual(delivery)))
                    inbox.Add(new Envelope(delivery, ++sequence, (byte[])fields[4], (byte[])fields[5], (long)fields[6]));
                return Ok(Map((1, 1L)));
            }
            case "/v1/inbox/pull":
                return Ok((inboxes.GetValueOrDefault(session!.Device) ?? []).Where(e => e.Sequence > (long)fields[2]).Take((int)(long)fields[3])
                    .Select(object (e) => Map((1, e.DeliveryId), (2, e.Sequence), (3, e.Ciphertext), (4, e.Digest), (5, e.ExpiresAt))).ToList());
            case "/v1/inbox/ack":
            {
                var ids = ((List<object>)fields[2]).Select(Hex).ToHashSet();
                int removed = inboxes.GetValueOrDefault(session!.Device)?.RemoveAll(e => ids.Contains(Hex(e.DeliveryId))) ?? 0;
                return Ok(Map((1, (long)removed)));
            }
            case "/v1/attachments/reserve":
                uploads.TryAdd(Hex(fields[1]), (session!.Device, []));
                return Ok(Map((1, 1L)));
            case "/v1/attachments/put":
                uploads[Hex(fields[1])].Chunks[(long)fields[2]] = (byte[])fields[3];
                return Ok(Map((1, 1L)));
            case "/v1/attachments/complete":
                return Ok(Map((1, 1L)));
            case "/v1/attachments/read":
                return uploads.TryGetValue(Hex(fields[1]), out var stored)
                    ? new(HttpStatusCode.OK) { Content = new ByteArrayContent(stored.Chunks[(long)fields[2]]) }
                    : Error(HttpStatusCode.NotFound, "attachment_missing");
            case "/v1/attachments/delete":
                if (!uploads.TryGetValue(Hex(fields[1]), out var upload)) return Error(HttpStatusCode.NotFound, "attachment_missing");
                if (upload.Device != session!.Device) return Error(HttpStatusCode.Forbidden, "attachment_owner");
                uploads.Remove(Hex(fields[1]));
                return Ok(Map((1, 1L)));
            case "/v1/groups/read":
                return GroupOrdering ? Error(HttpStatusCode.NotFound, "not_found") : Error(HttpStatusCode.ServiceUnavailable, "authority_unavailable");
            default:
                return Error(HttpStatusCode.NotFound, "not_found");
        }
    }

    private string NewSession(ControlChainState chain)
    {
        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        sessions[token] = new Session(Hex(chain.AccountId), Hex(chain.ActiveDevices.Single().DeviceId));
        return token;
    }

    private HttpResponseMessage Witness(byte[] body)
    {
        var fields = (Dictionary<long, object>)Decode(body);
        if (!logs.TryGetValue(Hex(fields[1]), out var log)) return Error(HttpStatusCode.NotFound, "not_found");
        var chain = ControlChainState.ReplayLog(log);
        var head = new WitnessHeadCommitment(chain.AccountId, chain.RecoveryGeneration, chain.Sequence, chain.HeadDigest, chain.DeletionFloor,
            null, (byte[])fields[3], DateTimeOffset.UtcNow.ToUnixTimeSeconds(), []);
        byte[] signature = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, witnessSeed, FreshnessEvaluator.EncodeWitnessCommitmentBody(head));
        return Ok(Map((1, head.AccountId), (2, (long)head.RecoveryGeneration), (3, (long)head.Sequence), (4, head.ControlHeadDigest),
            (5, (long)head.SyncDeletionFloor), (7, head.Nonce), (8, head.WitnessTimestampUnixSeconds), (9, signature)));
    }

    private static string Hex(object bytes) => Convert.ToHexString((byte[])bytes);

    private static Dictionary<long, object> Map(params (long Key, object Value)[] fields) => fields.ToDictionary(f => f.Key, f => f.Value);

    private static HttpResponseMessage Ok(object value)
    {
        using var writer = new CborCanonicalWriter();
        Encode(writer, value);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(writer.ToArray()) { Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") } }
        };
    }

    private static HttpResponseMessage Error(HttpStatusCode status, string code) =>
        new(status) { Content = new StringContent($$"""{"error":"{{code}}"}""") };

    private static void Encode(CborCanonicalWriter writer, object value)
    {
        switch (value)
        {
            case long number: writer.WriteInt(number); break;
            case bool flag: writer.WriteBool(flag); break;
            case string text: writer.WriteText(text); break;
            case byte[] bytes: writer.WriteBytes(bytes); break;
            case List<object> list:
                writer.WriteArrayHeader(list.Count);
                foreach (object item in list) Encode(writer, item);
                break;
            case Dictionary<long, object> map:
                writer.WriteMapHeader(map.Count);
                foreach (var (key, item) in map.OrderBy(f => f.Key)) { writer.WriteInt(key); Encode(writer, item); }
                break;
            default: throw new InvalidOperationException("Unsupported fixture value.");
        }
    }

    private static object Decode(byte[] body)
    {
        var reader = new CborCanonicalReader(body);
        object value = Read(ref reader);
        reader.EnsureConsumed();
        return value;
    }

    private static object Read(ref CborCanonicalReader reader)
    {
        switch (reader.PeekMajorType())
        {
            case 0: return reader.ReadInt64();
            case 2: return reader.ReadBytes(1 << 20).ToArray();
            case 3: return reader.ReadText(1 << 16);
            case 4:
            {
                var list = new List<object>();
                for (int left = reader.ReadArrayHeader(1 << 12); left > 0; left--) list.Add(Read(ref reader));
                return list;
            }
            case 5:
            {
                var map = new Dictionary<long, object>();
                for (int left = reader.ReadMapHeader(64); left > 0; left--) map.Add(reader.ReadInt64(), Read(ref reader));
                return map;
            }
            default: return reader.ReadBool();
        }
    }

    internal sealed record TestAccount(string DirectoryPath, byte[] Key, EncryptedVault Vault, YinwyrWireClient Wire,
        AccountLifecycle Lifecycle, byte[] Id, byte[] DeviceId) : IAsyncDisposable
    {
        internal ConversationEntry? ChatWith(TestAccount peer) => Vault.BuildWorkspaceSnapshot(true, false).Conversations
            .SingleOrDefault(c => c.PeerAccountId == Convert.ToHexString(peer.Id));

        public async ValueTask DisposeAsync()
        {
            await Lifecycle.DisposeAsync();
            CryptographicOperations.ZeroMemory(Key);
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }

    // Tests need a protector that can hold the administrator key; this one is not custody.
    private sealed class PlainKeyProtector : IVaultKeyProtector
    {
        public PlatformQualificationReport ProbeQualification() => new(KeyProtectionKind.ExternalSecret, false, false, "Test fixture", true, true);
        public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct) => Task.FromResult(secretKey.ToArray());
        public Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct) => Task.FromResult(wrappedBlob.ToArray());
    }
}
