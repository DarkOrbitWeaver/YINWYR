using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Mls;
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
        string draft = new string('a', AttachmentManifest.ChunkBytes - 1) + "🙂 ن";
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

            var largeDraft = new string('z', AttachmentManifest.MaxBytes);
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

    [Fact]
    public void MlsRecipientVerifiesAttachmentAndRetriesUseTheSameCiphertext()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-manifest-");
        string path = Path.Combine(directory.FullName, "test.vault");
        byte[] vaultKey = RandomNumberGenerator.GetBytes(32);
        byte[] group = RandomNumberGenerator.GetBytes(32);
        var (senderKey, senderPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (receiverKey, receiverPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        try
        {
            string draft = new string('a', AttachmentManifest.ChunkBytes) + new string('b', AttachmentManifest.ChunkBytes);
            Guid id;
            StagedAttachment staged;
            using (var vault = EncryptedVault.OpenOrCreate(path, vaultKey))
            {
                id = vault.StageTextAttachment(group, draft);
                staged = vault.ReadStagedAttachmentForTransfer(group, id);
            }
            using (staged)
            using (var reopened = EncryptedVault.OpenExisting(path, vaultKey))
            using (var retry = reopened.ReadStagedAttachmentForTransfer(group, id))
            {
                Assert.Equal(staged.Manifest, retry.Manifest);
                Assert.Equal(staged.Ciphertext[0], retry.Ciphertext[0]);
                Assert.Equal(staged.Ciphertext[1], retry.Ciphertext[1]);

                var suite = MlsCipherSuite.PqHybrid0x0020;
                using var sender = MlsGroupSession.CreateNewGroup(suite, group,
                    MlsCredential.Basic("sender"u8.ToArray()), senderKey, senderPub);
                using var package = MlsGroupSession.CreateKeyPackage(suite, MlsCredential.Basic("receiver"u8.ToArray()),
                    receiverKey, receiverPub, 0, ulong.MaxValue);
                using var add = sender.CreateCommit([new Proposal(ProposalType.Add, AddKeyPackage: package.KeyPackage)]);
                using var receiver = MlsGroupSession.JoinFromWelcome(add.WelcomeBytes!, package);
                var transfer = new AuthenticatedAppEvent("attachment", group, RandomNumberGenerator.GetBytes(32),
                    RandomNumberGenerator.GetBytes(16), 1, ApplicationEventKind.TextAttachment, "", null, 1, null,
                    retry.Manifest);
                byte[] payload = transfer.Encode();
                byte[] envelope;
                try { envelope = add.NextSession.SealBucketedApplicationMessage(payload); }
                finally { CryptographicOperations.ZeroMemory(payload); }
                byte[] received = receiver.OpenPrivateMessage(envelope).Content.ApplicationData!;
                AuthenticatedAppEvent decoded;
                try { decoded = AuthenticatedAppEvent.Decode(received); }
                finally { CryptographicOperations.ZeroMemory(received); }
                Assert.Equal(ApplicationEventKind.TextAttachment, decoded.Kind);
                byte[] manifest = decoded.BinaryPayload!;
                try
                {
                    byte[] verified = AttachmentManifest.Open(manifest, group, retry.Ciphertext);
                    try { Assert.Equal(draft, System.Text.Encoding.UTF8.GetString(verified)); }
                    finally { CryptographicOperations.ZeroMemory(verified); }
                    Assert.Throws<InvalidDataException>(() => AttachmentManifest.Open(manifest, group, [retry.Ciphertext[0]]));
                    Assert.Throws<InvalidDataException>(() =>
                        AttachmentManifest.Open(manifest.AsSpan(0, manifest.Length - 1), group, retry.Ciphertext));
                    Assert.ThrowsAny<CryptographicException>(() =>
                        AttachmentManifest.Open(manifest, group, [retry.Ciphertext[1], retry.Ciphertext[0]]));
                }
                finally { CryptographicOperations.ZeroMemory(manifest); }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(vaultKey);
            CryptographicOperations.ZeroMemory(senderKey);
            CryptographicOperations.ZeroMemory(receiverKey);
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
