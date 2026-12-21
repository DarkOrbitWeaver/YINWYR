using System.Security.Cryptography;
using Yinwyr.Core.Calls;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class DocumentTaskTests
{
    [Fact]
    public void PickerTasksRequireTheExactLiveTargetAndSurviveVaultReopening()
    {
        string directory = Directory.CreateTempSubdirectory("yinwyr-picker-").FullName;
        string path = Path.Combine(directory, "vault.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        string chat = new('A', 64);
        try
        {
            Guid exportId;
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO conversations(chat_id,peer_account_id,group_id_hex,last_activity)
                        VALUES($chat,zeroblob(32),$chat,0);
                        INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                            body_text,delivery_state,created_at)
                        VALUES('event-1',$chat,zeroblob(32),zeroblob(16),0,'attachment','',0,0);
                        INSERT INTO message_attachments(event_id,group_id,manifest,file_name,file_kind,byte_count)
                        VALUES('event-1',zeroblob(32),x'01','file.txt',0,1);
                        """;
                    cmd.Parameters.AddWithValue("$chat", chat);
                    cmd.ExecuteNonQuery();
                });
                Assert.Throws<ArgumentException>(() => vault.BeginDocumentTask(DocumentTaskKind.Attachment, "bad"));
                Assert.Throws<InvalidOperationException>(() => vault.BeginDocumentTask(DocumentTaskKind.Export, chat, "missing"));
                var first = vault.BeginDocumentTask(DocumentTaskKind.Attachment, chat);
                Assert.Null(vault.ReadDocumentTask(first.Id, DocumentTaskKind.Export));
                var export = vault.BeginDocumentTask(DocumentTaskKind.Export, chat, "event-1");
                exportId = export.Id;
                vault.EndDocumentTask(first.Id);
                Assert.Null(vault.ReadDocumentTask(first.Id, DocumentTaskKind.Attachment));
                Assert.Equal(export, vault.ReadDocumentTask(exportId, DocumentTaskKind.Export));
                Assert.True(vault.IsAttachmentExportable(chat, "event-1"));
                Assert.False(vault.IsAttachmentExportable(chat, "missing-event"));
            }
            using (var reopened = EncryptedVault.OpenExisting(path, key))
            {
                Assert.NotNull(reopened.ReadDocumentTask(exportId, DocumentTaskKind.Export));
                reopened.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE events SET is_withdrawn=1 WHERE event_id='event-1';";
                    cmd.ExecuteNonQuery();
                });
                Assert.Throws<InvalidOperationException>(() => reopened.ReadDocumentTask(exportId, DocumentTaskKind.Export));
                Assert.False(reopened.IsAttachmentExportable(chat, "event-1"));
                var sticker = reopened.BeginDocumentTask(DocumentTaskKind.Sticker);
                reopened.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE pending_document_task SET expires_at=0;";
                    cmd.ExecuteNonQuery();
                });
                Assert.Null(reopened.ReadDocumentTask(sticker.Id, DocumentTaskKind.Sticker));
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void CallMediaKeyContextCannotReopenAfterVaultRestart()
    {
        string directory = Directory.CreateTempSubdirectory("yinwyr-call-key-").FullName;
        string path = Path.Combine(directory, "vault.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] call = RandomNumberGenerator.GetBytes(32);
        byte[] group = RandomNumberGenerator.GetBytes(32);
        byte[] device = RandomNumberGenerator.GetBytes(16);
        const long now = 1_700_000_000;
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.ClaimCallMediaKeyContext(call, group, 1, CallTrackKind.Audio, device, now);
                Assert.Throws<CryptographicException>(() =>
                    vault.ClaimCallMediaKeyContext(call, group, 1, CallTrackKind.Audio, device, now + 1));
                vault.ClaimCallMediaKeyContext(call, group, 1, CallTrackKind.Video, device, now);
                vault.ClaimCallMediaKeyContext(call, group, 2, CallTrackKind.Audio, device, now);
                vault.ClaimCallMediaKeyContext(call, group, 1, CallTrackKind.Audio,
                    RandomNumberGenerator.GetBytes(16), now);
                vault.ClaimCallMediaKeyContext(RandomNumberGenerator.GetBytes(32), group, 1, CallTrackKind.Audio,
                    device, now);
            }
            using (var reopened = EncryptedVault.OpenExisting(path, key))
            {
                Assert.Throws<CryptographicException>(() =>
                    reopened.ClaimCallMediaKeyContext(call, group, 1, CallTrackKind.Audio, device, now + 60));
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Directory.Delete(directory, recursive: true);
        }
    }
}
