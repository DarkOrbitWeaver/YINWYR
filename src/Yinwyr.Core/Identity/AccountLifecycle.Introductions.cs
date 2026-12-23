using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    private const long IntroductionTtlSeconds = 7 * 24 * 3600;

    // Message-first introduction: pin the peer from their witnessed directory
    // (without friending them), then either create the canonical conversation
    // and seal the first message (canonical side), or send a signed handshake
    // request with the queued first message sealed only after the Welcome
    // returns (non-canonical side). Retries reuse the queued introduction.
    public Task<SendOutcome> IntroduceToAsync(byte[] peerAccountId, byte[]? verifiedFingerprint, string bodyText, CancellationToken ct = default)
    {
        byte[] peerId = peerAccountId.ToArray();
        byte[]? fingerprint = verifiedFingerprint?.ToArray();
        string body = MessageText.Normalize(bodyText);
        return RunAsync(token => IntroduceCoreAsync(token, peerId, fingerprint, body), ct);
    }

    // Runs inside the caller's lifecycle gate. Callers that already hold the
    // gate (for example a direct send) use this directly; everyone else goes
    // through IntroduceToAsync above so operations stay serialized.
    private async Task<SendOutcome> IntroduceCoreAsync(CancellationToken token, byte[] peerId, byte[]? fingerprint, string body)
    {
            if (peerId.Length != 32)
                throw new ArgumentException("Invalid peer account.", nameof(peerId));
            if (body.Length == 0)
                throw new ArgumentException("Message is empty.", nameof(body));
            RequireServiceSession();
            var own = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            if (!own.OwnDeviceActive)
                throw new CryptographicException("Own device authority unavailable.");
            var contact = vault.FindContact(peerId);
            WitnessedContact peer;
            if (contact is { Trust: FriendTrustState.Verified or FriendTrustState.Pinned })
                peer = await RefreshPeerDirectoryAsync(peerId, token).ConfigureAwait(false);
            else if (contact is { Trust: FriendTrustState.Blocked })
                throw new InvalidOperationException("Contact is blocked.");
            else if (contact is { Trust: FriendTrustState.IdentityChanged })
                throw new CryptographicException("Contact identity root changed; re-verification required.");
            else
            {
                byte[] expected = fingerprint ??
                    (contact is null
                        ? throw new ArgumentException("A verified fingerprint is required for a new contact.", nameof(fingerprint))
                        : RecoveryKeyCodec.ComputeRootFingerprint(contact.RecoveryPublicKey));
                peer = await FetchPeerDirectoryAsync(peerId, expected, false, token, newPersonPin: true).ConfigureAwait(false);
            }
            EnsureContactProofs(own, peer);
            RequireDirectSetupRoster(own.Chain, peer.Chain);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            var queued = vault.LoadIntroductionOutbox(peerId);
            using (var priorSetup = vault.LoadDirectSetup(peerId))
            {
                if (priorSetup?.Completed == true && queued?.WelcomeBytes is null)
                    throw new InvalidOperationException("Conversation already established.");
            }

            byte[] grant = queued?.GrantBytes?.ToArray()
                ?? await IssueMailboxGrantBodyAsync(peerId, false, true, token).ConfigureAwait(false);
            try
            {
                var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
                try
                {
                    if (PairingCeremony.ShouldCreateCanonicalGroup(own.Chain.AccountId, peerId))
                        return await IntroduceCanonicalAsync(peerId, body, own, peer, queued, grant, account, now, token).ConfigureAwait(false);
                    return await IntroduceRequesterAsync(peerId, body, own, peer, queued, grant, account, now, token).ConfigureAwait(false);
                }
                finally { ClearAccountSecrets(account); }
            }
            finally { CryptographicOperations.ZeroMemory(grant); }
    }

    private async Task<SendOutcome> IntroduceCanonicalAsync(byte[] peerId, string body, WitnessedDirectory own, WitnessedContact peer,
        IntroductionOutboxRow? queued, byte[] grant, StoredAccountState account, long now, CancellationToken token)
    {
        byte[] deliveryId = queued?.DeliveryId ?? RandomNumberGenerator.GetBytes(16);
        byte[] welcomeBytes;
        byte[] packageBytes;
        if (queued?.WelcomeBytes is { } storedWelcome && queued.PackageBytes is { } storedPackage)
        {
            welcomeBytes = storedWelcome;
            packageBytes = storedPackage;
        }
        else
        {
            string effectiveBody = queued?.BodyText.Length > 0 ? queued.BodyText : body;
            packageBytes = await wire.ClaimKeyPackageAsync(peer.Chain.ActiveDevices.Single().DeviceId, deliveryId, token).ConfigureAwait(false);
            var claimed = MlsKeyPackage.DecodeMlsMessage(packageBytes);
            if (!claimed.Verify(MlsCipherSuite.PqHybrid0x0020, checked((ulong)now)) ||
                !peer.Chain.IsAuthorizedMlsLeaf(claimed.LeafNode.SignatureKey, claimed.LeafNode.Credential.Identity))
                throw new CryptographicException("Claimed KeyPackage is not authorized for the contact.");
            byte[] groupId = PairingCeremony.DeriveCanonicalDirectGroupId(account.AccountId, peerId,
                own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
            using var session = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, groupId,
                MlsCredential.Basic(account.OwnDeviceId), account.MlsSigningPrivateSeed, account.MlsSigningPublicKey);
            using var commit = session.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: claimed)], forcePath: true,
                nowUnixSeconds: checked((ulong)now),
                rosterValidator: (leaf, _) => own.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ||
                    peer.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity));
            welcomeBytes = commit.WelcomeBytes ?? throw new CryptographicException("MLS Welcome missing.");
            EnsureContactProofs(own, peer);
            token.ThrowIfCancellationRequested();
            vault.CommitDirectSetup(own.Chain, peer.Chain, packageBytes, welcomeBytes,
                claimed.Reference(MlsCipherSuite.PqHybrid0x0020), commit.NextSession, true, now);
            vault.UpsertIntroductionOutbox(peerId, effectiveBody, deliveryId, welcomeBytes, packageBytes, grant, now);
        }

        SendOutcome outcome = new("", MessageDeliveryState.Queued);
        var current = vault.LoadIntroductionOutbox(peerId);
        if (current is { BodyText.Length: > 0 })
        {
            byte[] groupId = PairingCeremony.DeriveCanonicalDirectGroupId(account.AccountId, peerId,
                own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
            outcome = await new MessagingEngine(vault, wire).SealIntroductionFirstMessageAsync(groupId, peerId, current.BodyText,
                own.Chain, peer.Chain, own.Freshness, peer.Freshness, now, token, clearQueuedIntroduction: false).ConfigureAwait(false);
            if (outcome.State == MessageDeliveryState.Failed)
                return outcome;
        }

        byte[] record = DirectIntroductionRecordCodec.Create(IntroductionKind.Welcome, own.Chain, peerId,
            account.OwnDeviceId, account.MlsSigningPrivateSeed, packageBytes, welcomeBytes, grant);
        await wire.PutIntroductionAsync(peerId, deliveryId, record, checked(now + IntroductionTtlSeconds), token).ConfigureAwait(false);
        return new SendOutcome(outcome.EventId, MessageDeliveryState.Queued);
    }

    private async Task<SendOutcome> IntroduceRequesterAsync(byte[] peerId, string body, WitnessedDirectory own, WitnessedContact peer,
        IntroductionOutboxRow? queued, byte[] grant, StoredAccountState account, long now, CancellationToken token)
    {
        byte[]? request = null;
        using (var prior = vault.LoadDirectSetup(peerId))
        {
            if (prior is not null)
            {
                if (prior.Completed)
                    throw new InvalidOperationException("Conversation already established.");
                DirectConversationHandshake.VerifyRequest(prior.Request, serviceOrigin, own.Chain, peer.Chain, now);
                request = prior.Request;
            }
        }
        if (request is null)
        {
            long expiry = checked(now + DirectConversationHandshake.RequestLifetimeSeconds);
            using var package = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                MlsCredential.Basic(account.OwnDeviceId), account.MlsSigningPrivateSeed, account.MlsSigningPublicKey,
                checked((ulong)now), checked((ulong)expiry));
            request = DirectConversationHandshake.CreateRequest(serviceOrigin, own.Chain, peer.Chain,
                account.OwnDeviceId, account.MlsSigningPrivateSeed, package, expiry);
            vault.StageDirectRequest(peerId, request, package);
        }
        byte[] deliveryId = queued?.DeliveryId ?? RandomNumberGenerator.GetBytes(16);
        string storedBody = queued?.BodyText.Length > 0 ? queued.BodyText : body;
        vault.UpsertIntroductionOutbox(peerId, storedBody, deliveryId, null, null, grant, now);
        byte[] record = DirectIntroductionRecordCodec.Create(IntroductionKind.Request, own.Chain, peerId,
            account.OwnDeviceId, account.MlsSigningPrivateSeed, request, grant);
        await wire.PutIntroductionAsync(peerId, deliveryId, record, checked(now + IntroductionTtlSeconds), token).ConfigureAwait(false);
        return new SendOutcome("", MessageDeliveryState.Queued);
    }

    // Polls the introduction mailbox once, completing handshakes, importing
    // mailbox grants and sealing queued first messages. Returns the number of
    // records processed and acknowledged; unprocessable records stay pending.
    public Task<int> ProcessIntroductionsAsync(CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            var own = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            if (!own.OwnDeviceActive)
                throw new CryptographicException("Own device authority unavailable.");
            return await ProcessIntroductionsCoreAsync(own, token).ConfigureAwait(false);
        }, ct);

    // One mailbox poll inside an operation that already refreshed our own
    // directory; the public entry above refreshes first.
    private async Task<int> ProcessIntroductionsCoreAsync(WitnessedDirectory own, CancellationToken token)
    {
            var items = await wire.ListIntroductionsAsync(token).ConfigureAwait(false);
            var ackIds = new List<byte[]>();
            int processed = 0;
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    if (!SHA384.HashData(item.Record).AsSpan().SequenceEqual(item.Digest))
                        continue;
                    if (item.SenderId.Length != 32 || item.SenderId.AsSpan().SequenceEqual(own.Chain.AccountId))
                    {
                        ackIds.Add(item.DeliveryId);
                        continue;
                    }
                    var contact = vault.FindContact(item.SenderId);
                    if (contact is { Trust: FriendTrustState.Blocked or FriendTrustState.IdentityChanged })
                    {
                        ackIds.Add(item.DeliveryId);
                        continue;
                    }
                    WitnessedContact peer;
                    if (contact is { Trust: FriendTrustState.Verified or FriendTrustState.Pinned })
                        peer = await RefreshPeerDirectoryAsync(item.SenderId, token).ConfigureAwait(false);
                    else
                    {
                        byte[] expected;
                        if (contact is not null)
                            expected = RecoveryKeyCodec.ComputeRootFingerprint(contact.RecoveryPublicKey);
                        else
                        {
                            var log = await wire.LookupControlLogAsync(item.SenderId, null, token).ConfigureAwait(false);
                            var chain0 = ControlChainState.ReplayLog(log);
                            if (!chain0.AccountId.AsSpan().SequenceEqual(item.SenderId))
                                continue;
                            expected = RecoveryKeyCodec.ComputeRootFingerprint(chain0.RecoveryPublicKey);
                        }
                        peer = await FetchPeerDirectoryAsync(item.SenderId, expected, false, token, newPersonPin: true).ConfigureAwait(false);
                    }
                    var record = DirectIntroductionRecordCodec.ParseAndVerify(item.Record, own.Chain.AccountId, peer.Chain);
                    long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    EnsureContactProofs(own, peer);
                    bool canonicalOwn = PairingCeremony.ShouldCreateCanonicalGroup(own.Chain.AccountId, item.SenderId);
                    switch (record.Kind)
                    {
                        case IntroductionKind.Request when canonicalOwn:
                            await AcceptIntroductionRequestAsync(item.SenderId, record.Payloads[0], own, peer, now, token).ConfigureAwait(false);
                            vault.ApplyVerifiedMailboxGrant(record.Payloads[1], own.Chain, peer.Chain, own.Freshness, peer.Freshness, now);
                            break;
                        case IntroductionKind.Response when !canonicalOwn:
                            await CompleteIntroductionResponseAsync(item.SenderId, record.Payloads[0], own, peer, now, token).ConfigureAwait(false);
                            vault.ApplyVerifiedMailboxGrant(record.Payloads[1], own.Chain, peer.Chain, own.Freshness, peer.Freshness, now);
                            await SealQueuedIntroductionBodyAsync(item.SenderId, own, peer, now, token).ConfigureAwait(false);
                            break;
                        case IntroductionKind.Welcome when !canonicalOwn:
                            await JoinIntroductionWelcomeAsync(item.SenderId, record.Payloads[0], record.Payloads[1], own, peer, now, token).ConfigureAwait(false);
                            vault.ApplyVerifiedMailboxGrant(record.Payloads[2], own.Chain, peer.Chain, own.Freshness, peer.Freshness, now);
                            await SealQueuedIntroductionBodyAsync(item.SenderId, own, peer, now, token).ConfigureAwait(false);
                            await SendIntroductionGrantAsync(item.SenderId, own, now, token).ConfigureAwait(false);
                            break;
                        case IntroductionKind.Grant when canonicalOwn:
                            vault.ApplyVerifiedMailboxGrant(record.Payloads[0], own.Chain, peer.Chain, own.Freshness, peer.Freshness, now);
                            vault.DeleteIntroductionOutbox(item.SenderId);
                            await new MessagingEngine(vault, wire).RetryPendingOutboxAsync(own.Chain, peer.Chain,
                                own.Freshness, peer.Freshness, now, token).ConfigureAwait(false);
                            break;
                        default:
                            continue;
                    }
                    ackIds.Add(item.DeliveryId);
                    processed++;
                }
                catch (Exception ex) when (ex is InvalidDataException or CryptographicException or InvalidOperationException)
                {
                    // Leave the record for a later poll; the server expires it after 7 days.
                    continue;
                }
            }
            if (ackIds.Count > 0)
                await wire.AckIntroductionsAsync(ackIds, token).ConfigureAwait(false);
            return processed;
    }

    private async Task AcceptIntroductionRequestAsync(byte[] peerId, byte[] requestBytes, WitnessedDirectory own, WitnessedContact peer, long now, CancellationToken token)
    {
        RequireDirectSetupRoster(own.Chain, peer.Chain);
        byte[]? storedResponse = null;
        using (var priorSetup = vault.LoadDirectSetup(peerId))
        {
            if (priorSetup is not null)
            {
                if (!priorSetup.Completed)
                    throw new InvalidOperationException("A different conversation setup already exists.");
                if (!priorSetup.Request.AsSpan().SequenceEqual(requestBytes))
                    return; // Conversation was established by our own Welcome introduction; the peer joins that way.
                storedResponse = priorSetup.Response;
            }
        }
        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
        try
        {
            byte[] responseBytes;
            if (storedResponse is not null)
            {
                DirectConversationHandshake.VerifyResponse(storedResponse, serviceOrigin, own.Chain, peer.Chain, requestBytes);
                responseBytes = storedResponse;
            }
            else
            {
                var verified = DirectConversationHandshake.VerifyRequest(requestBytes, serviceOrigin, peer.Chain, own.Chain, now);
                var package = MlsKeyPackage.DecodeMlsMessage(verified.Package);
                byte[] groupId = PairingCeremony.DeriveCanonicalDirectGroupId(account.AccountId, peerId,
                    own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
                using var session = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, groupId,
                    MlsCredential.Basic(account.OwnDeviceId), account.MlsSigningPrivateSeed, account.MlsSigningPublicKey);
                using var commit = session.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: package)], forcePath: true,
                    nowUnixSeconds: checked((ulong)now),
                    rosterValidator: (leaf, _) => own.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ||
                        peer.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity));
                responseBytes = DirectConversationHandshake.CreateResponse(serviceOrigin, own.Chain, peer.Chain,
                    account.OwnDeviceId, account.MlsSigningPrivateSeed, requestBytes,
                    commit.WelcomeBytes ?? throw new CryptographicException("MLS Welcome missing."));
                EnsureContactProofs(own, peer);
                token.ThrowIfCancellationRequested();
                vault.CommitDirectSetup(own.Chain, peer.Chain, requestBytes, responseBytes,
                    package.Reference(MlsCipherSuite.PqHybrid0x0020), commit.NextSession, true, now);
            }
            byte[] grant = await IssueMailboxGrantBodyAsync(peerId, false, true, token).ConfigureAwait(false);
            try
            {
                byte[] record = DirectIntroductionRecordCodec.Create(IntroductionKind.Response, own.Chain, peerId,
                    account.OwnDeviceId, account.MlsSigningPrivateSeed, responseBytes, grant);
                await wire.PutIntroductionAsync(peerId,
                    IntroductionReplyDeliveryId(IntroductionKind.Response, own.Chain.AccountId, peerId),
                    record, checked(now + IntroductionTtlSeconds), token).ConfigureAwait(false);
            }
            finally { CryptographicOperations.ZeroMemory(grant); }
        }
        finally { ClearAccountSecrets(account); }
    }

    private async Task CompleteIntroductionResponseAsync(byte[] peerId, byte[] responseBytes, WitnessedDirectory own, WitnessedContact peer, long now, CancellationToken token)
    {
        RequireDirectSetupRoster(own.Chain, peer.Chain);
        using var pending = vault.LoadDirectSetup(peerId) ?? throw new InvalidOperationException("No pending direct request.");
        if (pending.Completed)
        {
            if (pending.Response is null || !pending.Response.AsSpan().SequenceEqual(responseBytes))
                throw new CryptographicException("Direct setup response changed.");
            return;
        }
        var verifiedRequest = DirectConversationHandshake.VerifyRequest(pending.Request, serviceOrigin, own.Chain, peer.Chain, now);
        var verifiedResponse = DirectConversationHandshake.VerifyResponse(responseBytes, serviceOrigin, peer.Chain, own.Chain, pending.Request);
        var kp = MlsKeyPackage.DecodeMlsMessage(verifiedRequest.Package);
        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
        try
        {
            using var bundle = new MlsKeyPackageBundle(kp, kp.Reference(MlsCipherSuite.PqHybrid0x0020),
                pending.InitPrivate?.ToArray() ?? throw new InvalidDataException("Missing pending init key."),
                pending.LeafPrivate?.ToArray() ?? throw new InvalidDataException("Missing pending leaf key."),
                account.MlsSigningPrivateSeed.ToArray());
            using var session = MlsGroupSession.JoinFromWelcome(verifiedResponse.Welcome, bundle,
                nowUnixSeconds: checked((ulong)now),
                rosterValidator: (leaf, _) => own.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ||
                    peer.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity));
            EnsureContactProofs(own, peer);
            token.ThrowIfCancellationRequested();
            vault.CommitDirectSetup(own.Chain, peer.Chain, pending.Request, responseBytes, bundle.Reference, session, false, now);
        }
        finally { ClearAccountSecrets(account); }
    }

    private async Task SealQueuedIntroductionBodyAsync(byte[] peerId, WitnessedDirectory own, WitnessedContact peer, long now, CancellationToken token)
    {
        var queued = vault.LoadIntroductionOutbox(peerId);
        if (queued is null || queued.BodyText.Length == 0)
            return;
        byte[] groupId = PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId, peerId,
            own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
        SendOutcome outcome = await new MessagingEngine(vault, wire).SealIntroductionFirstMessageAsync(groupId, peerId, queued.BodyText,
            own.Chain, peer.Chain, own.Freshness, peer.Freshness, now, token, clearQueuedIntroduction: true).ConfigureAwait(false);
        if (outcome.State is MessageDeliveryState.Failed or MessageDeliveryState.WaitingProof)
            throw new InvalidOperationException("Introduction first message could not be sealed yet.");
    }

    private async Task JoinIntroductionWelcomeAsync(byte[] peerId, byte[] packageBytes, byte[] welcomeBytes,
        WitnessedDirectory own, WitnessedContact peer, long now, CancellationToken token)
    {
        RequireDirectSetupRoster(own.Chain, peer.Chain);
        using (var priorSetup = vault.LoadDirectSetup(peerId))
        {
            if (priorSetup?.Completed == true)
                return;
            if (priorSetup is not null)
                vault.DeleteDirectSetup(peerId); // Both sides sent first: the canonical Welcome wins.
        }
        var kp = MlsKeyPackage.DecodeMlsMessage(packageBytes);
        if (!kp.Verify(MlsCipherSuite.PqHybrid0x0020, checked((ulong)now)) ||
            !own.Chain.IsAuthorizedMlsLeaf(kp.LeafNode.SignatureKey, kp.LeafNode.Credential.Identity))
            throw new CryptographicException("Welcome KeyPackage is not authorized for this device.");
        byte[] reference = kp.Reference(MlsCipherSuite.PqHybrid0x0020);
        var material = vault.LoadUploadedPackage(reference) ?? throw new InvalidOperationException("Unknown KeyPackage.");
        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
        try
        {
            using var bundle = new MlsKeyPackageBundle(kp, reference, material.InitPrivate, material.LeafPrivate,
                account.MlsSigningPrivateSeed.ToArray());
            using var session = MlsGroupSession.JoinFromWelcome(welcomeBytes, bundle,
                nowUnixSeconds: checked((ulong)now),
                rosterValidator: (leaf, _) => own.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ||
                    peer.Chain.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity));
            byte[] expectedGroupId = PairingCeremony.DeriveCanonicalDirectGroupId(account.AccountId, peerId,
                own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
            if (!session.GroupContext.GroupId.AsSpan().SequenceEqual(expectedGroupId))
                throw new CryptographicException("Welcome group does not match the canonical direct group.");
            EnsureContactProofs(own, peer);
            token.ThrowIfCancellationRequested();
            vault.CommitDirectSetup(own.Chain, peer.Chain, packageBytes, welcomeBytes, reference, session, false, now);
        }
        finally
        {
            ClearAccountSecrets(account);
            CryptographicOperations.ZeroMemory(material.InitPrivate);
            CryptographicOperations.ZeroMemory(material.LeafPrivate);
        }
        vault.DeleteUploadedPackage(reference);
    }

    private async Task SendIntroductionGrantAsync(byte[] peerId, WitnessedDirectory own, long now, CancellationToken token)
    {
        byte[] grant = await IssueMailboxGrantBodyAsync(peerId, false, true, token).ConfigureAwait(false);
        try
        {
            var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
            try
            {
                byte[] record = DirectIntroductionRecordCodec.Create(IntroductionKind.Grant, own.Chain, peerId,
                    account.OwnDeviceId, account.MlsSigningPrivateSeed, grant);
                await wire.PutIntroductionAsync(peerId,
                    IntroductionReplyDeliveryId(IntroductionKind.Grant, own.Chain.AccountId, peerId),
                    record, checked(now + IntroductionTtlSeconds), token).ConfigureAwait(false);
            }
            finally { ClearAccountSecrets(account); }
        }
        finally { CryptographicOperations.ZeroMemory(grant); }
    }

    private static byte[] IntroductionReplyDeliveryId(IntroductionKind kind, byte[] senderAccountId, byte[] recipientAccountId)
    {
        using var writer = new TlsWriter(128);
        writer.WriteBytes("YINWYR-INTRODUCTION-REPLY-V1"u8);
        writer.WriteUint8((byte)kind);
        writer.WriteBytes(senderAccountId);
        writer.WriteBytes(recipientAccountId);
        return SHA384.HashData(writer.WrittenSpan)[..16];
    }

    // Keeps a small stock of one-time KeyPackages uploaded so a canonical
    // creator can claim one and open a conversation with a new contact.
    public Task<int> ReplenishKeyPackagesAsync(CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            var own = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            if (!own.OwnDeviceActive)
                throw new CryptographicException("Own device authority unavailable.");
            const int target = 8;
            int have = vault.CountUploadedPackages();
            if (have >= target)
                return 0;
            var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
            try
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                long expiry = checked(now + 29 * 24 * 3600);
                var items = new List<(byte[] Reference, byte[] PackageBytes, long ExpiresAtUnixSeconds)>(target - have);
                for (int i = have; i < target; i++)
                {
                    using var package = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                        MlsCredential.Basic(account.OwnDeviceId), account.MlsSigningPrivateSeed, account.MlsSigningPublicKey,
                        checked((ulong)now), checked((ulong)expiry));
                    byte[] reference = package.Reference;
                    vault.StoreUploadedPackage(reference, package.InitPrivateKey.ToArray(), package.EncryptionPrivateKey.ToArray(), now);
                    items.Add((reference, package.KeyPackage.EncodeMlsMessage(), expiry));
                }
                await wire.UploadKeyPackagesAsync(items, token).ConfigureAwait(false);
                return items.Count;
            }
            finally { ClearAccountSecrets(account); }
        }, ct);
}
