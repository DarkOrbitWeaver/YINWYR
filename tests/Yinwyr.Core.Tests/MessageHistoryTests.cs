using System.Security.Cryptography;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class MessageHistoryTests
{
    [Fact]
    public void HistoryWindowsAndSearchCoverOlderMessagesWithoutLoadingTheWholeChat()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-history-");
        byte[] key = RandomNumberGenerator.GetBytes(32), peer = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            vault.EnsureConversation(new StoredConversation("chat", peer, new byte[32], false, false, false, 1));
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    WITH RECURSIVE numbers(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM numbers WHERE n<1050)
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at,is_unread)
                    SELECT printf('m%04d',n),'chat',$peer,$device,n,'text',
                        CASE WHEN n=1 THEN 'Éarlier 🌙' WHEN n%2=0 THEN 'Needle' ELSE 'Other' END,0,100,
                        CASE WHEN n<=2 THEN 1 ELSE 0 END FROM numbers;
                    """;
                cmd.Parameters.AddWithValue("$peer", peer);
                cmd.Parameters.AddWithValue("$device", new byte[16]);
                cmd.ExecuteNonQuery();
            });
            var chat = vault.BuildWorkspaceSnapshot(false, true).Conversations.Single();
            Assert.Equal(150, chat.Messages.Count);
            Assert.Equal("m0901", chat.Messages[0].Id);
            Assert.True(chat.HasOlderMessages);
            Assert.False(chat.HasNewerMessages);
            Assert.Equal(2, chat.UnreadCount);
            var summary = vault.BuildWorkspaceSnapshot(false, true, summariesOnly: true).Conversations.Single();
            Assert.Equal("m1050", Assert.Single(summary.Messages).Id);
            Assert.Equal(2, summary.UnreadCount);
            var active = vault.BuildWorkspaceSnapshot(false, true, summariesOnly: true, activeChatId: "chat").Conversations.Single();
            Assert.Equal(150, active.Messages.Count);
            var older = vault.ReadConversationWindow("chat", chat.Messages[0].Cursor, before: true)!;
            Assert.Equal("m0751", older.Messages[0].Id);
            Assert.Equal("m0900", older.Messages[^1].Id);
            Assert.True(older.HasOlder && older.HasNewer);
            var newer = vault.ReadConversationWindow("chat", older.Messages[^1].Cursor, before: false)!;
            Assert.Equal("m0901", newer.Messages[0].Id);
            Assert.False(newer.HasNewer);
            var around = vault.ReadConversationWindow("chat", older.Messages[^1].Cursor, before: true, inclusive: true, limit: 76)!;
            Assert.Equal(76, around.Messages.Count);
            Assert.Equal("m0825", around.Messages[0].Id);
            Assert.Equal("m0900", around.Messages[^1].Id);
            var range = vault.ReadConversationRange("chat", older.Messages[0].Cursor!, newer.Messages[^1].Cursor!)!;
            Assert.Equal(300, range.Messages.Count);
            Assert.Equal("m0751", range.Messages[0].Id);
            Assert.Equal("m1050", range.Messages[^1].Id);
            Assert.True(range.HasOlder);
            Assert.False(range.HasNewer);
            var partial = vault.ReadConversationRange("chat", older.Messages[0].Cursor!, older.Messages[4].Cursor!)!;
            Assert.Equal(5, partial.Messages.Count);
            Assert.True(partial.HasOlder && partial.HasNewer);
            Assert.Empty(vault.ReadConversationRange("chat", newer.Messages[^1].Cursor!, older.Messages[0].Cursor!)!.Messages);
            Assert.Null(vault.ReadConversationRange("missing", older.Messages[0].Cursor!, newer.Messages[^1].Cursor!));
            Assert.Equal("m0001", vault.ReadFirstUnreadMessage("chat")?.EventId);
            Assert.Equal(1, vault.MarkVisibleMessagesRead("chat", ["m0002", "missing"]));
            Assert.Equal(1, vault.MarkVisibleMessagesRead("chat", ["m0002"]));
            Assert.Equal("m0001", vault.ReadFirstUnreadMessage("chat")?.EventId);
            Assert.Equal(1, vault.MarkConversationRead("chat"));
            Assert.Null(vault.ReadFirstUnreadMessage("chat"));
            Assert.Equal("m0001", Assert.Single(vault.SearchConversation("chat", "ÉARLIER").Matches).EventId);
            var matches = vault.SearchConversation("chat", "needle");
            Assert.Equal(500, matches.Matches.Count);
            Assert.True(matches.Truncated);
            Assert.Throws<OperationCanceledException>(() => vault.SearchConversation("chat", "needle", new CancellationToken(true)));

            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO message_attachments(event_id,group_id,manifest,file_name,file_kind,byte_count)
                    VALUES('m0001',zeroblob(32),X'01','notes.txt',5,42);
                    """;
                cmd.ExecuteNonQuery();
            });
            var shared = Assert.Single(vault.ReadSharedAttachments("chat", SharedAttachmentFilter.Files, 0, 51));
            Assert.Equal("m0001", shared.EventId);
            Assert.Equal(shared.Info, vault.ReadSharedAttachmentInfo("chat", shared.EventId));
            Assert.Null(vault.ReadSharedAttachmentInfo("another-chat", shared.EventId));
            Assert.Empty(vault.ReadSharedAttachments("chat", SharedAttachmentFilter.Media, 0, 51));
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE events SET is_deleted_local=1 WHERE event_id='m0001';";
                cmd.ExecuteNonQuery();
            });
            Assert.Empty(vault.ReadSharedAttachments("chat", SharedAttachmentFilter.All, 0, 51));
            Assert.Null(vault.ReadSharedAttachmentInfo("chat", shared.EventId));

            var details = vault.ReadMessageDetails("chat", "m0002", 199)!;
            Assert.Equal(100, details.CreatedAt);
            Assert.True(details.CanSave);
            Assert.Null(vault.ReadMessageDetails("other-chat", "m0002", 199));
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE events SET edited_at=150,expires_at=200 WHERE event_id='m0002';";
                cmd.ExecuteNonQuery();
            });
            details = vault.ReadMessageDetails("chat", "m0002", 199)!;
            Assert.Equal(150, details.EditedAt);
            Assert.False(details.CanSave);
            Assert.Null(vault.ReadMessageDetails("chat", "m0002", 200));
            Assert.Null(vault.ReadMessageDetails("chat", "m0001", 199));
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }
    [Fact]
    public void PinFailureCountSurvivesReopen()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-pin-failures-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            string path = Path.Combine(directory.FullName, "vault.db");
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.SetPinLock("482915");
                Assert.Equal(1, vault.AddPinFailure());
                Assert.Equal(2, vault.AddPinFailure());
            }
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                Assert.Equal(3, vault.AddPinFailure());
                vault.ResetPinFailures();
                Assert.Equal(1, vault.AddPinFailure());
            }
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }

    [Fact]
    public void PrivacyPreferencesDefaultNormalAndPinPolicyHold()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-privacy-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            string path = Path.Combine(directory.FullName, "vault.db");
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                Assert.Equal(new PrivacyPreferences(AppLockMode.Normal, false, ProtectScreenContent: true),
                    vault.ReadPrivacyPreferences());
                vault.SetScreenProtection(false);
                Assert.Throws<ArgumentException>(() => vault.SetPinLock("12345"));
                Assert.Throws<ArgumentException>(() => vault.SetPinLock("123456"));
                Assert.Throws<ArgumentException>(() => vault.SetPinLock("777777"));
                vault.SetPinLock("482915");
                Assert.Equal(new PrivacyPreferences(AppLockMode.Pin, true), vault.ReadPrivacyPreferences());
                Assert.True(vault.VerifyPin("482915"));
                Assert.False(vault.VerifyPin("482916"));
                Assert.False(vault.VerifyPin(null));

                byte[] pinBytes = System.Text.Encoding.UTF8.GetBytes("482915");
                byte[]? storedHash = null, storedSalt = null;
                int iterations = 0;
                vault.RunRead(conn =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = "SELECT pin_hash, pin_salt, pin_iterations FROM local_privacy WHERE id=1;";
                    using var row = cmd.ExecuteReader();
                    Assert.True(row.Read());
                    storedHash = row.GetFieldValue<byte[]>(0);
                    storedSalt = row.GetFieldValue<byte[]>(1);
                    iterations = row.GetInt32(2);
                    return 0;
                });
                Assert.Equal(32, storedHash!.Length);
                Assert.Equal(16, storedSalt!.Length);
                Assert.True(iterations >= 100_000);
                Assert.False(storedHash.AsSpan().SequenceEqual(pinBytes));
                Assert.False(storedSalt.AsSpan().SequenceEqual(pinBytes));

                vault.SetLockMode(AppLockMode.RequireUnlockKey);
                Assert.Equal(new PrivacyPreferences(AppLockMode.RequireUnlockKey, false), vault.ReadPrivacyPreferences());
                Assert.False(vault.VerifyPin("482915"));
            }
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                Assert.Equal(new PrivacyPreferences(AppLockMode.RequireUnlockKey, false), vault.ReadPrivacyPreferences());
                vault.SetScreenProtection(true);
                Assert.Equal(new PrivacyPreferences(AppLockMode.RequireUnlockKey, false, true), vault.ReadPrivacyPreferences());
                vault.SetDownloadVerification(true);
                vault.SetCleanMediaMetadata(false);
            }
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                Assert.Equal(new PrivacyPreferences(AppLockMode.RequireUnlockKey, false, true, true, false), vault.ReadPrivacyPreferences());
                Assert.False(vault.ReadPrivacyPreferences().CleanMediaMetadata);
                vault.SetDownloadVerification(false);
                vault.SetCleanMediaMetadata(true);
                Assert.Equal(new PrivacyPreferences(AppLockMode.RequireUnlockKey, false, true, false, true), vault.ReadPrivacyPreferences());
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }
    [Fact]
    public void NotificationPreferencesDefaultOffAndRoundTripLocally()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-notify-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            string path = Path.Combine(directory.FullName, "vault.db");
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                Assert.Equal(new NotificationPreferences(false, true, false), vault.ReadNotificationPreferences());
                vault.SaveNotificationPreferences(new NotificationPreferences(false, false, true));
                Assert.Equal(new NotificationPreferences(false, false, true), vault.ReadNotificationPreferences());
                vault.SaveNotificationPreferences(new NotificationPreferences(true, false, false));
            }
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
                Assert.Equal(new NotificationPreferences(true, false, false), vault.ReadNotificationPreferences());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public void IncomingPreviewIsTheLatestMessageFromTheOtherPerson()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-preview-");
        byte[] key = RandomNumberGenerator.GetBytes(32), peer = RandomNumberGenerator.GetBytes(32);
        byte[] group = RandomNumberGenerator.GetBytes(32);
        string chat = Convert.ToHexString(group);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            vault.EnsureConversation(new StoredConversation(chat, peer, group, false, false, false, 1));
            void Run(string sql) => vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                cmd.Parameters.AddWithValue("$chat", chat);
                cmd.Parameters.AddWithValue("$peer", peer);
                cmd.Parameters.AddWithValue("$own", new byte[32]);
                cmd.ExecuteNonQuery();
            });
            Run("""
                INSERT INTO account_meta(id,account_id,handle,display_name,own_device_id,is_approving_device,
                    service_p256_priv,service_p256_pub,mls_sig_priv,mls_sig_pub,archive_writer_priv,archive_writer_pub,
                    wrapped_admin_priv,head_digest,hw_recovery_gen,hw_sequence,hw_deletion_floor,hw_witness_ts,
                    is_retired,is_frozen)
                VALUES(1,$own,'me','Me',X'',1,X'',X'',X'',X'',X'',X'',NULL,X'',1,1,0,0,0,0);
                INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                    body_text,delivery_state,created_at) VALUES('in',$chat,$peer,X'',1,'text','hello',5,1),
                    ('out',$chat,$own,X'',2,'text','hi',0,2);
                WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i<20)
                INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                    body_text,delivery_state,created_at) SELECT 'receipt'||i,$chat,$own,X'',i,'receipt','',0,3 FROM n;
                """);
            Assert.Equal("hello", vault.ReadLatestIncomingPreview(chat));

            Run("""
                INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                    body_text,delivery_state,created_at) VALUES('file',$chat,$peer,X'',1,'attachment','notes.txt',5,4);
                INSERT INTO message_attachments(event_id,group_id,manifest,file_name,file_kind,byte_count)
                    VALUES('file',zeroblob(32),X'01','notes.txt',5,42);
                """);
            Assert.Equal("notes.txt", vault.ReadLatestIncomingPreview(chat));
            Run("UPDATE message_attachments SET caption='The notes' WHERE event_id='file';");
            Assert.Equal("The notes", vault.ReadLatestIncomingPreview(chat));
            Run("UPDATE events SET is_deleted_local=1 WHERE event_id='file';");
            Assert.Equal("hello", vault.ReadLatestIncomingPreview(chat));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }
}
