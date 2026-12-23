using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    // Direct setup is currently restricted to one active device per account.
    // Membership changes need a witnessed MLS repair before sending is allowed.
    public Task<byte[]> CreateDirectConversationRequestAsync(byte[] peerAccountId, CancellationToken ct = default)
    {
        byte[] peerId = peerAccountId.ToArray();
        return RunAsync(async token =>
        {
            var (own, peer) = await RefreshDirectPairAsync(peerId, token).ConfigureAwait(false);
            if (PairingCeremony.ShouldCreateCanonicalGroup(own.Chain.AccountId, peerId))
                throw new InvalidOperationException("This device is the canonical creator; accept the other contact's request.");
            return StageDirectRequest(peerId, own.Chain, peer.Chain, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        }, ct);
    }

    public Task<byte[]> AcceptDirectConversationRequestAsync(byte[] peerAccountId, byte[] exactRequest, CancellationToken ct = default)
    {
        byte[] peerId = peerAccountId.ToArray(), request = exactRequest.ToArray();
        return RunAsync(async token =>
        {
            var (own, peer) = await RefreshDirectPairAsync(peerId, token).ConfigureAwait(false);
            if (!PairingCeremony.ShouldCreateCanonicalGroup(own.Chain.AccountId, peerId))
                throw new InvalidOperationException("Only the canonical creator may accept a direct request.");
            using (var prior = vault.LoadDirectSetup(peerId))
            {
                if (prior is not null)
                {
                    if (!prior.Completed || prior.Response is null || !prior.Request.AsSpan().SequenceEqual(request))
                        throw new InvalidOperationException("A different conversation setup already exists.");
                    DirectConversationHandshake.VerifyResponse(prior.Response, serviceOrigin, own.Chain, peer.Chain, request);
                    return prior.Response;
                }
            }
            token.ThrowIfCancellationRequested();
            return AnswerDirectRequest(request, own, peer, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), replace: false);
        }, ct);
    }

    public Task<bool> CompleteDirectConversationAsync(byte[] peerAccountId, byte[] exactResponse, CancellationToken ct = default)
    {
        byte[] peerId = peerAccountId.ToArray(), response = exactResponse.ToArray();
        return RunAsync(async token =>
        {
            var (own, peer) = await RefreshDirectPairAsync(peerId, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            CompleteDirectRequest(response, own, peer, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            return true;
        }, ct);
    }

    private async Task<(WitnessedDirectory Own, WitnessedContact Peer)> RefreshDirectPairAsync(byte[] peerId, CancellationToken token)
    {
        RequireServiceSession();
        var own = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
        var peer = await RefreshPeerDirectoryAsync(peerId, token).ConfigureAwait(false);
        EnsureContactProofs(own, peer);
        if (own.Chain.ActiveDevices.Count != 1 || peer.Chain.ActiveDevices.Count != 1)
            throw new InvalidOperationException("Multi-device conversation admission requires MLS roster repair.");
        return (own, peer);
    }

    // Returns the request already waiting for this person. One that lapsed, or that no longer
    // matches either directory, can't be answered any more and is replaced.
    private byte[] StageDirectRequest(byte[] peerId, ControlChainState own, ControlChainState peer, long now)
    {
        using (var prior = vault.LoadDirectSetup(peerId))
        {
            if (prior?.Completed == true) throw new InvalidOperationException("Conversation already established.");
            if (prior is not null && DirectConversationHandshake.IsCurrentRequest(prior.Request, serviceOrigin, own, peer, now))
                return prior.Request;
        }
        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account unavailable.");
        try
        {
            // The package outlives the request, so a late answer can still be opened.
            using var package = CreateDirectPackage(account, now, now + PackageLifetimeSeconds);
            byte[] request = DirectConversationHandshake.CreateRequest(serviceOrigin, own, peer,
                account.OwnDeviceId, account.MlsSigningPrivateSeed, package, now + DirectConversationHandshake.NewRequestLifetimeSeconds);
            vault.StageDirectRequest(peerId, request, package);
            return request;
        }
        finally { ClearAccountSecrets(account); }
    }

    private byte[] AnswerDirectRequest(byte[] request, WitnessedDirectory own, WitnessedContact peer, long now, bool replace)
    {
        var verified = DirectConversationHandshake.VerifyRequest(request, serviceOrigin, peer.Chain, own.Chain, now);
        var package = MlsKeyPackage.DecodeMlsMessage(verified.Package);
        byte[] groupId = PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId, peer.Chain.AccountId,
            own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
        using var group = CreateDirectGroup(groupId, package, own.Chain, peer.Chain, now);
        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account unavailable.");
        try
        {
            byte[] response = DirectConversationHandshake.CreateResponse(serviceOrigin, own.Chain, peer.Chain,
                account.OwnDeviceId, account.MlsSigningPrivateSeed, request, group.WelcomeBytes!);
            EnsureContactProofs(own, peer);
            vault.CommitDirectSetup(own.Chain, peer.Chain, request, response,
                package.Reference(MlsCipherSuite.PqHybrid0x0020), group.NextSession, true, now, replace: replace);
            return response;
        }
        finally { ClearAccountSecrets(account); }
    }

    private void CompleteDirectRequest(byte[] response, WitnessedDirectory own, WitnessedContact peer, long now)
    {
        using var pending = vault.LoadDirectSetup(peer.Chain.AccountId) ?? throw new InvalidOperationException("No pending direct request.");
        if (pending.Completed)
        {
            if (pending.Response is null || !pending.Response.AsSpan().SequenceEqual(response))
                throw new CryptographicException("Direct setup response changed.");
            return;
        }
        // The other side checked the request's lifetime when they answered, and the answer names this exact request.
        var request = DirectConversationHandshake.VerifyRequest(pending.Request, serviceOrigin, own.Chain, peer.Chain, now, answered: true);
        var verified = DirectConversationHandshake.VerifyResponse(response, serviceOrigin, peer.Chain, own.Chain, pending.Request);
        var package = MlsKeyPackage.DecodeMlsMessage(request.Package);
        using var session = JoinDirectGroup(verified.Welcome, package,
            pending.InitPrivate ?? throw new InvalidDataException("Missing pending init key."),
            pending.LeafPrivate ?? throw new InvalidDataException("Missing pending leaf key."), own.Chain, peer.Chain, now);
        EnsureContactProofs(own, peer);
        vault.CommitDirectSetup(own.Chain, peer.Chain, pending.Request, response,
            package.Reference(MlsCipherSuite.PqHybrid0x0020), session, false, now);
    }

    // Valid slightly before now, because the other person's clock may be behind ours.
    private static MlsKeyPackageBundle CreateDirectPackage(StoredAccountState account, long now, long expires) =>
        MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020, MlsCredential.Basic(account.OwnDeviceId),
            account.MlsSigningPrivateSeed, account.MlsSigningPublicKey,
            checked((ulong)Math.Max(0, now - DirectConversationHandshake.ClockAllowanceSeconds)), checked((ulong)expires));

    private MlsCommitResult CreateDirectGroup(byte[] groupId, MlsKeyPackage package, ControlChainState own, ControlChainState peer, long now)
    {
        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account unavailable.");
        try
        {
            using var session = MlsGroupSession.CreateNewGroup(MlsCipherSuite.PqHybrid0x0020, groupId,
                MlsCredential.Basic(account.OwnDeviceId), account.MlsSigningPrivateSeed, account.MlsSigningPublicKey);
            var commit = session.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: package)], forcePath: true,
                nowUnixSeconds: checked((ulong)now), rosterValidator: DirectRoster(own, peer));
            if (commit.WelcomeBytes is not null) return commit;
            commit.Dispose();
            throw new CryptographicException("MLS Welcome missing.");
        }
        finally { ClearAccountSecrets(account); }
    }

    private MlsGroupSession JoinDirectGroup(byte[] welcome, MlsKeyPackage package, byte[] initPrivate, byte[] leafPrivate,
        ControlChainState own, ControlChainState peer, long now)
    {
        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account unavailable.");
        try
        {
            using var bundle = new MlsKeyPackageBundle(package, package.Reference(MlsCipherSuite.PqHybrid0x0020),
                initPrivate.ToArray(), leafPrivate.ToArray(), account.MlsSigningPrivateSeed.ToArray());
            return MlsGroupSession.JoinFromWelcome(welcome, bundle, nowUnixSeconds: checked((ulong)now), rosterValidator: DirectRoster(own, peer));
        }
        finally { ClearAccountSecrets(account); }
    }

    private static Func<MlsLeafNode, uint, bool> DirectRoster(ControlChainState own, ControlChainState peer) => (leaf, _) =>
        own.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ||
        peer.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity);
}
