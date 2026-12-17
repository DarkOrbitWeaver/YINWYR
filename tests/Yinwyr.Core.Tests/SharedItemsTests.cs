using System.Security.Cryptography;
using Xunit;
using Yinwyr.Core;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Tests;

public sealed class SharedItemsTests
{
    [Fact]
    public void LinksAndAttachmentsAreScopedPagedAndExcludeUnavailableMessages()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-shared-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] peer = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            vault.EnsureConversation(new StoredConversation("chat", peer, new byte[32], false, false, false, 1));
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at,is_unread,expires_at,is_deleted_local)
                    VALUES
                        ('links','chat',$peer,$device,4,'text','https://alpha.example.org https://beta.example.org',0,4,0,NULL,0),
                        ('unsafe','chat',$peer,$device,3,'text','https://localhost/private',0,3,0,NULL,0),
                        ('expired','chat',$peer,$device,2,'text','https://expired.example.org',0,2,0,1,0),
                        ('deleted','chat',$peer,$device,1,'text','https://deleted.example.org',0,1,0,NULL,1),
                        ('file','chat',$peer,$device,5,'attachment','',0,5,0,NULL,0);
                    INSERT INTO message_attachments(event_id,group_id,manifest,file_name,file_kind,byte_count)
                    VALUES('file',zeroblob(32),X'01','notes.txt',5,42);
                    """;
                cmd.Parameters.AddWithValue("$peer", peer);
                cmd.Parameters.AddWithValue("$device", new byte[16]);
                cmd.ExecuteNonQuery();
            });

            var all = vault.ReadSharedItems("chat", SharedAttachmentFilter.All, 0, 51);
            Assert.IsType<SharedAttachmentEntry>(all[0]);
            Assert.Equal(3, all.Count);
            var links = vault.ReadSharedItems("chat", SharedAttachmentFilter.Links, 0, 51);
            Assert.Equal(2, links.Count);
            Assert.Equal("https://alpha.example.org/", Assert.IsType<SharedLinkEntry>(links[0]).Link.AbsoluteUri);
            Assert.Equal(links[1], Assert.Single(vault.ReadSharedItems("chat", SharedAttachmentFilter.Links, 1, 1)));
            Assert.Empty(vault.ReadSharedItems("other", SharedAttachmentFilter.All, 0, 51));
            Assert.Single(vault.ReadSharedItems("chat", SharedAttachmentFilter.Files, 0, 51));
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                vault.ReadSharedItems("chat", SharedAttachmentFilter.Links, 0, 51, cancelled.Token));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }
}
