using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class SavedMessageTests
{
    [Fact]
    public void HiddenProfileUpdateSurvivesRestartAndCannotBeClearedByAnEarlierReceipt()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-profile-retry-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        string path = Path.Combine(directory.FullName, "vault.db");
        try
        {
            long firstRevision;
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                SeedAccount(vault, RandomNumberGenerator.GetBytes(32));
                vault.SetLocalProfileBatch("Fixture Alias", false, null, null, ProfileVisibility.ContactsOnly);
                var visible = Assert.IsType<ProfileUpdatePayload>(vault.LoadDueProfileUpdate(100));
                firstRevision = visible.Revision;
                Assert.Equal("Fixture Alias", visible.DisplayName);
                Assert.True(vault.SetProfileUpdateRetry(firstRevision, 220));
                vault.SetLocalProfileBatch("Fixture Alias", false, null, null, ProfileVisibility.Nobody);
                Assert.False(vault.SetProfileUpdateRetry(firstRevision, null));
            }

            using var reopened = EncryptedVault.OpenExisting(path, key);
            var hidden = Assert.IsType<ProfileUpdatePayload>(reopened.LoadDueProfileUpdate(101));
            Assert.True(hidden.Revision > firstRevision);
            Assert.Equal(ProfileVisibility.Nobody, hidden.Visibility);
            Assert.Null(hidden.DisplayName);
            Assert.Null(hidden.AvatarBytes);
            Assert.True(reopened.SetProfileUpdateRetry(hidden.Revision, 221));
            Assert.Null(reopened.LoadDueProfileUpdate(220));
            Assert.NotNull(reopened.LoadDueProfileUpdate(221));
            Assert.True(reopened.SetProfileUpdateRetry(hidden.Revision, null));
            Assert.Null(reopened.LoadDueProfileUpdate(222));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public void DeferredOwnerRowsDoNotBlockNewerWorkAfterReopen()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-owner-retry-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] sibling = RandomNumberGenerator.GetBytes(16);
        string path = Path.Combine(directory.FullName, "vault.db");
        try
        {
            string newest;
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                SeedAccount(vault, RandomNumberGenerator.GetBytes(32));
                vault.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO devices VALUES($device,'Sibling',X'',X'',X'',100,0,0);";
                    cmd.Parameters.AddWithValue("$device", sibling);
                    cmd.ExecuteNonQuery();
                });
                string chat = vault.EnsureSavedConversation()!.ChatId;
                for (int i = 0; i < 64; i++) vault.AppendSavedText(chat, "Earlier", null, 101 + i);
                newest = vault.AppendSavedText(chat, "Newer", null, 200);
                var firstBatch = vault.LoadPendingOwnerSyncRows(200);
                Assert.Equal(64, firstBatch.Count);
                Assert.DoesNotContain(firstBatch, row => row.EventId == newest);
                foreach (var row in firstBatch) vault.DeferOwnerSyncRow(row, 260);
            }

            using var reopened = EncryptedVault.OpenExisting(path, key);
            Assert.Equal(newest, Assert.Single(reopened.LoadPendingOwnerSyncRows(259)).EventId);
            Assert.Equal(64, reopened.LoadPendingOwnerSyncRows(260).Count);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public void UpgradingPreservesThePendingOwnerEnvelopeAndLocalMessage()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-owner-outbox-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] sibling = RandomNumberGenerator.GetBytes(16);
        byte[] delivery = RandomNumberGenerator.GetBytes(16);
        byte[] sealedBytes = RandomNumberGenerator.GetBytes(128);
        byte[] digest = SHA384.HashData(sealedBytes);
        string path = Path.Combine(directory.FullName, "vault.db");
        try
        {
            string eventId;
            string chatId;
            using (var old = EncryptedVault.OpenOrCreate(path, key))
            {
                SeedAccount(old, RandomNumberGenerator.GetBytes(32));
                chatId = old.EnsureSavedConversation()?.ChatId ?? throw new InvalidOperationException();
                old.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "INSERT INTO devices VALUES($device,'Sibling',X'',X'',X'',100,0,0);";
                    cmd.Parameters.AddWithValue("$device", sibling);
                    cmd.ExecuteNonQuery();
                });
                eventId = old.AppendSavedText(chatId, "Before upgrade", null, 101);
                old.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        UPDATE owner_sync_outbox SET delivery_id=$delivery,sealed_bytes=$ciphertext,payload_digest=$digest,expires_at=1000;
                        DROP TRIGGER remove_owner_attachment_sync;
                        ALTER TABLE owner_sync_outbox RENAME TO saved_sync_outbox;
                        PRAGMA user_version=11;
                        """;
                    cmd.Parameters.AddWithValue("$delivery", delivery);
                    cmd.Parameters.AddWithValue("$ciphertext", sealedBytes);
                    cmd.Parameters.AddWithValue("$digest", digest);
                    cmd.ExecuteNonQuery();
                });
            }

            using var upgraded = EncryptedVault.OpenExisting(path, key);
            var pending = Assert.Single(upgraded.LoadPendingOwnerSyncRows(101));
            Assert.Equal(eventId, pending.EventId);
            Assert.Equal(sibling, pending.TargetDeviceId);
            Assert.Equal(delivery, pending.DeliveryId);
            Assert.Equal(sealedBytes, pending.SealedBytes);
            Assert.Equal(digest, pending.PayloadDigest);
            Assert.Throws<InvalidOperationException>(() =>
                upgraded.ConfirmOwnerSyncEnvelope(eventId, sibling, new byte[16], digest, [sibling]));
            var conversation = Assert.Single(upgraded.BuildWorkspaceSnapshot(false, false).Conversations, c => c.Id == chatId);
            Assert.Equal("Before upgrade", Assert.Single(conversation.Messages).Body);
            Assert.Equal(MessageDeliveryState.Queued, Assert.Single(conversation.Messages).Delivery);
            upgraded.ConfirmOwnerSyncEnvelope(eventId, sibling, delivery, digest, [sibling]);
            Assert.Empty(upgraded.LoadPendingOwnerSyncRows(101));
            var refreshed = Assert.Single(upgraded.BuildWorkspaceSnapshot(false, false).Conversations, c => c.Id == chatId);
            Assert.Equal(MessageDeliveryState.Synced, Assert.Single(refreshed.Messages).Delivery);
            Assert.False(upgraded.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT 1 FROM sqlite_schema WHERE name='saved_sync_outbox';";
                return cmd.ExecuteScalar() is not null;
            }));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public void SavedConversationIsPrivateStableAndOwnsItsMessages()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-saved-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] accountId = RandomNumberGenerator.GetBytes(32);
        string path = Path.Combine(directory.FullName, "vault.db");
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                SeedAccount(vault, accountId);
                var saved = vault.EnsureSavedConversation() ?? throw new InvalidOperationException();
                var again = vault.EnsureSavedConversation() ?? throw new InvalidOperationException();
                Assert.Equal(saved.ChatId, again.ChatId);
                Assert.Equal(ConversationKind.SavedMessages, saved.Kind);
                Assert.True(saved.IsPinned);
                Assert.True(vault.IsSavedConversation(saved.ChatId));

                long draftRevision = vault.SaveDraftRevision(saved.ChatId, "Private note", 99);
                string first = vault.AppendSavedText(saved.ChatId, "Private note", null, 100, draftRevision);
                string second = vault.AppendSavedText(saved.ChatId, "A reply", first, 101);
                Assert.False(string.IsNullOrEmpty(first));
                Assert.NotEqual(first, second);

                var conversation = Assert.Single(vault.BuildWorkspaceSnapshot(false, false).Conversations,
                    c => c.Id == saved.ChatId);
                Assert.Equal("Saved messages", conversation.DisplayName);
                Assert.True(conversation.IsSelfConversation);
                Assert.Equal(FriendTrustState.Verified, conversation.Trust);
                Assert.Equal(Convert.ToHexString(accountId), conversation.PeerAccountId);
                Assert.Equal("", conversation.Draft);
                Assert.Equal(2, conversation.Messages.Count);
                Assert.All(conversation.Messages, message =>
                {
                    Assert.True(message.IsOwn);
                    Assert.Equal(MessageDeliveryState.Saved, message.Delivery);
                    Assert.False(message.CanSave);
                });
                Assert.Equal("Private note", conversation.Messages[1].ReplyPreview);
                var revision = conversation.Messages[0].Revision ?? throw new InvalidOperationException();
                Assert.True(vault.EditSavedMessage(saved.ChatId, first, "Edited note", revision, 102));
                Assert.False(vault.EditSavedMessage(saved.ChatId, first, "Stale edit", revision, 103));
                var edited = Assert.Single(vault.BuildWorkspaceSnapshot(false, false).Conversations,
                    c => c.Id == saved.ChatId).Messages.First(m => m.Id == first);
                Assert.Equal("Edited note", edited.Body);
                Assert.True(edited.IsEdited);

                Assert.True(vault.DeleteLocalMessage(saved.ChatId, second, 104));
                Assert.Single(vault.BuildWorkspaceSnapshot(false, false).Conversations
                    .Single(c => c.Id == saved.ChatId).Messages);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public void SavingCopiesKeepsContentAfterTheSourceChatIsDeleted()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-saved-copy-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] accountId = RandomNumberGenerator.GetBytes(32);
        byte[] peerId = RandomNumberGenerator.GetBytes(32);
        byte[] sourceGroup = RandomNumberGenerator.GetBytes(32);
        string sourceChat = Convert.ToHexString(sourceGroup);
        string path = Path.Combine(directory.FullName, "vault.db");
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(path, key);
            SeedAccount(vault, accountId);
            vault.EnsureConversation(new StoredConversation(sourceChat, peerId, sourceGroup, false, false, false, 1));
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at,is_unread)
                    VALUES('text-source',$chat,$peer,$device,1,'text','Keep this text',5,1,0);
                    """;
                cmd.Parameters.AddWithValue("$chat", sourceChat);
                cmd.Parameters.AddWithValue("$peer", peerId);
                cmd.Parameters.AddWithValue("$device", new byte[16]);
                cmd.ExecuteNonQuery();
            });
            SeedCachedAttachment(vault, sourceChat, sourceGroup, "attachment-source", peerId, "note.txt", "cached bytes");

            string savedTextId = vault.SaveTextCopyToSaved(sourceChat, "text-source", 10);
            string savedAttachmentId = vault.SaveCachedAttachmentCopyToSaved(sourceChat, "attachment-source", 11);
            var saved = vault.EnsureSavedConversation() ?? throw new InvalidOperationException();

            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "DELETE FROM message_attachment_chunks WHERE event_id='attachment-source';";
                Assert.NotEqual(0, cmd.ExecuteNonQuery());
            });
            Assert.Throws<AttachmentNotDownloadedException>(() =>
                vault.SaveCachedAttachmentCopyToSaved(sourceChat, "attachment-source", 11));

            Assert.True(vault.DeleteLocalConversation(sourceChat, 12));
            var conversation = Assert.Single(vault.BuildWorkspaceSnapshot(false, false).Conversations,
                c => c.Id == saved.ChatId);
            Assert.Equal(2, conversation.Messages.Count);
            var textCopy = Assert.Single(conversation.Messages, m => m.Id == savedTextId);
            Assert.Equal("Keep this text", textCopy.Body);
            var attachmentCopy = Assert.Single(conversation.Messages, m => m.Id == savedAttachmentId);
            Assert.Equal("note.txt", attachmentCopy.Attachment?.Name);

            using var stored = vault.ReadMessageAttachment(saved.ChatId, savedAttachmentId, saved.GroupId);
            byte[] plaintext = AttachmentManifest.Open(stored.Manifest, saved.GroupId, stored.Ciphertext);
            try { Assert.Equal("cached bytes", System.Text.Encoding.UTF8.GetString(plaintext)); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task SavedConversationStagesAndCommitsAttachments()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-saved-attachment-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] accountId = RandomNumberGenerator.GetBytes(32);
        string path = Path.Combine(directory.FullName, "vault.db");
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(path, key);
            SeedAccount(vault, accountId);
            var saved = vault.EnsureSavedConversation() ?? throw new InvalidOperationException();
            byte[] content = System.Text.Encoding.UTF8.GetBytes("attachment in saved messages");
            Guid draftId;
            using (var source = new MemoryStream(content, writable: false))
                draftId = await vault.StageFileAttachmentAsync(saved.GroupId, "note.png", source, default, saved.ChatId, "caption");
            Assert.Single(vault.BuildWorkspaceSnapshot(false, false).Conversations
                .Single(c => c.Id == saved.ChatId).StagedFiles);

            string eventId = vault.AppendSavedAttachment(saved.ChatId, draftId, null, 50);
            var conversation = vault.BuildWorkspaceSnapshot(false, false).Conversations
                .Single(c => c.Id == saved.ChatId);
            Assert.Empty(conversation.StagedFiles);
            var message = Assert.Single(conversation.Messages, m => m.Id == eventId);
            Assert.Equal("note.png", message.Attachment?.Name);
            Assert.Equal("caption", message.Attachment?.Caption);
            Assert.Equal(MessageDeliveryState.Saved, message.Delivery);

            using var stored = vault.ReadMessageAttachment(saved.ChatId, eventId, saved.GroupId);
            byte[] plaintext = AttachmentManifest.Open(stored.Manifest, saved.GroupId, stored.Ciphertext);
            try { Assert.Equal(content, plaintext); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }

            Assert.True(vault.DeleteLocalMessage(saved.ChatId, eventId, 51));
            Assert.Empty(vault.BuildWorkspaceSnapshot(false, false).Conversations
                .Single(c => c.Id == saved.ChatId).Messages);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public void LegacyBookmarksMoveIntoTheSavedConversation()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-saved-legacy-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] accountId = RandomNumberGenerator.GetBytes(32);
        byte[] peerId = RandomNumberGenerator.GetBytes(32);
        byte[] sourceGroup = RandomNumberGenerator.GetBytes(32);
        string sourceChat = Convert.ToHexString(sourceGroup);
        string path = Path.Combine(directory.FullName, "vault.db");
        try
        {
            using (var old = EncryptedVault.OpenOrCreate(path, key))
            {
                SeedAccount(old, accountId);
                old.EnsureConversation(new StoredConversation(sourceChat, peerId, sourceGroup, false, false, false, 1));
                old.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        CREATE TABLE saved_messages(event_id TEXT PRIMARY KEY NOT NULL REFERENCES events(event_id) ON DELETE CASCADE,
                            saved_at INTEGER NOT NULL);
                        CREATE TRIGGER remove_unavailable_saved_message
                        AFTER UPDATE OF is_withdrawn,is_deleted_local,expires_at ON events
                        WHEN NEW.is_withdrawn<>0 OR NEW.is_deleted_local<>0 OR NEW.expires_at IS NOT NULL
                        BEGIN DELETE FROM saved_messages WHERE event_id=NEW.event_id; END;
                        INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                            body_text,delivery_state,created_at,is_unread)
                        VALUES('legacy-text',$chat,$peer,$device,1,'text','Old bookmark',5,1,0);
                        INSERT INTO saved_messages(event_id,saved_at) VALUES('legacy-text',20);
                        """;
                    cmd.Parameters.AddWithValue("$chat", sourceChat);
                    cmd.Parameters.AddWithValue("$peer", peerId);
                    cmd.Parameters.AddWithValue("$device", new byte[16]);
                    cmd.ExecuteNonQuery();
                });
                SeedCachedAttachment(old, sourceChat, sourceGroup, "legacy-file", peerId, "old.txt", "old cached bytes");
                old.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO saved_messages(event_id,saved_at) VALUES('legacy-file',21);
                        DROP TRIGGER apply_owner_conversation_preferences;
                        ALTER TABLE conversations DROP COLUMN conversation_kind;
                        PRAGMA user_version = 1;
                        """;
                    cmd.ExecuteNonQuery();
                });
            }

            using (var migrated = EncryptedVault.OpenExisting(path, key))
            {
                var saved = migrated.EnsureSavedConversation() ?? throw new InvalidOperationException();
                migrated.MigrateLegacySavedMessages();
                var messages = migrated.BuildWorkspaceSnapshot(false, false).Conversations
                    .Single(c => c.Id == saved.ChatId).Messages;
                Assert.Equal(2, messages.Count);
                Assert.Contains(messages, m => m.Body == "Old bookmark");
                Assert.Contains(messages, m => m.Attachment?.Name == "old.txt");
                migrated.MigrateLegacySavedMessages();
                Assert.Equal(2, migrated.BuildWorkspaceSnapshot(false, false).Conversations
                    .Single(c => c.Id == saved.ChatId).Messages.Count);
            }

            using var reopened = EncryptedVault.OpenExisting(path, key);
            int legacyObjects = reopened.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT COUNT(*) FROM sqlite_master
                    WHERE name IN ('saved_messages','remove_unavailable_saved_message');
                    """;
                return Convert.ToInt32(cmd.ExecuteScalar());
            });
            Assert.Equal(0, legacyObjects);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public void UncachedLegacyAttachmentBookmarkStaysUntilItCanBeCopiedOrIsGone()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-saved-uncached-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] accountId = RandomNumberGenerator.GetBytes(32);
        byte[] peerId = RandomNumberGenerator.GetBytes(32);
        byte[] sourceGroup = RandomNumberGenerator.GetBytes(32);
        string sourceChat = Convert.ToHexString(sourceGroup);
        string path = Path.Combine(directory.FullName, "vault.db");
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(path, key);
            SeedAccount(vault, accountId);
            vault.EnsureConversation(new StoredConversation(sourceChat, peerId, sourceGroup, false, false, false, 1));
            SeedCachedAttachment(vault, sourceChat, sourceGroup, "legacy-remote", peerId, "remote.txt", "uncached bytes");
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    DELETE FROM message_attachment_chunks WHERE event_id='legacy-remote';
                    CREATE TABLE saved_messages(event_id TEXT PRIMARY KEY NOT NULL,saved_at INTEGER NOT NULL);
                    INSERT INTO saved_messages(event_id,saved_at) VALUES('legacy-remote',30);
                    """;
                cmd.ExecuteNonQuery();
            });

            vault.MigrateLegacySavedMessages();
            var saved = vault.EnsureSavedConversation() ?? throw new InvalidOperationException();
            Assert.Empty(vault.BuildWorkspaceSnapshot(false, false).Conversations
                .Single(c => c.Id == saved.ChatId).Messages);
            Assert.Equal(1, CountLegacyRows(vault));

            vault.MigrateLegacySavedMessages();
            Assert.Empty(vault.BuildWorkspaceSnapshot(false, false).Conversations
                .Single(c => c.Id == saved.ChatId).Messages);
            Assert.Equal(1, CountLegacyRows(vault));

            Assert.True(vault.DeleteLocalConversation(sourceChat, 31));
            vault.MigrateLegacySavedMessages();
            Assert.Equal(0, vault.RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='saved_messages';";
                return Convert.ToInt32(cmd.ExecuteScalar());
            }));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public void SavedOperationsRejectDirectConversationsAndConversationDeletion()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-saved-boundaries-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] accountId = RandomNumberGenerator.GetBytes(32);
        byte[] peerId = RandomNumberGenerator.GetBytes(32);
        string path = Path.Combine(directory.FullName, "vault.db");
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(path, key);
            SeedAccount(vault, accountId);
            vault.EnsureConversation(new StoredConversation("direct", peerId, RandomNumberGenerator.GetBytes(32),
                false, false, false, 1));
            var saved = vault.EnsureSavedConversation() ?? throw new InvalidOperationException();
            string savedEvent = vault.AppendSavedText(saved.ChatId, "Private", null, 2);

            Assert.Throws<InvalidOperationException>(() => vault.AppendSavedText("direct", "Not saved", null, 3));
            Assert.False(vault.DeleteLocalConversation(saved.ChatId, 4));
            Assert.Throws<InvalidOperationException>(() => vault.SaveTextCopyToSaved(saved.ChatId, savedEvent, 5));
            Assert.Throws<InvalidOperationException>(() => vault.SaveCachedAttachmentCopyToSaved(saved.ChatId, savedEvent, 6));
            Assert.Throws<InvalidOperationException>(() => vault.EnsureConversation(
                new StoredConversation(saved.ChatId, accountId, saved.GroupId, true, false, false, 7)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    private static long CountLegacyRows(EncryptedVault vault) => vault.RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM saved_messages;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    });

    private static void SeedAccount(EncryptedVault vault, byte[] accountId, byte[]? deviceId = null)
    {
        byte[] device = deviceId ?? RandomNumberGenerator.GetBytes(16);
        byte[] zero = new byte[32];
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
            cmd.Parameters.AddWithValue("$account", accountId);
            cmd.Parameters.AddWithValue("$device", device);
            cmd.Parameters.AddWithValue("$zero", zero);
            cmd.ExecuteNonQuery();
        });
    }

    private static string SeedCachedAttachment(EncryptedVault vault, string chatId, byte[] group, string eventId,
        byte[] author, string name, string content)
    {
        byte[] plaintext = System.Text.Encoding.UTF8.GetBytes(content);
        Guid stagedId;
        try
        {
            var info = new AttachmentInfo(name, AttachmentKind.Text, plaintext.Length);
            stagedId = vault.StageForwardedAttachment(group, plaintext, info, default);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
        using var staged = vault.ReadStagedAttachmentForTransfer(group, stagedId);
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                    body_text,delivery_state,created_at,is_unread)
                VALUES($event,$chat,$author,$device,2,'attachment',$name,5,2,0);
                """;
            cmd.Parameters.AddWithValue("$event", eventId);
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$author", author);
            cmd.Parameters.AddWithValue("$device", new byte[16]);
            cmd.Parameters.AddWithValue("$name", name);
            cmd.ExecuteNonQuery();
            vault.PromoteStagedAttachmentInTx(conn, tx, eventId, chatId, group, stagedId, staged.Manifest, null);
        });
        return eventId;
    }
}
