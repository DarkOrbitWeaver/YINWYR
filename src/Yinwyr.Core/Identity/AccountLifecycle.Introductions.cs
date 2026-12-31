using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

// How two people who have never talked get a private group. The canonical creator claims one of the other
// person's KeyPackages and sends a Welcome; the other side sends a request and gets the Welcome in reply.
// Messages wait in the ordinary pending-send queue until that is done.
public sealed partial class AccountLifecycle
{
    private const long IntroductionLifetimeSeconds = 7 * 24 * 3600;
    private const long PackageLifetimeSeconds = 29 * 24 * 3600;
    private const long PackageStockCheckSeconds = 24 * 3600;
    // Upload size per request, and the unused stock we keep on the service (its limit is 16 unclaimed per device).
    private const int PackageBatch = 8;
    private const int PackageStockTarget = 16;
    // Read here already, but left in the mailbox for our other devices.
    private readonly HashSet<string> sharedIntroductions = new(StringComparer.Ordinal);

    // Pins someone found by username or invite and opens their chat, which sends nothing yet.
    // They are not a friend until the user adds them.
    public Task<string> OpenChatWithAsync(byte[] peerAccountId, byte[] verifiedFingerprint, CancellationToken ct = default)
    {
        byte[] peerId = peerAccountId.ToArray(), fingerprint = verifiedFingerprint.ToArray();
        return RunAsync(async token =>
        {
            RequireServiceSession();
            switch (vault.FindContact(peerId)?.Trust)
            {
                case FriendTrustState.Blocked: throw new InvalidOperationException("Contact is blocked.");
                case FriendTrustState.IdentityChanged: throw new CryptographicException("Contact identity root changed; re-verification required.");
                case FriendTrustState.Verified or FriendTrustState.Pinned: break;
                default:
                    await FetchPeerDirectoryAsync(peerId, fingerprint, false, token, newPersonPin: true).ConfigureAwait(false);
                    break;
            }
            return vault.OpenDirectChat(peerId, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }, ct);
    }

    // Sends whatever record this person still needs from us: a first contact, or our answer to theirs.
    private async Task SendIntroductionAsync(byte[] peerId, byte[] groupId, WitnessedDirectory own, WitnessedContact peer, CancellationToken token)
    {
        string chatId = Convert.ToHexString(groupId);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool joined = vault.HasMlsGroupSession(groupId);
        if (vault.LoadOutgoingIntroduction(peerId) is null && (joined || !vault.HasPendingSends(chatId))) return;

        bool creator = PairingCeremony.ShouldCreateCanonicalGroup(own.Chain.AccountId, peerId);
        if (!joined)
        {
            if (own.Chain.ActiveDevices.Count != 1 || peer.Chain.ActiveDevices.Count != 1)
            {
                vault.FailPendingSends(chatId, own.Chain.ActiveDevices.Count > 1
                    ? "A new chat can't start yet while you use more than one device. If another device has this chat, join it from Your devices in this chat."
                    : "A new chat can't start yet while they use more than one device.");
                vault.DeleteOutgoingIntroduction(peerId);
                return;
            }
            if (!creator) StageDirectRequest(peerId, own.Chain, peer.Chain, now);
        }
        var outgoing = vault.LoadOutgoingIntroduction(peerId) ?? NewIntroduction(now);
        if (outgoing.RetryAtUnixSeconds > now) return;
        vault.SaveOutgoingIntroduction(peerId, outgoing);
        try
        {
            if (!joined && creator) await CreateWelcomeAsync(peerId, groupId, outgoing.DeliveryId, own, peer, token).ConfigureAwait(false);
            if (outgoing.Record is null)
            {
                outgoing = outgoing with { Record = await BuildIntroductionAsync(peerId, own, creator, outgoing.GrantOnly, token).ConfigureAwait(false) };
                vault.SaveOutgoingIntroduction(peerId, outgoing);
            }
            await wire.PutIntroductionAsync(peerId, outgoing.DeliveryId, outgoing.Record, now + IntroductionLifetimeSeconds, token).ConfigureAwait(false);
        }
        catch (ServiceBusyException ex)
        {
            vault.SaveOutgoingIntroduction(peerId, outgoing with { RetryAtUnixSeconds = now + (ex.RetryAfterSeconds ?? 60) });
            throw;
        }
        catch (HttpRequestException ex) when (ex.StatusCode is not null && ex is not ServiceClockException)
        {
            // The service refused this person's record, for example because they have no KeyPackage left. The chat itself still syncs.
            vault.SaveOutgoingIntroduction(peerId, outgoing with { RetryAtUnixSeconds = now + 300 });
            System.Diagnostics.Trace.TraceWarning($"Introduction refused ({ex.StatusCode}).");
            return;
        }
        // An unanswered first contact is sent again once the service has dropped it.
        if (DirectIntroductionRecordCodec.ReadKind(outgoing.Record) is IntroductionKind.Request or IntroductionKind.Welcome)
            vault.SaveOutgoingIntroduction(peerId, outgoing with { RetryAtUnixSeconds = now + IntroductionLifetimeSeconds });
        else
            vault.DeleteOutgoingIntroduction(peerId);
    }

    private static OutgoingIntroduction NewIntroduction(long now) => new(RandomNumberGenerator.GetBytes(16), null, now);

    private async Task CreateWelcomeAsync(byte[] peerId, byte[] groupId, byte[] claimId, WitnessedDirectory own, WitnessedContact peer, CancellationToken token)
    {
        // The claim ID was saved first, so asking again returns the same package instead of using up another.
        byte[] packageBytes = await wire.ClaimKeyPackageAsync(peer.Chain.ActiveDevices.Single().DeviceId, claimId, token).ConfigureAwait(false);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var package = MlsKeyPackage.DecodeMlsMessage(packageBytes);
        if (!package.Verify(MlsCipherSuite.PqHybrid0x0020, checked((ulong)now)) ||
            !peer.Chain.IsAuthorizedMlsLeaf(package.LeafNode.SignatureKey, package.LeafNode.Credential.Identity))
            throw new CryptographicException("Claimed KeyPackage is not authorized for the contact.");
        using var group = CreateDirectGroup(groupId, package, own.Chain, peer.Chain, now);
        EnsureContactProofs(own, peer);
        vault.CommitDirectSetup(own.Chain, peer.Chain, packageBytes, group.WelcomeBytes!,
            package.Reference(MlsCipherSuite.PqHybrid0x0020), group.NextSession, true, now);
    }

    // Sends this person our mailbox grant alone, once there is a chat to use it in. A first contact still on its way
    // carries a grant itself, so that one is signed again instead.
    private void QueueGrant(byte[] peerId)
    {
        var next = NewIntroduction(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (vault.LoadOutgoingIntroduction(peerId) is { GrantOnly: false }) vault.SaveOutgoingIntroduction(peerId, next);
        else
        {
            using var setup = vault.LoadDirectSetup(peerId);
            if (setup?.Completed == true) vault.SaveOutgoingIntroduction(peerId, next with { GrantOnly = true });
        }
    }

    // Every record carries our mailbox grant, so the other person can write back as soon as they have it.
    private async Task<byte[]> BuildIntroductionAsync(byte[] peerId, WitnessedDirectory own, bool creator, bool grantOnly, CancellationToken token)
    {
        byte[] grant = await IssueMailboxGrantBodyAsync(peerId, false, true, token).ConfigureAwait(false);
        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
        try
        {
            using var setup = vault.LoadDirectSetup(peerId) ?? throw new InvalidOperationException("No conversation setup for this contact.");
            var (kind, payloads) = setup switch
            {
                { Completed: false } => (IntroductionKind.Request, new[] { setup.Request, grant }),
                _ when grantOnly || !creator => (IntroductionKind.Grant, [grant]),
                _ when DirectConversationHandshake.IsRequest(setup.Request) => (IntroductionKind.Response, [setup.Response!, grant]),
                _ => (IntroductionKind.Welcome, [setup.Request, setup.Response!, grant])
            };
            return DirectIntroductionRecordCodec.Create(kind, own.Chain, peerId, account.OwnDeviceId, account.MlsSigningPrivateSeed, payloads);
        }
        finally
        {
            ClearAccountSecrets(account);
            CryptographicOperations.ZeroMemory(grant);
        }
    }

    // Reads the introduction mailbox once and returns how many records were finished with.
    private async Task<int> ReadIntroductionsAsync(WitnessedDirectory own, CancellationToken token)
    {
        var finished = new List<byte[]>();
        foreach (var item in await wire.ListIntroductionsAsync(token).ConfigureAwait(false))
        {
            token.ThrowIfCancellationRequested();
            if (sharedIntroductions.Contains(Convert.ToHexString(item.DeliveryId))) continue;
            if (await ReadIntroductionAsync(item, own, token).ConfigureAwait(false)) finished.Add(item.DeliveryId);
        }
        if (finished.Count > 0) await wire.AckIntroductionsAsync(finished, token).ConfigureAwait(false);
        return finished.Count;
    }

    // False keeps the record for the next pass, because its sender can't be checked right now.
    // Everything after that check is local, so a record that fails there would fail every time and is dropped.
    private async Task<bool> ReadIntroductionAsync(IntroductionListItem item, WitnessedDirectory own, CancellationToken token)
    {
        if (!SHA384.HashData(item.Record).AsSpan().SequenceEqual(item.Digest)) return true;
        var contact = vault.FindContact(item.SenderId);
        if (contact?.Trust == FriendTrustState.Blocked) return true;
        // Someone who recovered their account often writes first. It waits here until the safety codes are compared.
        if (contact?.Trust == FriendTrustState.IdentityChanged) return false;
        WitnessedContact peer;
        try
        {
            if (contact?.Trust is FriendTrustState.Verified or FriendTrustState.Pinned)
                peer = await RefreshPeerDirectoryAsync(item.SenderId, token).ConfigureAwait(false);
            else
            {
                var claimed = ControlChainState.ReplayLog(await wire.LookupControlLogAsync(item.SenderId, null, token).ConfigureAwait(false));
                // A stranger gets a contact entry here only for a record they really signed for this account.
                if (!DirectIntroductionRecordCodec.IsFrom(item.Record, own.Chain.AccountId, claimed)) return true;
                byte[] fingerprint = RecoveryKeyCodec.ComputeRootFingerprint(contact?.RecoveryPublicKey ?? claimed.RootIdentityMaterial);
                peer = await FetchPeerDirectoryAsync(item.SenderId, fingerprint, false, token, newPersonPin: true).ConfigureAwait(false);
            }
            EnsureContactProofs(own, peer);
        }
        catch (Exception ex) when (ex is HttpRequestException and not ServiceBusyException or IOException ||
            UntrustedInput.IsRejection(ex) && ex is not SessionExpiredException)
        {
            System.Diagnostics.Trace.TraceWarning($"Introduction kept for later ({ex.GetType().Name}).");
            return false;
        }
        try
        {
            // The mailbox belongs to the account. A grant is for each of our devices, so the others still need to
            // find it there; the service drops it after a week.
            if (ApplyIntroduction(item.Record, own, peer) == IntroductionKind.Grant && own.Chain.ActiveDevices.Count > 1)
            {
                sharedIntroductions.Add(Convert.ToHexString(item.DeliveryId));
                return false;
            }
        }
        catch (Exception ex) when (UntrustedInput.IsRejection(ex))
        {
            System.Diagnostics.Trace.TraceWarning($"Introduction dropped ({ex.GetType().Name}).");
        }
        return true;
    }

    private IntroductionKind ApplyIntroduction(byte[] encoded, WitnessedDirectory own, WitnessedContact peer)
    {
        var record = DirectIntroductionRecordCodec.ParseAndVerify(encoded, own.Chain.AccountId, peer.Chain);
        byte[] peerId = peer.Chain.AccountId;
        bool creator = PairingCeremony.ShouldCreateCanonicalGroup(own.Chain.AccountId, peerId);
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        switch (record.Kind)
        {
            case IntroductionKind.Request when creator:
                if (AcceptIntroductionRequest(record.Payloads[0], own, peer, now))
                    vault.SaveOutgoingIntroduction(peerId, NewIntroduction(now));
                break;
            case IntroductionKind.Response when !creator:
                CompleteDirectRequest(record.Payloads[0], own, peer, now);
                vault.DeleteOutgoingIntroduction(peerId);
                break;
            case IntroductionKind.Welcome when !creator:
                JoinIntroductionWelcome(record.Payloads[0], record.Payloads[1], own, peer, now);
                // The answer is our grant, or a request of our own when the Welcome came too late to open.
                vault.SaveOutgoingIntroduction(peerId, NewIntroduction(now));
                break;
            case IntroductionKind.Grant:
                // They sign a bare grant only after joining, so a Welcome of ours has been answered. A grant this
                // device still has to send is something else.
                if (creator && vault.LoadOutgoingIntroduction(peerId) is { GrantOnly: false }) vault.DeleteOutgoingIntroduction(peerId);
                break;
            default:
                throw new InvalidDataException("Introduction does not fit this account's role.");
        }
        bool newDevice = vault.ApplyVerifiedMailboxGrant(record.Payloads[^1], own.Chain, peer.Chain, own.Freshness, peer.Freshness, now);
        // A device they added later can only write to us once it has our grant too.
        if (record.Kind == IntroductionKind.Grant && newDevice && peer.Chain.ActiveDevices.Count > 1) QueueGrant(peerId);
        return record.Kind;
    }

    // Returns false when the group we already have is the one that counts.
    private bool AcceptIntroductionRequest(byte[] request, WitnessedDirectory own, WitnessedContact peer, long now)
    {
        byte[] peerId = peer.Chain.AccountId;
        byte[] groupId = PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId, peerId,
            own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
        using var prior = vault.LoadDirectSetup(peerId);
        if (prior is not null)
        {
            if (prior.Request.AsSpan().SequenceEqual(request)) return true;
            // Someone who joined never asks again. So a new request means our last answer never reached them, unless
            // both of us wrote first: then our Welcome is still on its way and wins for as long as they can open it.
            bool joined = DirectConversationHandshake.IsRequest(prior.Request)
                ? vault.HasMessageFrom(peerId, Convert.ToHexString(groupId))
                : vault.LoadOutgoingIntroduction(peerId) is null ||
                    MlsKeyPackage.DecodeMlsMessage(prior.Request).Verify(MlsCipherSuite.PqHybrid0x0020, checked((ulong)now));
            if (joined) return false;
        }
        vault.AddHiddenConversation(peerId, groupId, now);
        AnswerDirectRequest(request, own, peer, now, replace: prior is not null);
        return true;
    }

    private void JoinIntroductionWelcome(byte[] packageBytes, byte[] welcomeBytes, WitnessedDirectory own, WitnessedContact peer, long now)
    {
        byte[] peerId = peer.Chain.AccountId;
        using (var prior = vault.LoadDirectSetup(peerId))
            if (prior?.Completed == true) return;
        var package = MlsKeyPackage.DecodeMlsMessage(packageBytes);
        if (!package.Verify(MlsCipherSuite.PqHybrid0x0020, checked((ulong)now))) return;
        byte[] reference = package.Reference(MlsCipherSuite.PqHybrid0x0020);
        var material = vault.LoadUploadedPackage(reference) ?? throw new InvalidOperationException("Unknown KeyPackage.");
        try
        {
            using var session = JoinDirectGroup(welcomeBytes, package, material.InitPrivate, material.LeafPrivate, own.Chain, peer.Chain, now);
            EnsureContactProofs(own, peer);
            vault.AddHiddenConversation(peerId, session.GroupContext.GroupId, now);
            vault.CommitDirectSetup(own.Chain, peer.Chain, packageBytes, welcomeBytes, reference, session, false, now);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material.InitPrivate);
            CryptographicOperations.ZeroMemory(material.LeafPrivate);
        }
        vault.DeleteUploadedPackage(reference);
        vault.SetKeyPackageStockChecked(0);
    }

    private async Task TopUpKeyPackagesAsync(CancellationToken token)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (vault.KeyPackageStockCheckedSince(now - PackageStockCheckSeconds)) return;
        vault.DeletePackagesCreatedBefore(now - PackageLifetimeSeconds);
        var pending = vault.LoadPendingPackageUploads(PackageBatch);
        if (pending.Count > 0 && !await UploadKeyPackageBatchAsync(pending, token).ConfigureAwait(false))
        {
            vault.SetKeyPackageStockChecked(now);
            return;
        }

        int missing = PackageStockTarget - vault.CountUploadedPackages();
        while (missing > 0)
        {
            int count = Math.Min(PackageBatch, missing);
            StoreKeyPackageBatch(count, now);
            pending = vault.LoadPendingPackageUploads(count);
            if (!await UploadKeyPackageBatchAsync(pending, token).ConfigureAwait(false)) break;
            missing -= count;
        }
        vault.SetKeyPackageStockChecked(now);
    }

    private void StoreKeyPackageBatch(int count, long now)
    {
        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
        try
        {
            for (int i = 0; i < count; i++)
            {
                using var package = CreateDirectPackage(account, now, now + PackageLifetimeSeconds);
                byte[] init = package.InitPrivateKey.ToArray(), leaf = package.EncryptionPrivateKey.ToArray();
                try
                {
                    vault.StoreUploadedPackage(package.Reference, init, leaf, package.KeyPackage.EncodeMlsMessage(), now);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(init);
                    CryptographicOperations.ZeroMemory(leaf);
                }
            }
        }
        finally { ClearAccountSecrets(account); }
    }

    private async Task<bool> UploadKeyPackageBatchAsync(
        List<(byte[] Reference, byte[] PackageBytes, long CreatedAt)> batch, CancellationToken token)
    {
        var items = batch.Select(x => (x.Reference, x.PackageBytes, x.CreatedAt + PackageLifetimeSeconds)).ToArray();
        try
        {
            await wire.UploadKeyPackagesAsync(items, token).ConfigureAwait(false);
            vault.FinishPackageUpload(batch.Select(x => x.Reference));
            return true;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            // An earlier attempt may have reached the service. Keep the private keys for any Welcome already sent.
            vault.FinishPackageUpload(batch.Select(x => x.Reference));
            return false;
        }
    }
}
