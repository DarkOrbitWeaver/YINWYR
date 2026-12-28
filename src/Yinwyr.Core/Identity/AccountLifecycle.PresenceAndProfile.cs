using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Identity;

public readonly record struct GroupSendFlushResult(int Accepted, int Processed, bool WorkspaceChanged);

public sealed partial class AccountLifecycle
{
    public event Action<string, string, bool>? TypingReceived;
    public event Action<string, string, long>? GroupTypingReceived;
    public event Action<string>? PresencePingReceived;
    public event Action<string, long>? ProfileUpdated;
    public event Action<string>? GroupMetaUpdated;
    public static bool GroupTypingAvailable => AccountAvailability.CanSendMessages;
    private readonly SemaphoreSlim groupTypingGate = new(1, 1);

    private MessagingEngine AttachEngineCallbacks(MessagingEngine engine)
    {
        engine.OnTypingReceived = (chatId, senderHex, isTyping) => TypingReceived?.Invoke(chatId, senderHex, isTyping);
        if (GroupTypingAvailable)
            engine.OnGroupTypingReceived = (chatId, senderHex, expiresAt) =>
                GroupTypingReceived?.Invoke(chatId, senderHex, expiresAt);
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

    public async Task SendGroupTypingIndicatorAsync(string chatId, CancellationToken ct = default)
    {
        if (!GroupTypingAvailable || !groupTypingGate.Wait(0)) return;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(GroupTypingSignal.LifetimeSeconds));
            long startedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            await RunAsync(async token =>
            {
                RequireServiceSession();
                var meta = vault.LoadGroupMeta(chatId);
                if (meta is null) return false;
                var checkpoint = vault.ReadDirectoryCheckpoint();
                if (checkpoint.Unavailable) return false;
                var scope = new GroupTypingSignal(meta.ChatId, meta.Revision);
                var recipients = new List<byte[]>();
                foreach (var member in vault.LoadGroupMembers(chatId))
                {
                    token.ThrowIfCancellationRequested();
                    if (!vault.CanUseGroupTyping(scope, checkpoint.AccountId, member.AccountId) ||
                        vault.ReadPeerCheckpoint(member.AccountId) is not { } peerCheckpoint) continue;
                    byte[] directId = PairingCeremony.DeriveCanonicalDirectGroupId(checkpoint.AccountId, member.AccountId,
                        checkpoint.Generation, peerCheckpoint.RecoveryGeneration);
                    if (vault.HasMlsGroupSession(directId)) recipients.Add(member.AccountId);
                }
                if (recipients.Count == 0) return false;
                var own = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
                if (!own.OwnDeviceActive) return false;
                byte[] payload = GroupTypingSignal.Encode(Convert.FromHexString(scope.ChatId), scope.Revision);
                var engine = new MessagingEngine(vault, wire);
                foreach (byte[] peerId in recipients)
                {
                    token.ThrowIfCancellationRequested();
                    if (!vault.CanUseGroupTyping(scope, own.Chain.AccountId, peerId)) continue;
                    try
                    {
                        var peer = await RefreshPeerDirectoryAsync(peerId, token).ConfigureAwait(false);
                        byte[] directId = PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId, peerId,
                            own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
                        await engine.SendEphemeralEventAsync(directId, peerId, own.Chain, peer.Chain, own.Freshness,
                            peer.Freshness, ApplicationEventKind.GroupTypingIndicator, payload, startedAt, token)
                            .ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not SessionExpiredException && CanTryAgainLater(ex)) { }
                }
                return true;
            }, budget.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (CanTryAgainLater(ex) || ex is OperationCanceledException or Microsoft.Data.Sqlite.SqliteException) { }
        finally { groupTypingGate.Release(); }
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

    private async Task FlushPendingProfileUpdateAsync(WitnessedDirectory own, CancellationToken ct)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var update = vault.LoadDueProfileUpdate(now);
        if (update is null) return;
        byte[]? payload = null;
        try
        {
            if (!vault.SetProfileUpdateRetry(update.Revision, now + 120)) return;
            payload = update.Encode();
            var engine = AttachEngineCallbacks(new MessagingEngine(vault, wire));
            bool complete = true;
            foreach (byte[] peerId in vault.LoadDirectPeerIds())
            {
                ct.ThrowIfCancellationRequested();
                if (vault.ReadLocalProfileRevision() != update.Revision) return;
                try
                {
                    var peer = await RefreshPeerDirectoryAsync(peerId, ct).ConfigureAwait(false);
                    byte[] gid = PairingCeremony.DeriveCanonicalDirectGroupId(
                        own.Chain.AccountId, peerId, own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
                    complete &= await engine.SendEphemeralEventAsync(
                        gid, peerId, own.Chain, peer.Chain, own.Freshness, peer.Freshness,
                        ApplicationEventKind.ProfileUpdate, payload,
                        DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct, update.Revision).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not SessionExpiredException and not Yinwyr.Core.Transport.ServiceBusyException && CanTryAgainLater(ex))
                { complete = false; }
            }
            if (complete) vault.SetProfileUpdateRetry(update.Revision, null);
        }
        finally
        {
            if (payload is not null) CryptographicOperations.ZeroMemory(payload);
            if (update.AvatarBytes is { } thumb) CryptographicOperations.ZeroMemory(thumb);
        }
    }

    public async Task<int> BroadcastGroupMetaAsync(string chatId, CancellationToken ct = default, IReadOnlyList<byte[]>? extraRecipientIds = null)
    {
        var meta = vault.LoadGroupMeta(chatId);
        if (meta is null) return 0;
        byte[] groupId;
        try { groupId = Convert.FromHexString(chatId); }
        catch (FormatException) { return 0; }
        if (groupId.Length != 32) return 0;

        var members = vault.LoadGroupMembers(chatId);
        var memberIds = members.Select(m => m.AccountId).ToList();
        var adminIds = members.Where(m => m.IsAdmin).Select(m => m.AccountId).ToList();
        byte[] payload = new GroupMetaPayload(meta.Title, meta.Revision, memberIds, adminIds,
            meta.UpdatedAtUnixSeconds, groupId).Encode();
        var targets = extraRecipientIds is { Count: > 0 }
            ? memberIds.Concat(extraRecipientIds).ToList()
            : memberIds;
        return await FanOutToGroupMembersAsync(chatId, targets, ApplicationEventKind.GroupMeta, payload, ct).ConfigureAwait(false);
    }

    public async Task<int> BroadcastGroupMessageAsync(
        string chatId, string eventId, string bodyText, string? replyToId,
        long sentAtUnixSeconds, CancellationToken ct = default)
    {
        byte[] groupId;
        try { groupId = Convert.FromHexString(chatId); }
        catch (FormatException) { return 0; }
        if (groupId.Length != 32) return 0;

        var members = vault.LoadGroupMembers(chatId);
        byte[] payload = new GroupMessagePayload(groupId, eventId, bodyText, replyToId, sentAtUnixSeconds).Encode();
        return await FanOutToGroupMembersAsync(chatId, members.Select(m => m.AccountId).ToList(),
            ApplicationEventKind.GroupMessage, payload, ct).ConfigureAwait(false);
    }

    private readonly SemaphoreSlim pendingGroupFlushGate = new(1, 1);

    // One person whose directory proof can't be checked right now must not keep a message, or the news that a
    // member was removed, from everyone after them.
    private static bool CanTryAgainLater(Exception ex) => ex is HttpRequestException or IOException or
        InvalidOperationException or TimeoutException or InvalidDataException or CryptographicException;

    public async Task<int> FlushPendingGroupSendsAsync(CancellationToken ct = default) =>
        (await FlushPendingGroupSendsWithResultAsync(ct).ConfigureAwait(false)).Accepted;

    public async Task<GroupSendFlushResult> FlushPendingGroupSendsWithResultAsync(CancellationToken ct = default)
    {
        if (!pendingGroupFlushGate.Wait(0)) return default;
        try { return await FlushPendingGroupSendsCoreAsync(ct).ConfigureAwait(false); }
        finally { pendingGroupFlushGate.Release(); }
    }

    private async Task<GroupSendFlushResult> FlushPendingGroupSendsCoreAsync(CancellationToken ct)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var due = vault.LoadDuePendingGroupSends(now);
        if (due.Count == 0) return default;

        WitnessedDirectory own;
        try { own = await RefreshDirectoryCoreAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (CanTryAgainLater(ex))
        {
            return default;
        }

        int flushed = 0;
        int processed = 0;
        bool workspaceChanged = false;
        var engine = AttachEngineCallbacks(new MessagingEngine(vault, wire));
        foreach (var item in due)
        {
            if (ct.IsCancellationRequested) break;
            processed++;
            var contact = vault.FindContact(item.TargetAccountId);
            if (contact?.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned))
            {
                vault.CompletePendingGroupSend(item, accepted: false);
                workspaceChanged = true;
                continue;
            }
            var kind = (ApplicationEventKind)item.EventKind;
            if (kind is not (ApplicationEventKind.GroupMeta or ApplicationEventKind.GroupMessage))
            {
                vault.DeletePendingGroupSend(item.QueueId);
                continue;
            }
            if (kind == ApplicationEventKind.GroupMessage && !vault.IsGroupMember(item.ChatId, item.TargetAccountId))
            {
                vault.CompletePendingGroupSend(item, accepted: false);
                workspaceChanged = true;
                continue;
            }
            bool accepted = false;
            try
            {
                var peer = await RefreshPeerDirectoryAsync(item.TargetAccountId, ct).ConfigureAwait(false);
                if (kind == ApplicationEventKind.GroupMessage && !vault.IsGroupMember(item.ChatId, item.TargetAccountId))
                {
                    vault.CompletePendingGroupSend(item, accepted: false);
                    workspaceChanged = true;
                    continue;
                }
                byte[] gid = PairingCeremony.DeriveCanonicalDirectGroupId(
                    own.Chain.AccountId, item.TargetAccountId, own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
                accepted = await engine.SendEphemeralEventAsync(
                    gid, item.TargetAccountId, own.Chain, peer.Chain, own.Freshness, peer.Freshness,
                    kind, item.Payload, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (CanTryAgainLater(ex)) { }
            if (accepted || item.Attempts >= EncryptedVault.MaxPendingGroupSendAttempts)
            {
                vault.CompletePendingGroupSend(item, accepted);
                workspaceChanged = true;
                if (accepted) flushed++;
            }
            else vault.ReschedulePendingGroupSend(item.QueueId, item.Attempts, now);
        }
        return new GroupSendFlushResult(flushed, processed, workspaceChanged);
    }

    private async Task<int> FanOutToGroupMembersAsync(
        string chatId,
        IReadOnlyList<byte[]> memberIds,
        ApplicationEventKind kind,
        byte[] payload,
        CancellationToken ct)
    {
        var acct = vault.LoadAccountState();
        if (acct is null) return 0;
        byte[] ownId = acct.AccountId.ToArray();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        WitnessedDirectory? own = null;
        try { own = await RefreshDirectoryCoreAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) when (CanTryAgainLater(ex)) { }

        int sent = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var engine = own is not null ? AttachEngineCallbacks(new MessagingEngine(vault, wire)) : null;
        foreach (byte[] peerId in memberIds)
        {
            if (ct.IsCancellationRequested) break;
            if (peerId.Length != 32 || peerId.AsSpan().SequenceEqual(ownId)) continue;
            if (!seen.Add(Convert.ToHexString(peerId))) continue;
            var contact = vault.FindContact(peerId);
            if (contact?.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned)) continue;
            if (own is null || engine is null)
            {
                vault.EnqueuePendingGroupSend(chatId, peerId, (int)kind, payload, now);
                continue;
            }
            try
            {
                var peer = await RefreshPeerDirectoryAsync(peerId, ct).ConfigureAwait(false);
                byte[] gid = PairingCeremony.DeriveCanonicalDirectGroupId(
                    own.Chain.AccountId, peerId, own.Chain.RecoveryGeneration, peer.Chain.RecoveryGeneration);
                if (await engine.SendEphemeralEventAsync(
                    gid, peerId, own.Chain, peer.Chain, own.Freshness, peer.Freshness,
                    kind, payload, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), ct).ConfigureAwait(false))
                    sent++;
                else
                    vault.EnqueuePendingGroupSend(chatId, peerId, (int)kind, payload, now);
            }
            catch (Exception ex) when (CanTryAgainLater(ex))
            {
                vault.EnqueuePendingGroupSend(chatId, peerId, (int)kind, payload, now);
            }
        }
        return sent;
    }

    public async Task<int> BroadcastGroupControlAsync(
        string chatId, string targetEventId, GroupMessageAction action, string bodyText,
        long revisionOrder, long sentAtUnixSeconds, CancellationToken ct = default)
    {
        if (action == GroupMessageAction.Text || string.IsNullOrWhiteSpace(targetEventId)) return 0;
        byte[] groupId;
        try { groupId = Convert.FromHexString(chatId); }
        catch (FormatException) { return 0; }
        if (groupId.Length != 32) return 0;
        string mutationId = Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));
        byte[] payload = new GroupMessagePayload(groupId, mutationId, bodyText, null, sentAtUnixSeconds,
            action, targetEventId, Math.Max(1, revisionOrder)).Encode();
        var members = vault.LoadGroupMembers(chatId).Select(m => m.AccountId).ToList();
        return await FanOutToGroupMembersAsync(chatId, members, ApplicationEventKind.GroupMessage, payload, ct).ConfigureAwait(false);
    }
}
