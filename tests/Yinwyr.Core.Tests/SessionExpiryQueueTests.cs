using System.Net;
using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;
using Xunit;

namespace Yinwyr.Core.Tests;

// A send attempted with no live service session must become a durable local
// pending row (like an offline send), never a thrown-away intent or a false
// Failed mark. The lifecycle here is never activated, so its session is
// expired from the start and the counting handler proves zero network use.
public sealed class SessionExpiryQueueTests
{
    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required string DirectoryPath;
        public required byte[] Key;
        public required EncryptedVault Vault;
        public required AccountLifecycle Lifecycle;
        public required YinwyrWireClient Wire;
        public required CountingHandler Handler;
        public required byte[] Peer;
        public required byte[] Group;
        public required string ChatId;

        public async ValueTask DisposeAsync()
        {
            await Lifecycle.DisposeAsync();
            Wire.Dispose();
            Vault.Dispose();
            CryptographicOperations.ZeroMemory(Key);
            Directory.Delete(DirectoryPath, recursive: true);
        }
    }

    private static async Task<Fixture> CreateFixtureAsync()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-session-expiry-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] peer = RandomNumberGenerator.GetBytes(32);
        byte[] group = RandomNumberGenerator.GetBytes(32);
        string chatId = Convert.ToHexString(group).ToLowerInvariant();
        var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO account_meta(id,account_id,handle,display_name,own_device_id,is_approving_device,
                    service_p256_priv,service_p256_pub,mls_sig_priv,mls_sig_pub,archive_writer_priv,archive_writer_pub,
                    wrapped_admin_priv,head_digest,hw_recovery_gen,hw_sequence,hw_deletion_floor,hw_witness_ts,
                    is_retired,is_frozen)
                VALUES(1,$account,'me','Me',$device,1,$zero,$zero,$zero,$zero,$zero,$zero,NULL,$zero,1,1,0,0,0,0);
                """;
            cmd.Parameters.AddWithValue("$account", RandomNumberGenerator.GetBytes(32));
            cmd.Parameters.AddWithValue("$device", RandomNumberGenerator.GetBytes(16));
            cmd.Parameters.AddWithValue("$zero", new byte[32]);
            cmd.ExecuteNonQuery();
        });
        vault.EnsureConversation(new StoredConversation(chatId, peer, group, false, false, false, 1_700_000_000));
        vault.UpsertContact(new StoredContact(peer, new byte[32], "mira", "Mira",
            FriendTrustState.Verified, null, null, "fp", null, 1_700_000_000));
        var handler = new CountingHandler();
        var wire = new YinwyrWireClient(new Uri("https://api.yinwyr.example"), handler);
        var lifecycle = new AccountLifecycle(vault, wire, "https://api.yinwyr.example");
        Assert.Equal(0, lifecycle.SessionExpiresAtUnixSeconds);
        return new Fixture
        {
            DirectoryPath = directory.FullName,
            Key = key,
            Vault = vault,
            Lifecycle = lifecycle,
            Wire = wire,
            Handler = handler,
            Peer = peer,
            Group = group,
            ChatId = chatId,
        };
    }

    [Fact]
    public async Task TextSendQueuesDurablyWhenSessionExpired()
    {
        await using var fx = await CreateFixtureAsync();
        long revision = fx.Vault.SaveDraftRevision(fx.ChatId, "still here", 1_700_000_000);
        var outcome = await fx.Lifecycle.SendDirectTextAsync(fx.Peer, "still here",
            expectedChatId: fx.ChatId, draftRevision: revision);
        Assert.Equal(MessageDeliveryState.Queued, outcome.State);
        Assert.False(string.IsNullOrEmpty(outcome.EventId));
        Assert.Equal(0, fx.Handler.Requests);

        var pending = fx.Vault.LoadPendingTextSends(fx.ChatId, fx.Peer, includeFailed: false);
        var row = Assert.Single(pending);
        Assert.Equal(outcome.EventId, row.EventId);
        Assert.Equal("still here", row.Body);

        var conversation = fx.Vault.BuildWorkspaceSnapshot(false, false).Conversations
            .Single(c => c.Id == fx.ChatId);
        Assert.True(string.IsNullOrEmpty(conversation.Draft));

        string path = Path.Combine(fx.DirectoryPath, "vault.db");
        byte[] keyCopy = fx.Key.ToArray();
        await fx.Lifecycle.DisposeAsync();
        fx.Vault.Dispose();
        using var reopened = EncryptedVault.OpenExisting(path, keyCopy);
        CryptographicOperations.ZeroMemory(keyCopy);
        Assert.Single(reopened.LoadPendingTextSends(fx.ChatId, fx.Peer, includeFailed: false));
    }

    [Fact]
    public async Task TextIsStoredBeforeTheSendReportsProgress()
    {
        await using var fx = await CreateFixtureAsync();
        string? stored = null;
        var outcome = await fx.Lifecycle.SendDirectTextAsync(fx.Peer, "first", expectedChatId: fx.ChatId,
            stored: () => stored = Assert.Single(fx.Vault.LoadPendingTextSends(fx.ChatId, fx.Peer)).EventId);
        Assert.Equal(outcome.EventId, stored);
    }

    [Fact]
    public async Task QueuedTextIsNormalisedAndBlankTextIsNotQueued()
    {
        await using var fx = await CreateFixtureAsync();
        long revision = fx.Vault.SaveDraftRevision(fx.ChatId, "  111\n\n\n\n\n333  ", 1_700_000_000);
        var outcome = await fx.Lifecycle.SendDirectTextAsync(fx.Peer, "  111\n\n\n\n\n333  ",
            expectedChatId: fx.ChatId, draftRevision: revision);
        Assert.Equal(MessageDeliveryState.Queued, outcome.State);
        var row = Assert.Single(fx.Vault.LoadPendingTextSends(fx.ChatId, fx.Peer, includeFailed: false));
        Assert.Equal("111\n\n333", row.Body);
        var conversation = fx.Vault.BuildWorkspaceSnapshot(false, false).Conversations.Single(c => c.Id == fx.ChatId);
        Assert.True(string.IsNullOrEmpty(conversation.Draft));
        Assert.Null(fx.Vault.QueuePendingTextSend(fx.Peer, fx.ChatId, " \n\n \t", null, 1_700_000_001));
    }

    [Fact]
    public async Task TextLeftInARetiredChatFailsInsteadOfWaitingForever()
    {
        await using var fx = await CreateFixtureAsync();
        string current = new('A', 64);
        fx.Vault.EnsureConversation(new StoredConversation(current, fx.Peer, RandomNumberGenerator.GetBytes(32), false, false, false, 1_700_000_000));
        await fx.Lifecycle.SendDirectTextAsync(fx.Peer, "old chat", expectedChatId: fx.ChatId);
        await fx.Lifecycle.SendDirectTextAsync(fx.Peer, "current chat", expectedChatId: current);

        Assert.True(fx.Vault.FailPendingSendsOutside(current, fx.Peer));
        Assert.False(fx.Vault.FailPendingSendsOutside(current, fx.Peer));
        Assert.Equal("current chat", Assert.Single(fx.Vault.LoadPendingTextSends(includeFailed: false)).Body);
        var failed = Assert.Single(fx.Vault.LoadPendingTextSends(fx.ChatId));
        Assert.Equal(MessageDeliveryState.Failed, failed.Delivery);
        Assert.False(string.IsNullOrEmpty(failed.Reason));
    }

    [Fact]
    public async Task AttachmentSendQueuesAndKeepsStagedDraftWhenSessionExpired()
    {
        await using var fx = await CreateFixtureAsync();
        byte[] content = RandomNumberGenerator.GetBytes(2048);
        try
        {
            Guid id = await fx.Vault.StageFileAttachmentAsync(fx.Group, "photo.png",
                new MemoryStream(content, writable: false), default, fx.ChatId);
            var outcome = await fx.Lifecycle.SendDirectAttachmentAsync(fx.Peer, fx.ChatId, id, null);
            Assert.Equal(MessageDeliveryState.Queued, outcome.State);
            Assert.False(string.IsNullOrEmpty(outcome.EventId));
            Assert.Equal(0, fx.Handler.Requests);

            var pending = fx.Vault.LoadPendingAttachmentSends(fx.ChatId, fx.Peer, includeFailed: false);
            var row = Assert.Single(pending);
            Assert.Equal(id, row.AttachmentId);
// Queueing consumes the composer draft binding; the staged bytes
            // stay available for the later sealed send.
            using var staged = fx.Vault.ReadStagedAttachmentForTransfer(fx.Group, id);
            Assert.NotEmpty(staged.Manifest); Assert.NotEmpty(staged.Ciphertext);
        }
        finally { CryptographicOperations.ZeroMemory(content); }
    }

    [Fact]
    public async Task SyncUnderExpiryLeavesQueuedRowsUntouched()
    {
        await using var fx = await CreateFixtureAsync();
        long revision = fx.Vault.SaveDraftRevision(fx.ChatId, "later", 1_700_000_000);
        var outcome = await fx.Lifecycle.SendDirectTextAsync(fx.Peer, "later",
            expectedChatId: fx.ChatId, draftRevision: revision);
        Assert.Equal(MessageDeliveryState.Queued, outcome.State);

        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => fx.Lifecycle.SyncPendingDirectInboxesAsync());
        Assert.Equal(0, fx.Handler.Requests);

        var row = Assert.Single(fx.Vault.LoadPendingTextSends(fx.ChatId, fx.Peer, includeFailed: false));
        Assert.Equal(outcome.EventId, row.EventId);
    }

    [Fact]
    public async Task ReactionUnderExpiryThrowsWithoutQueueing()
    {
        await using var fx = await CreateFixtureAsync();
        await Assert.ThrowsAnyAsync<InvalidOperationException>(
            () => fx.Lifecycle.SendDirectReactionAsync(fx.Peer, fx.ChatId, "some-event", "👍"));
        Assert.Empty(fx.Vault.LoadPendingTextSends(fx.ChatId, fx.Peer, includeFailed: true));
        Assert.Equal(0, fx.Handler.Requests);
    }

    [Fact]
    public async Task VoiceNoteAndStickerDraftsQueueOfflineWhilePastedTextStaysRejected()
    {
        await using var fx = await CreateFixtureAsync();
        using var capture = new VoiceNoteCaptureBuffer();
        capture.Append([100, -200, 300]);
        using var note = capture.Finish();
        Guid voice = fx.Vault.StageVoiceAttachment(fx.Group, fx.ChatId, note, default);
        Assert.Equal(MessageDeliveryState.Queued,
            (await fx.Lifecycle.SendDirectAttachmentAsync(fx.Peer, fx.ChatId, voice, null)).State);

        Guid stickerId = fx.Vault.SaveLocalSticker("Red", Convert.FromHexString(
            "89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c489" +
            "00000010494441547801010500faff00ff0000ff050001fffa5c88d10000000049454e44ae426082"));
        Guid sticker = fx.Vault.StageLocalSticker(fx.Group, fx.ChatId, stickerId, default);
        Assert.Equal(MessageDeliveryState.Queued,
            (await fx.Lifecycle.SendDirectAttachmentAsync(fx.Peer, fx.ChatId, sticker, null)).State);

        Guid pasted = fx.Vault.StagePastedTextAttachment(fx.Group, fx.ChatId, "pasted words", default);
        await Assert.ThrowsAnyAsync<Exception>(
            () => fx.Lifecycle.SendDirectAttachmentAsync(fx.Peer, fx.ChatId, pasted, null));
        Assert.True(fx.Vault.HasAttachmentDraft(fx.ChatId, fx.Group, pasted));
        var pending = fx.Vault.LoadPendingAttachmentSends(fx.ChatId, fx.Peer, includeFailed: false);
        Assert.Equal(2, pending.Count);
        Assert.DoesNotContain(pending, p => p.AttachmentId == pasted);
        Assert.Equal(0, fx.Handler.Requests);
    }
}
