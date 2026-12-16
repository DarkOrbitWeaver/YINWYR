using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class AttachmentStagingTests
{
    [Fact]
    public void TextStagingSurvivesReopenAndRejectsInterruptedOrSubstitutedChunks()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-attachment-");
        string path = Path.Combine(directory.FullName, "test.vault");
        byte[] vaultKey = RandomNumberGenerator.GetBytes(32);
        byte[] group = RandomNumberGenerator.GetBytes(32);
        byte[] wrongGroup = RandomNumberGenerator.GetBytes(32);
        string draft = new string('a', EncryptedVault.AttachmentChunkBytes - 1) + "🙂 ن";
        try
        {
            Guid id;
            using (var vault = EncryptedVault.OpenOrCreate(path, vaultKey))
            {
                Execute(vault, """
                    CREATE TEMP TRIGGER interrupt_attachment BEFORE INSERT ON staged_attachment_chunks
                    WHEN NEW.chunk_index = 1 BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
                    """);
                Assert.Throws<SqliteException>(() => vault.StageTextAttachment(group, draft));
                Assert.Equal(0, Count(vault, "SELECT COUNT(*) FROM staged_attachments;"));
                Assert.Equal(0, Count(vault, "SELECT COUNT(*) FROM staged_attachment_chunks;"));
                Execute(vault, "DROP TRIGGER interrupt_attachment;");
                id = vault.StageTextAttachment(group, draft);
                Assert.Equal(2, Count(vault, "SELECT COUNT(*) FROM staged_attachment_chunks;"));
            }

            using var reopened = EncryptedVault.OpenExisting(path, vaultKey);
            byte[] recovered = reopened.ReadStagedAttachment(group, id);
            try { Assert.Equal(draft, System.Text.Encoding.UTF8.GetString(recovered)); }
            finally { CryptographicOperations.ZeroMemory(recovered); }
            Assert.Throws<InvalidOperationException>(() => reopened.ReadStagedAttachment(wrongGroup, id));
            Assert.False(reopened.DiscardStagedAttachment(wrongGroup, id));

            var largeDraft = new string('z', EncryptedVault.MaxAttachmentBytes);
            Guid large = reopened.StageTextAttachment(group, largeDraft);
            Assert.Throws<InvalidOperationException>(() => reopened.StageTextAttachment(group, largeDraft));
            Assert.True(reopened.DiscardStagedAttachment(group, large));

            // Even with both the ciphertext and its digest intact, another chat cannot open these chunks.
            reopened.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE staged_attachments SET group_id = $group WHERE id = $id;";
                cmd.Parameters.AddWithValue("$group", wrongGroup);
                cmd.Parameters.AddWithValue("$id", id.ToByteArray());
                Assert.Equal(1, cmd.ExecuteNonQuery());
            });
            Assert.ThrowsAny<CryptographicException>(() => reopened.ReadStagedAttachment(wrongGroup, id));
            Assert.True(reopened.DiscardStagedAttachment(wrongGroup, id));
            Assert.Equal(0, Count(reopened, "SELECT COUNT(*) FROM staged_attachment_chunks;"));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vaultKey);
            directory.Delete(recursive: true);
        }
    }

    private static void Execute(EncryptedVault vault, string sql) => vault.RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    });

    private static long Count(EncryptedVault vault, string sql) => vault.RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return (long)cmd.ExecuteScalar()!;
    });
}
