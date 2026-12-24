using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    public event Action<string, string, bool>? TypingReceived;
    public event Action<string>? PresencePingReceived;
    public event Action<string, long>? ProfileUpdated;
    public event Action<string>? GroupMetaUpdated;

    private MessagingEngine AttachEngineCallbacks(MessagingEngine engine)
    {
        engine.OnTypingReceived = (chatId, senderHex, isTyping) => TypingReceived?.Invoke(chatId, senderHex, isTyping);
        engine.OnPresencePingReceived = senderHex => PresencePingReceived?.Invoke(senderHex);
        engine.OnProfileUpdated = (senderHex, rev) => ProfileUpdated?.Invoke(senderHex, rev);
        engine.OnGroupMetaUpdated = groupChatId => GroupMetaUpdated?.Invoke(groupChatId);
        return engine;
    }

    public async Task<bool> SendTypingIndicatorAsync(byte[] peerAccountId, bool isTyping, CancellationToken ct = default)
    {
        if (peerAccountId.Length != 32) return false;
        if (!vault.ReadPrivacyPreferences().ShowTypingIndicators) return false;
        try
        {
            var own = await RefreshDirectoryCoreAsync(ct).ConfigureAwait(false);
            var peer = await RefreshPeerDirectoryAsync(peerAccountId, ct).ConfigureAwait(false);
            byte[] gid = PairingCeremony.DeriveCanonicalDirectGroupId(
                own.Chain.AccountId, peerAccountId, own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
            var engine = AttachEngineCallbacks(new MessagingEngine(vault, wire));
            return await engine.SendEphemeralEventAsync(
                gid, peerAccountId, own.Chain, peer.Chain, own.Freshness, peer.Freshness,
                ApplicationEventKind.TypingIndicator, [isTyping ? (byte)1 : (byte)0],
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            return false;
        }
    }

    public async Task<bool> SendPresencePingAsync(byte[] peerAccountId, CancellationToken ct = default)
    {
        if (peerAccountId.Length != 32) return false;
        var policy = vault.ReadPrivacyPreferences().OnlineStatusVisibility;
        var contact = vault.FindContact(peerAccountId);
        if (!PresenceTracker.MaySharePresence(policy, contact?.Trust)) return false;
        try
        {
            var own = await RefreshDirectoryCoreAsync(ct).ConfigureAwait(false);
            var peer = await RefreshPeerDirectoryAsync(peerAccountId, ct).ConfigureAwait(false);
            byte[] gid = PairingCeremony.DeriveCanonicalDirectGroupId(
                own.Chain.AccountId, peerAccountId, own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
            var engine = AttachEngineCallbacks(new MessagingEngine(vault, wire));
            return await engine.SendEphemeralEventAsync(
                gid, peerAccountId, own.Chain, peer.Chain, own.Freshness, peer.Freshness,
                ApplicationEventKind.PresencePing, [1],
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            return false;
        }
    }

    public async Task<int> BroadcastProfileUpdateAsync(CancellationToken ct = default)
    {
        var profile = vault.ReadLocalProfile();
        long rev = Math.Max(1, vault.ReadLocalProfileRevision());
        if (profile.Visibility == ProfileVisibility.Nobody) return 0;

        byte[]? avatar = profile.AvatarImage is { Length: > 0 and <= EncryptedVault.MaxSyncedAvatarBytes } raw
            ? raw
            : null;
        byte[]? hash = avatar is not null ? SHA256.HashData(avatar) : null;
        var payload = new ProfileUpdatePayload(rev, profile.DisplayNameOverride, profile.Visibility, avatar, hash).Encode();

        var snap = vault.BuildWorkspaceSnapshot(isOnline: true, hasMissingProof: false, summariesOnly: true);
        int sent = 0;
        var own = await RefreshDirectoryCoreAsync(ct).ConfigureAwait(false);
        var engine = AttachEngineCallbacks(new MessagingEngine(vault, wire));
        foreach (var friend in snap.Friends)
        {
            if (ct.IsCancellationRequested) break;
            if (friend.Trust != FriendTrustState.Verified) continue;
            byte[] peerId;
            try { peerId = Convert.FromHexString(friend.Id); }
            catch (FormatException) { continue; }
            try
            {
                var peer = await RefreshPeerDirectoryAsync(peerId, ct).ConfigureAwait(false);
                byte[] gid = PairingCeremony.DeriveCanonicalDirectGroupId(
                    own.Chain.AccountId, peerId, own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
                if (await engine.SendEphemeralEventAsync(
                    gid, peerId, own.Chain, peer.Chain, own.Freshness, peer.Freshness,
                    ApplicationEventKind.ProfileUpdate, payload,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct).ConfigureAwait(false))
                    sent++;
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidOperationException or TimeoutException) { }
        }
        return sent;
    }
}
