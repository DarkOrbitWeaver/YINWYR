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

// In-memory stand-in for the Worker routes that contacts, chats and linked devices
// use, plus the witness. It keeps the rules that matter to a client: which routes
// need a session, single-use KeyPackages, one waiting introduction per sending
// device (the newest), write-once delivery IDs and one winner per group change.
// The Worker's own tests cover the real service.
internal sealed class ContactServiceFixture : HttpMessageHandler
{
    internal const string Origin = "https://api.yinwyr.test";
    private static readonly Uri WitnessUri = new("https://witness.yinwyr.test");

    internal sealed record Introduction(byte[] Record, byte[] DeliveryId, byte[] Digest, long ExpiresAt, byte[] Sender, string SenderDevice = "");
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
    private readonly Dictionary<string, (byte[] Salt, byte[] Key)> passwords = [];
    private readonly HashSet<string> capabilities = [];
    private readonly Dictionary<string, List<Envelope>> inboxes = [];
    private readonly Dictionary<string, (string Device, SortedDictionary<long, byte[]> Chunks)> uploads = [];
    private readonly Dictionary<string, Dictionary<long, object>> groupOrder = [];
    private readonly bool allowUnqualifiedRecovery;
    private long sequence;

    internal ContactServiceFixture(bool allowUnqualifiedRecovery = false)
    {
        this.allowUnqualifiedRecovery = allowUnqualifiedRecovery;
        (witnessSeed, witnessKey) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
#if DEBUG
        // CI runs this suite in Release, where the account capability gates are
        // constant-on. A Debug run must exercise the same scheduling paths (owner
        // sync, linked-device retries), so enable the override for the fixture.
        Yinwyr.Core.AccountAvailability.SetDebugOverride(true);
#endif
    }

    internal bool Offline { get; set; }
    internal bool GroupOrdering { get; set; } = true;
    // Requests to this path fail as if the connection dropped, after the service stored them when AfterStore is set.
    internal string? FailPath { get; set; }
    internal bool FailAfterStore { get; set; }
    internal Func<string, Task>? BeforeRequest { get; set; }
    // The witness answers for these accounts with an error, as it does while it is down or behind.
    internal byte[][] WitnessRefuses { get; set; } = [];
    internal byte[]? RateLimitedPeer { get; set; }
    // Requests to the witness fail once a control record was submitted.
    internal bool WitnessRefusesAfterControl { get; set; }
    // The witness has no batch route, as an older deployment does not.
    internal bool BatchUnavailable { get; set; }
    internal byte[][] RefusesPutTo { get; set; } = [];
    internal HashSet<string> OpenCalls { get; } = [];
    internal int RenewalLifetimeSeconds { get; set; } = 900;
    internal List<string> Paths { get; } = [];

    internal int UploadCount => uploads.Count;

    internal void EndSessions(byte[] device)
    {
        lock (sync)
        {
            string id = Hex(device);
            foreach (string token in sessions.Where(x => x.Value.Device == id).Select(x => x.Key).ToArray())
                sessions.Remove(token);
        }
    }

    internal int PackagesLeft(byte[] device)
    {
        lock (sync)
            return packagesByDevice.TryGetValue(Hex(device), out var refs) ? refs.Count(r => packages[r].ClaimedBy is null) : 0;
    }

    internal bool CanWrite(byte[] device)
    {
        lock (sync) return capabilities.Any(c => c.StartsWith(Hex(device), StringComparison.Ordinal));
    }

    // Puts an envelope in a device's inbox as a sender with a valid grant could.
    internal void Deliver(byte[] device, byte[] ciphertext)
    {
        lock (sync) Store(Hex(device), RandomNumberGenerator.GetBytes(16), ciphertext, SHA384.HashData(ciphertext), DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600);
    }

    internal List<Introduction> Waiting(byte[] account)
    {
        lock (sync) return introductions.TryGetValue(Hex(account), out var list) ? [.. list] : [];
    }

    internal void ReplaceWaiting(byte[] account, params Introduction[] items)
    {
        lock (sync) introductions[Hex(account)] = [.. items];
    }

    internal Task<TestAccount> CreateAccountAsync(string handle) => CreateAccountAsync(handle, this, witnessKey, allowUnqualifiedRecovery);

    internal static async Task<TestAccount> CreateAccountAsync(string handle, HttpMessageHandler service, byte[] witnessKey,
        bool allowUnqualifiedRecovery = false)
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-contact-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
        var wire = new YinwyrWireClient(new Uri(Origin), service);
        var lifecycle = new AccountLifecycle(vault, wire, Origin,
            new HttpFreshnessWitness(WitnessUri, witnessKey, handler: service), allowUnqualifiedRecovery);
        string recoveryKey = "";
        await lifecycle.RegisterAsync(handle, handle, "Test device", "correct horse battery staple", new PlainKeyProtector(),
            (record, _) =>
            {
                recoveryKey = record;
                return Task.FromResult(true);
            });
        var account = vault.LoadAccountState()!;
        return new TestAccount(directory.FullName, key, vault, wire, lifecycle, account.AccountId, account.OwnDeviceId, recoveryKey);
    }

    // The same person after losing every device: a new vault and only the recovery key.
    internal async Task<TestAccount> RecoverAsync(TestAccount lost)
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-recovered-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
        var wire = new YinwyrWireClient(new Uri(Origin), this);
        var lifecycle = new AccountLifecycle(vault, wire, Origin,
            new HttpFreshnessWitness(WitnessUri, witnessKey, handler: this), allowUnqualifiedRecovery: true);
        await lifecycle.RecoverAccountAsync(lost.RecoveryKey, "a new correct horse battery", "New device", new PlainKeyProtector());
        return new TestAccount(directory.FullName, key, vault, wire, lifecycle, lost.Id, vault.LoadAccountState()!.OwnDeviceId, lost.RecoveryKey);
    }

    internal TestAccount CreateUnusedInstallation()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-unused-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
        var wire = new YinwyrWireClient(new Uri(Origin), this);
        var lifecycle = new AccountLifecycle(vault, wire, Origin,
            new HttpFreshnessWitness(WitnessUri, witnessKey, handler: this), allowUnqualifiedRecovery);
        return new TestAccount(directory.FullName, key, vault, wire, lifecycle, [], [], "");
    }

    // A second device of the same account, through the whole link exchange.
    internal async Task<TestAccount> LinkDeviceAsync(TestAccount approver)
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-linked-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
        var wire = new YinwyrWireClient(new Uri(Origin), this);
        var lifecycle = new AccountLifecycle(vault, wire, Origin, new HttpFreshnessWitness(WitnessUri, witnessKey, handler: this));
        byte[] request = await lifecycle.BeginDeviceLinkAsync(approver.Id, "Second device");
        var approval = await approver.Lifecycle.ApproveDeviceRequestAsync(request, new PlainKeyProtector());
        byte[] welcome = await approver.Lifecycle.CreateOwnerGroupWelcomeAsync(request, new PlainKeyProtector());
        await lifecycle.CompleteDeviceLinkAsync(approval.ApprovalReturn);
        await lifecycle.CompleteOwnerGroupAdmissionAsync(welcome);
        var account = vault.LoadAccountState()!;
        return new TestAccount(directory.FullName, key, vault, wire, lifecycle, account.AccountId, account.OwnDeviceId, approver.RecoveryKey);
    }

    internal AccountLifecycle Reopen(TestAccount account) => new(
        EncryptedVault.OpenOrCreate(Path.Combine(account.DirectoryPath, "vault.db"), account.Key),
        new YinwyrWireClient(new Uri(Origin), this), Origin,
        new HttpFreshnessWitness(WitnessUri, witnessKey, handler: this));

    internal byte[]? LinkReply { get; private set; }

    // A new installation without an account.
    internal AccountLifecycle Install(string database) => new(EncryptedVault.OpenOrCreate(database, RandomNumberGenerator.GetBytes(32)),
        new YinwyrWireClient(new Uri(Origin), this), Origin, new HttpFreshnessWitness(WitnessUri, witnessKey, handler: this));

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
        if (BeforeRequest is { } callback) await callback(path);
        string? token = request.Headers.Authorization?.Parameter;
        lock (sync)
        {
            Paths.Add(path);
            if (Offline || (path == FailPath && !FailAfterStore)) throw new HttpRequestException("Connection lost.");
            if ((path == "/v1/witness/head" || path == "/v1/witness/heads") && WitnessRefusesAfterControl && Paths.Contains("/v1/control"))
                throw new HttpRequestException("Connection lost.");
            var response = path switch
            {
                "/v1/witness/head" => Witness(body),
                "/v1/witness/heads" => WitnessBatch(body),
                _ => Route(path, body, token)
            };
            if (path == FailPath) throw new HttpRequestException("Connection lost.");
            return response;
        }
    }

    private HttpResponseMessage Route(string path, byte[] body, string? token)
    {
        var fields = body.Length == 0 ? [] : (Dictionary<long, object>)Decode(body);
        var session = token is not null && sessions.TryGetValue(token, out var found) ? found : null;
        bool anonymous = path is "/v1/auth/start" or "/v1/auth/finish" or "/v1/auth/password/reset" or "/v1/accounts" or "/v1/recovery/reset" or "/v1/auth/device" or "/v1/link/enroll" or "/v1/lookup" or "/v1/invites/resolve" or "/v1/inbox/put";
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
                passwords[Hex(chain.AccountId)] = ((byte[])fields[5], (byte[])fields[4]);
                return Ok(Map((1, SHA384.HashData(genesis)), (2, NewSession(chain, chain.ActiveDevices.Single().DeviceId)), (3, now + 900)));
            }
            case "/v1/recovery/reset":
            {
                byte[] reset = (byte[])fields[2];
                string account = challenges[(string)fields[1]].Account;
                var chain = ControlChainState.ReplayLog(logs[account]);
                chain.ApplySuccessor(reset);
                logs[account].Add(reset);
                passwords[account] = ((byte[])fields[5], (byte[])fields[4]);
                foreach (string old in sessions.Where(s => s.Value.Account == account).Select(s => s.Key).ToArray()) sessions.Remove(old);
                return Ok(Map((1, SHA384.HashData(reset)), (2, NewSession(chain, chain.ActiveDevices.Single().DeviceId)), (3, now + 900)));
            }
            case "/v1/auth/device":
            {
                var chain = ControlChainState.ReplayLog(logs[Hex(fields[2])]);
                // Closing an account deletes its device rows, so the service can't say more than this.
                if (chain.IsRetired) return Error(HttpStatusCode.Unauthorized, "invalid_device_session");
                if (!chain.ActiveDevices.Any(d => d.DeviceId.AsSpan().SequenceEqual((byte[])fields[3]))) return Error(HttpStatusCode.Unauthorized, "device_removed");
                return Ok(Map((1, NewSession(chain, (byte[])fields[3])), (2, "linked"), (3, now + RenewalLifetimeSeconds)));
            }
            case "/v1/auth/finish":
            {
                string account = Hex(fields[2]);
                var chain = ControlChainState.ReplayLog(logs[account]);
                if (chain.IsRetired) return Error(HttpStatusCode.Unauthorized, "invalid_credentials");
                if (!chain.ActiveDevices.Any(d => d.DeviceId.AsSpan().SequenceEqual((byte[])fields[3]))) return Error(HttpStatusCode.Unauthorized, "device_removed");
                var password = passwords[account];
                if (!password.Key.AsSpan().SequenceEqual((byte[])fields[4]))
                    return new(HttpStatusCode.Unauthorized) { Content = new StringContent($$"""{"error":"invalid_credentials","passwordSalt":"{{Hex(password.Salt).ToLowerInvariant()}}"}""") };
                return Ok(Map((1, NewSession(chain, (byte[])fields[3])), (2, "linked"), (3, now + 900)));
            }
            case "/v1/auth/password/reset":
            {
                string account = Hex(fields[2]);
                passwords[account] = ((byte[])fields[5], (byte[])fields[4]);
                foreach (string old in sessions.Where(s => s.Value.Account == account).Select(s => s.Key).ToArray()) sessions.Remove(old);
                return Ok(Map((1, NewSession(ControlChainState.ReplayLog(logs[account]), (byte[])fields[3])), (2, "linked"), (3, now + 900)));
            }
            case "/v1/link/drop/create-offer":
                return Ok(Map((1, now + 300)));
            case "/v1/link/drop/submit-reply":
                LinkReply = (byte[])fields[3];
                return Ok(Map((1, now + 300)));
            case "/v1/link/enroll":
            {
                var chain = ControlChainState.ReplayLog(logs[Hex(fields[2])]);
                byte[] device = (byte[])fields[3];
                if (!chain.ActiveDevices.Any(d => d.DeviceId.AsSpan().SequenceEqual(device))) return Error(HttpStatusCode.Forbidden, "device_denied");
                return Ok(Map((1, NewSession(chain, device)), (2, "linked"), (3, now + 900),
                    (4, passwords[Hex(fields[2])].Salt), (5, (long)AccountPassword.KdfIterations)));
            }
            case "/v1/control":
            {
                byte[] record = (byte[])fields[3];
                ControlChainState.ReplayLog(logs[session!.Account]).ApplySuccessor(record);
                logs[session.Account].Add(record);
                return Ok(Map((1, SHA384.HashData(record))));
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
                if (items.All(i => own.Contains(Hex(i[1])) && packages[Hex(i[1])].Package.AsSpan().SequenceEqual((byte[])i[2])))
                    return Ok(Map((1, (long)items.Count)));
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
                waiting.RemoveAll(i => Hex(i.Sender) == session!.Account && i.SenderDevice == session.Device);
                waiting.Add(new Introduction(record, delivery, digest, Math.Min((long)fields[4], now + 7 * 24 * 3600), Convert.FromHexString(session!.Account), session.Device));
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
            case "/v1/inbox/sibling-put":
            {
                string device = Hex(fields[1]);
                if (RefusesPutTo.Any(d => Hex(d) == device)) throw new HttpRequestException("Connection lost.");
                if (!capabilities.Contains(device + Hex(SHA256.HashData((byte[])fields[2])))) return Error(HttpStatusCode.Forbidden, "invalid_capability");
                return Store(device, fields[3], fields[4], fields[5], fields[6]);
            }
            case "/v1/owner/put":
                return Store("owner:" + Hex(fields[1]), fields[2], fields[3], fields[4], fields[5]);
            case "/v1/inbox/pull":
            case "/v1/owner/pull":
                return Ok((inboxes.GetValueOrDefault(Inbox(path, session!)) ?? []).Where(e => e.Sequence > (long)fields[2]).Take((int)(long)fields[3])
                    .Select(object (e) => Map((1, e.DeliveryId), (2, e.Sequence), (3, e.Ciphertext), (4, e.Digest), (5, e.ExpiresAt))).ToList());
            case "/v1/inbox/ack":
            case "/v1/owner/ack":
            {
                var ids = ((List<object>)fields[2]).Select(Hex).ToHashSet();
                int removed = inboxes.GetValueOrDefault(Inbox(path, session!))?.RemoveAll(e => ids.Contains(Hex(e.DeliveryId))) ?? 0;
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
            case "/v1/groups/check":
            {
                if (!GroupOrdering) return Error(HttpStatusCode.ServiceUnavailable, "authority_unavailable");
                var ids = (byte[])fields[1];
                var parents = (byte[])fields[3];
                var flags = new byte[ids.Length / 32];
                for (int i = 0; i < flags.Length; i++)
                {
                    string slot = Convert.ToHexString(ids.AsSpan(i * 32, 32)) + Convert.ToHexString(parents.AsSpan(i * 48, 48));
                    if (groupOrder.ContainsKey(slot)) flags[i] = 1;
                }
                return Ok(Map((1, SHA256.HashData(body)), (2, flags)));
            }
            case "/v1/groups/read":
            case "/v1/groups/advance":
            {
                if (!GroupOrdering) return Error(HttpStatusCode.ServiceUnavailable, "authority_unavailable");
                string slot = Hex(fields[1]) + Hex(fields[3]);
                if (path == "/v1/groups/advance") groupOrder.TryAdd(slot, Map((1, fields[1]), (2, fields[3]), (3, fields[4]), (4, fields[5]), (5, fields[6])));
                return groupOrder.TryGetValue(slot, out var winner) ? Ok(winner) : Error(HttpStatusCode.NotFound, "group_order_missing");
            }
            case "/v1/calls/open":
                OpenCalls.Add(Hex(fields[1]));
                return Ok(Map((1, fields[1]), (2, fields[2]), (3, "ringing"), (4, new List<object>())));
            case "/v1/calls/leave":
                OpenCalls.Remove(Hex(fields[1]));
                return Ok(Map((1, true)));
            default:
                return Error(HttpStatusCode.NotFound, "not_found");
        }
    }

    private static string Inbox(string path, Session session) => (path.StartsWith("/v1/owner/", StringComparison.Ordinal) ? "owner:" : "") + session.Device;

    private HttpResponseMessage Store(string box, object delivery, object ciphertext, object digest, object expiresAt)
    {
        if (!inboxes.TryGetValue(box, out var inbox)) inboxes[box] = inbox = [];
        if (!inbox.Any(e => Hex(e.DeliveryId) == Hex(delivery)))
            inbox.Add(new Envelope((byte[])delivery, ++sequence, (byte[])ciphertext, (byte[])digest, (long)expiresAt));
        return Ok(Map((1, 1L)));
    }

    private string NewSession(ControlChainState chain, byte[] device)
    {
        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        sessions[token] = new Session(Hex(chain.AccountId), Hex(device));
        return token;
    }

    private HttpResponseMessage Witness(byte[] body)
    {
        var fields = (Dictionary<long, object>)Decode(body);
        if (RateLimitedPeer is not null && RateLimitedPeer.AsSpan().SequenceEqual((byte[])fields[1]))
        {
            var busy = Error(HttpStatusCode.TooManyRequests, "busy");
            busy.Headers.RetryAfter = new(TimeSpan.FromSeconds(12));
            return busy;
        }
        if (!logs.TryGetValue(Hex(fields[1]), out var log)) return Error(HttpStatusCode.NotFound, "not_found");
        if (WitnessRefuses.Any(id => id.AsSpan().SequenceEqual((byte[])fields[1]))) return Error(HttpStatusCode.ServiceUnavailable, "witness_unavailable");
        var chain = ControlChainState.ReplayLog(log);
        var head = new WitnessHeadCommitment(chain.AccountId, chain.RecoveryGeneration, chain.Sequence, chain.HeadDigest, chain.DeletionFloor,
            null, (byte[])fields[3], DateTimeOffset.UtcNow.ToUnixTimeSeconds(), []);
        byte[] signature = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, witnessSeed, FreshnessEvaluator.EncodeWitnessCommitmentBody(head));
        return Ok(Map((1, head.AccountId), (2, (long)head.RecoveryGeneration), (3, (long)head.Sequence), (4, head.ControlHeadDigest),
            (5, (long)head.SyncDeletionFloor), (7, head.Nonce), (8, head.WitnessTimestampUnixSeconds), (9, signature)));
    }

    private HttpResponseMessage WitnessBatch(byte[] body)
    {
        if (BatchUnavailable) return Error(HttpStatusCode.NotFound, "not_found");
        var fields = (Dictionary<long, object>)Decode(body);
        var listed = (List<object>)fields[1];
        if (RateLimitedPeer is not null && listed.Any(item => ((byte[])((Dictionary<long, object>)item)[1]).AsSpan().SequenceEqual(RateLimitedPeer)))
        {
            var busy = Error(HttpStatusCode.TooManyRequests, "busy");
            busy.Headers.RetryAfter = new(TimeSpan.FromSeconds(12));
            return busy;
        }

        var entries = new List<object>();
        foreach (var item in listed)
        {
            var entry = (Dictionary<long, object>)item;
            byte[] account = (byte[])entry[1];
            bool known = logs.TryGetValue(Hex(account), out var log);
            if (!known)
            {
                entries.Add(Map((1, 1L), (2, account)));
                continue;
            }
            if (WitnessRefuses.Any(id => id.AsSpan().SequenceEqual(account)))
            {
                entries.Add(Map((1, 4L), (2, account)));
                continue;
            }

            var chain = ControlChainState.ReplayLog(log!);
            var head = new WitnessHeadCommitment(chain.AccountId, chain.RecoveryGeneration, chain.Sequence, chain.HeadDigest,
                chain.DeletionFloor, null, (byte[])entry[3], DateTimeOffset.UtcNow.ToUnixTimeSeconds(), []);
            byte[] signature = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, witnessSeed, FreshnessEvaluator.EncodeWitnessCommitmentBody(head));
            var commitment = Map((1, head.AccountId), (2, (long)head.RecoveryGeneration), (3, (long)head.Sequence), (4, head.ControlHeadDigest),
                (5, (long)head.SyncDeletionFloor), (7, head.Nonce), (8, head.WitnessTimestampUnixSeconds), (9, signature));
            using var writer = new CborCanonicalWriter();
            Encode(writer, commitment);
            entries.Add(Map((1, 0L), (2, account), (3, writer.ToArray())));
        }
        return Ok(Map((1, entries)));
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
        AccountLifecycle Lifecycle, byte[] Id, byte[] DeviceId, string RecoveryKey = "") : IAsyncDisposable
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
    internal sealed class PlainKeyProtector : IVaultKeyProtector
    {
        public PlatformQualificationReport ProbeQualification() => new(KeyProtectionKind.ExternalSecret, false, false, "Test fixture", true, true);
        public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct) => Task.FromResult(secretKey.ToArray());
        public Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct) => Task.FromResult(wrappedBlob.ToArray());
    }
}
