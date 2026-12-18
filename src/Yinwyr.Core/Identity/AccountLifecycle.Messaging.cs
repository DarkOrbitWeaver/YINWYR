using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    public async Task ListenForInboxWakeAsync(Func<CancellationToken, Task> refresh, CancellationToken ct)
    {
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime);
        using var socket = await RunAsync(token =>
        {
            RequireServiceSession();
            long seconds = Math.Max(0, SessionExpiresAtUnixSeconds - DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            connection.CancelAfter(TimeSpan.FromSeconds(seconds));
            // Sign the handshake while session and proof-key changes are serialized.
            return Task.FromResult(wire.CreateWakeSocket());
        }, connection.Token).ConfigureAwait(false);

        // Catch up after subscribing so a message arriving during connect is not missed.
        await wire.ConnectWakeSocketAsync(socket, connection.Token).ConfigureAwait(false);
        await refresh(connection.Token).ConfigureAwait(false);
        await YinwyrWireClient.ReadWakeSignalsAsync(socket, refresh, connection.Token).ConfigureAwait(false);
    }

    public Task<SendOutcome> ForwardDirectTextAsync(byte[] peerAccountId, string chatId, string sourceChatId,
        string sourceEventId, string reviewedText, CancellationToken ct = default)
    {
        byte[] peerId = peerAccountId.ToArray();
        return RunAsync(async token =>
        {
            var (gid, own, peer) = await PrepareDirectSendAsync(peerId, chatId, token).ConfigureAwait(false);
            return await new MessagingEngine(vault, wire).EnqueueForwardedTextAsync(chatId, gid, peerId,
                own.Chain, peer.Chain, own.Freshness, peer.Freshness, sourceChatId, sourceEventId, reviewedText,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), token).ConfigureAwait(false);
        }, ct);
    }

    public Task<SendOutcome> SendDirectTextAsync(byte[] peerAccountId,string body,string? replyTo=null,CancellationToken ct=default,string? expectedChatId=null)
    {
        byte[] peerId=peerAccountId.ToArray();
        return RunAsync(async token=>
        {
            var (gid,own,peer)=await PrepareDirectSendAsync(peerId,expectedChatId,token).ConfigureAwait(false);
            return await new MessagingEngine(vault,wire).EnqueueAndSendTextAsync(Convert.ToHexString(gid),gid,
                peerId,own.Chain,peer.Chain,own.Freshness,peer.Freshness,body,replyTo,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),token).ConfigureAwait(false);
        },ct);
    }

    public Task<SendOutcome> SendDirectReactionAsync(byte[] peerAccountId,string chatId,string messageId,string reaction,
        CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray();
        return RunAsync(async token=>
        {
            var (gid,own,peer)=await PrepareDirectSendAsync(peerId,chatId,token).ConfigureAwait(false);
            return await new MessagingEngine(vault,wire).EnqueueAndSendReactionAsync(chatId,gid,peerId,
                own.Chain,peer.Chain,own.Freshness,peer.Freshness,messageId,reaction,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),token).ConfigureAwait(false);
        },ct);
    }

    public Task<SendOutcome> EditDirectMessageAsync(byte[] peerAccountId, string chatId, string messageId,
        string body, MessageRevision revision, CancellationToken ct = default)
    {
        byte[] peerId = peerAccountId.ToArray();
        return RunAsync(async token =>
        {
            var (gid, own, peer) = await PrepareDirectSendAsync(peerId, chatId, token).ConfigureAwait(false);
            return await new MessagingEngine(vault, wire).EnqueueAndSendEditAsync(chatId, gid, peerId,
                own.Chain, peer.Chain, own.Freshness, peer.Freshness, messageId, body,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), token, expectedRevision: revision).ConfigureAwait(false);
        }, ct);
    }

    public Task<SendOutcome> WithdrawDirectMessageAsync(byte[] peerAccountId, string chatId, string messageId,
        CancellationToken ct = default)
    {
        byte[] peerId = peerAccountId.ToArray();
        return RunAsync(async token =>
        {
            var (gid, own, peer) = await PrepareDirectSendAsync(peerId, chatId, token).ConfigureAwait(false);
            return await new MessagingEngine(vault, wire).EnqueueAndSendWithdrawAsync(chatId, gid, peerId,
                own.Chain, peer.Chain, own.Freshness, peer.Freshness, messageId,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(), token).ConfigureAwait(false);
        }, ct);
    }

    private async Task<(byte[] GroupId,WitnessedDirectory Own,WitnessedContact Peer)> PrepareDirectSendAsync(
        byte[] peerId,string? expectedChatId,CancellationToken ct)
    {
        RequireServiceSession();
        var own=await RefreshDirectoryCoreAsync(ct).ConfigureAwait(false);
        var peer=await RefreshPeerDirectoryAsync(peerId,ct).ConfigureAwait(false);
        EnsureContactProofs(own,peer);
        byte[] gid=PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId,peerId,own.Chain.RecoveryGeneration,peer.Chain.RecoveryGeneration);
        if(expectedChatId is not null && !string.Equals(expectedChatId,Convert.ToHexString(gid),StringComparison.Ordinal))
            throw new CryptographicException("This conversation belongs to a retired identity generation.");
        await ReconcileOrderedEpochsAsync(gid,own,peer,ct).ConfigureAwait(false);
        return (gid,own,peer);
    }

    public Task<int> ReceiveDirectMessagesAsync(byte[] peerAccountId,CancellationToken ct=default)
    {
        byte[] peerId=peerAccountId.ToArray();
        return RunAsync(async token=>
        {
            RequireServiceSession();
            var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            var peer=await RefreshPeerDirectoryAsync(peerId,token).ConfigureAwait(false);
            EnsureContactProofs(own,peer);
            byte[] gid=PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId,peerId,own.Chain.RecoveryGeneration,peer.Chain.RecoveryGeneration);
            int count=await ReconcileOrderedEpochsAsync(gid,own,peer,token).ConfigureAwait(false);
            var engine=new MessagingEngine(vault,wire);
            // Delivery receipts and pending outbound attempts use the same verified per-device grants.
            EnsureContactProofs(own,peer);
            await engine.RetryPendingOutboxAsync(own.Chain,peer.Chain,own.Freshness,peer.Freshness,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),token).ConfigureAwait(false);
            return count;
        },ct);
    }
}
