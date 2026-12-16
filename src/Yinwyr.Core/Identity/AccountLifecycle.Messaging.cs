using System.Security.Cryptography;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    public Task<SendOutcome> SendDirectTextAsync(byte[] peerAccountId,string body,string? replyTo=null,CancellationToken ct=default,string? expectedChatId=null)
    {
        byte[] peerId=peerAccountId.ToArray();
        return RunAsync(async token=>
        {
            RequireServiceSession();
            var own=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            var peer=await RefreshPeerDirectoryAsync(peerId,token).ConfigureAwait(false);
            EnsureContactProofs(own,peer);
            byte[] gid=PairingCeremony.DeriveCanonicalDirectGroupId(own.Chain.AccountId,peerId,own.Chain.RecoveryGeneration,peer.Chain.RecoveryGeneration);
            if(expectedChatId is not null && !string.Equals(expectedChatId,Convert.ToHexString(gid),StringComparison.Ordinal))
                throw new CryptographicException("This conversation belongs to a retired identity generation.");
            await ReconcileOrderedEpochsAsync(gid,own,peer,token).ConfigureAwait(false);
            return await new MessagingEngine(vault,wire).EnqueueAndSendTextAsync(Convert.ToHexString(gid),gid,
                peerId,own.Chain,peer.Chain,own.Freshness,peer.Freshness,body,replyTo,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),token).ConfigureAwait(false);
        },ct);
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
