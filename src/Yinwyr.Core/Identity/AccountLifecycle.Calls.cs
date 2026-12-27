using System.Security.Cryptography;
using Yinwyr.Core.Calls;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    public Task<DirectCallSession> StartDirectCallAsync(string chatId, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            StoredConversation conversation = vault.LoadConversation(chatId)
                ?? throw new InvalidOperationException("Conversation is unavailable.");
            if (conversation.Kind != ConversationKind.Direct)
                throw new InvalidOperationException("Calls are available only in direct conversations.");
            RequireMayCall(conversation);
            byte[] peerId = conversation.PeerAccountId.ToArray();
            var (groupId, own, peer) = await PrepareDirectSendAsync(peerId, chatId, token).ConfigureAwait(false);
            if (!groupId.AsSpan().SequenceEqual(conversation.GroupId))
                throw new CryptographicException("Conversation binding changed.");
            using MlsGroupSession group = vault.LoadMlsGroupSession(groupId)
                ?? throw new InvalidOperationException("Conversation security state is unavailable.");
            if (!MessagingEngine.ValidateGroupMembershipAgainstRosters(group, own.Chain, peer.Chain, out _))
                throw new CryptographicException("Conversation membership is not current.");

            byte[] callId = RandomNumberGenerator.GetBytes(32);
            byte[] contextHash = CallContextHash.Derive(groupId);
            CallSnapshot snapshot = await EnterCallAsync(callId,
                () => wire.OpenCallAsync(callId, contextHash, [peerId], token), token).ConfigureAwait(false);
            return new DirectCallSession(chatId, callId, contextHash, groupId, group.GroupContext.Epoch,
                peerId, snapshot, IsCaller: true);
        }, ct);

    public Task<IReadOnlyList<IncomingDirectCall>> GetPendingDirectCallsAsync(CancellationToken ct = default) =>
        RunAsync<IReadOnlyList<IncomingDirectCall>>(async token =>
        {
            RequireServiceSession();
            IReadOnlyList<PendingCall> calls = await wire.ListPendingCallsAsync(token).ConfigureAwait(false);
            if (calls.Count == 0) return Array.Empty<IncomingDirectCall>();

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            IReadOnlyList<StoredConversation> conversations = vault.LoadConversations();
            var incoming = new List<IncomingDirectCall>();
            foreach (PendingCall pending in calls)
            {
                token.ThrowIfCancellationRequested();
                if (pending.ExpiresAtUnixSeconds <= now) continue;
                StoredConversation? match = null;
                foreach (StoredConversation conversation in conversations)
                {
                    if (conversation.Kind != ConversationKind.Direct) continue;
                    if (!conversation.PeerAccountId.AsSpan().SequenceEqual(pending.CallerAccountId)) continue;
                    if (!CryptographicOperations.FixedTimeEquals(CallContextHash.Derive(conversation.GroupId), pending.ContextHash)) continue;
                    if (match is not null) { match = null; break; }
                    match = conversation;
                }
                if (match is null) continue;
                if (!MayCall(match)) continue;
                using MlsGroupSession? group = vault.LoadMlsGroupSession(match.GroupId);
                if (group is null || !group.TryFindLeafForDevice(pending.CallerDeviceId, out uint leaf) ||
                    leaf == group.OwnLeafIndex) continue;
                incoming.Add(new IncomingDirectCall(match.ChatId, pending, match.GroupId.ToArray()));
            }
            return incoming;
        }, ct);

    public Task<DirectCallSession> JoinDirectCallAsync(string chatId, PendingCall pending, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            StoredConversation conversation = vault.LoadConversation(chatId)
                ?? throw new InvalidOperationException("Conversation is unavailable.");
            if (conversation.Kind != ConversationKind.Direct)
                throw new InvalidOperationException("Calls are available only in direct conversations.");
            RequireMayCall(conversation);
            ValidatePendingCall(conversation, pending);
            var (groupId, own, peer) = await PrepareDirectSendAsync(conversation.PeerAccountId, chatId, token)
                .ConfigureAwait(false);
            if (!groupId.AsSpan().SequenceEqual(conversation.GroupId))
                throw new CryptographicException("Conversation binding changed.");
            using MlsGroupSession group = vault.LoadMlsGroupSession(groupId)
                ?? throw new InvalidOperationException("Conversation security state is unavailable.");
            if (!MessagingEngine.ValidateGroupMembershipAgainstRosters(group, own.Chain, peer.Chain, out _))
                throw new CryptographicException("Conversation membership is not current.");
            if (!group.TryFindLeafForDevice(pending.CallerDeviceId, out uint leaf) || leaf == group.OwnLeafIndex)
                throw new CryptographicException("Caller device is not an active member of this conversation.");

            CallSnapshot snapshot = await EnterCallAsync(pending.CallId,
                () => wire.JoinCallAsync(pending.CallId, pending.ContextHash, token), token).ConfigureAwait(false);
            return new DirectCallSession(chatId, pending.CallId, pending.ContextHash, groupId, group.GroupContext.Epoch,
                conversation.PeerAccountId.ToArray(), snapshot, IsCaller: false);
        }, ct);

    public Task<bool> DeclineDirectCallAsync(string chatId, PendingCall pending, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            StoredConversation conversation = vault.LoadConversation(chatId)
                ?? throw new InvalidOperationException("Conversation is unavailable.");
            if (conversation.Kind != ConversationKind.Direct)
                throw new InvalidOperationException("Calls are available only in direct conversations.");
            ValidatePendingCall(conversation, pending);
            await wire.DeclineCallAsync(pending.CallId, token).ConfigureAwait(false);
            return true;
        }, ct);

    public Task<CallSnapshot> RefreshCallStateAsync(DirectCallSession call, CancellationToken ct = default) =>
        RunAsync(token =>
        {
            RequireServiceSession();
            return wire.GetCallStateAsync(call.CallId, call.ContextHash, token);
        }, ct);

    public Task<IReadOnlyList<CallIceServer>> GetCallIceServersAsync(DirectCallSession call, CancellationToken ct = default) =>
        RunAsync(token =>
        {
            RequireServiceSession();
            return wire.GetCallIceServersAsync(call.CallId, token);
        }, ct);

    public Task<bool> LeaveCallAsync(byte[] callId, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            await wire.LeaveCallAsync(callId, token).ConfigureAwait(false);
            return true;
        }, ct);

    // Media keys are derived only from the current MLS epoch of the conversation.
    // A membership change increases the epoch and requires the call to be rebuilt.
    public Task<CallMediaKey> CreateOutboundCallMediaKeyAsync(DirectCallSession call, CallTrackKind track,
        CancellationToken ct = default) =>
        RunAsync(token =>
        {
            RequireServiceSession();
            using MlsGroupSession group = LoadCallGroup(call);
            StoredAccountState account = vault.LoadAccountState()
                ?? throw new InvalidOperationException("Account unavailable.");
            try
            {
                CallMediaKey key = CallMediaKey.CreateOutbound(group, call.CallId, account.OwnDeviceId, track);
                try
                {
                    vault.ClaimCallMediaKeyContext(call.CallId, group.GroupContext.GroupId,
                        group.GroupContext.Epoch, track, account.OwnDeviceId,
                        DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    return Task.FromResult(key);
                }
                catch
                {
                    key.Dispose();
                    throw;
                }
            }
            finally { ClearAccountSecrets(account); }
        }, ct);

    public Task<CallMediaKey> CreateInboundCallMediaKeyAsync(DirectCallSession call, byte[] senderDeviceId,
        CallTrackKind track, CancellationToken ct = default) =>
        RunAsync(token =>
        {
            RequireServiceSession();
            using MlsGroupSession group = LoadCallGroup(call);
            if (!group.TryFindLeafForDevice(senderDeviceId, out uint leaf) || leaf == group.OwnLeafIndex)
                throw new CryptographicException("Call sender is not an active member of this conversation.");
            CallMediaKey key = CallMediaKey.CreateInbound(group, call.CallId, leaf, senderDeviceId, track);
            try
            {
                vault.ClaimCallMediaKeyContext(call.CallId, group.GroupContext.GroupId, group.GroupContext.Epoch,
                    track, senderDeviceId, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                return Task.FromResult(key);
            }
            catch
            {
                key.Dispose();
                throw;
            }
        }, ct);

    public Task<SfuSessionInfo> OpenSfuSessionAsync(DirectCallSession call, CallTrackKind track,
        CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            return await wire.OpenSfuSessionAsync(call.CallId, track, token).ConfigureAwait(false);
        }, ct);

    public Task<SfuReceiveSessionInfo> RotateSfuReceiveSessionAsync(DirectCallSession call, CallTrackKind track,
        CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            return await wire.RotateSfuReceiveSessionAsync(call.CallId, track, token).ConfigureAwait(false);
        }, ct);
    public Task UnpublishCallTrackAsync(DirectCallSession call, CallTrackKind track,
        CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            await wire.UnpublishCallTrackAsync(call.CallId, track, token).ConfigureAwait(false);
            return true;
        }, ct);

    public Task<SfuCallDescription> PublishCallTrackAsync(DirectCallSession call, SfuSessionInfo sfu,
        string mid, CallTrackKind track, string offerSdp, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            return await wire.PublishCallTrackAsync(call.CallId, sfu.PublishSessionId, mid, track, offerSdp, token)
                .ConfigureAwait(false);
        }, ct);

    public Task<SfuCallDescription> SubscribeCallTrackAsync(DirectCallSession call, SfuSessionInfo sfu,
        string remotePublishSessionId, byte[] remoteDeviceId, CallTrackKind track, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            return await wire.SubscribeCallTrackAsync(call.CallId, sfu.ReceiveSessionId, remotePublishSessionId,
                remoteDeviceId, track, token).ConfigureAwait(false);
        }, ct);

    public Task RenegotiateCallAsync(DirectCallSession call, SfuSessionInfo sfu, string answerSdp,
        CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            await wire.RenegotiateCallAsync(call.CallId, sfu.ReceiveSessionId, answerSdp, token).ConfigureAwait(false);
            return true;
        }, ct);
    public Task<bool> IsCallEpochCurrentAsync(DirectCallSession call, CancellationToken ct = default) =>
        RunAsync(token =>
        {
            RequireServiceSession();
            using MlsGroupSession? group = vault.LoadMlsGroupSession(call.GroupId);
            return Task.FromResult(group is not null && group.GroupContext.Epoch == call.GroupEpoch);
        }, ct);
    private MlsGroupSession LoadCallGroup(DirectCallSession call)
    {
        StoredConversation conversation = vault.LoadConversation(call.ChatId)
            ?? throw new InvalidOperationException("Conversation is unavailable.");
        if (!conversation.GroupId.AsSpan().SequenceEqual(call.GroupId) ||
            !conversation.PeerAccountId.AsSpan().SequenceEqual(call.PeerAccountId))
            throw new CryptographicException("Call conversation binding changed.");
        MlsGroupSession group = vault.LoadMlsGroupSession(call.GroupId)
            ?? throw new InvalidOperationException("Conversation security state is unavailable.");
        if (group.GroupContext.Epoch != call.GroupEpoch)
        {
            group.Dispose();
            throw new CryptographicException("Conversation membership changed; rebuild the call.");
        }
        return group;
    }

    private async Task<CallSnapshot> EnterCallAsync(byte[] callId, Func<Task<CallSnapshot>> enter, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            CallSnapshot result = await enter().ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return result;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OperationCanceledException or
            HttpRequestException { StatusCode: null or >= (System.Net.HttpStatusCode)500 })
        {
            // A lost reply can leave this device joined. Clean up while the session still allows it.
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await wire.LeaveCallAsync(callId, budget.Token).ConfigureAwait(false); }
            catch (Exception leave) when (leave is HttpRequestException or IOException or InvalidDataException or
                InvalidOperationException or OperationCanceledException) { }
            throw;
        }
    }

    private bool MayCall(StoredConversation conversation) =>
        vault.FindContact(conversation.PeerAccountId) is { } contact && StoredContact.MayCall(contact.Trust, contact.IsNewPerson);

    private void RequireMayCall(StoredConversation conversation)
    {
        if (!MayCall(conversation)) throw new InvalidOperationException("Add this person as a friend to call them.");
    }

    private void ValidatePendingCall(StoredConversation conversation, PendingCall pending)
    {
        if (!conversation.PeerAccountId.AsSpan().SequenceEqual(pending.CallerAccountId) ||
            !CryptographicOperations.FixedTimeEquals(CallContextHash.Derive(conversation.GroupId), pending.ContextHash))
            throw new CryptographicException("Call invitation does not match this conversation.");
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (pending.ExpiresAtUnixSeconds <= now)
            throw new InvalidOperationException("This call invitation has expired.");
    }
}
