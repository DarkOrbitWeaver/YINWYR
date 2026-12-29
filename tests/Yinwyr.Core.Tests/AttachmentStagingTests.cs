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
    public async Task CachedImagePreviewRequiresTheMatchingLiveAttachmentAndVerifiedChunks()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-image-cache-");
        byte[] key = RandomNumberGenerator.GetBytes(32), group = RandomNumberGenerator.GetBytes(32);
        byte[] image = RandomNumberGenerator.GetBytes(120);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "test.vault"), key);
            byte[] peer = RandomNumberGenerator.GetBytes(32);
            vault.EnsureConversation(new StoredConversation("chat", peer, group, false, false, false, 1));
            Guid id = await vault.StageFileAttachmentAsync(group, "photo.png", new MemoryStream(image), default, "chat");
            using var staged = vault.ReadStagedAttachmentForTransfer(group, id);
            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                        body_text,delivery_state,created_at)
                    VALUES('image','chat',$peer,$device,1,'attachment','photo.png',0,1);
                    """;
                cmd.Parameters.AddWithValue("$peer", peer);
                cmd.Parameters.AddWithValue("$device", new byte[16]);
                cmd.ExecuteNonQuery();
                vault.PromoteStagedAttachmentInTx(conn, tx, "image", "chat", group, id, staged.Manifest, null);
            });
            byte[]? opened = vault.OpenCachedImageAttachment("chat", "image", group);
            try { Assert.Equal(image, opened); }
            finally { if (opened is not null) CryptographicOperations.ZeroMemory(opened); }
            Assert.Throws<InvalidOperationException>(() => vault.OpenCachedImageAttachment("chat", "image", new byte[32]));
            Assert.Throws<OperationCanceledException>(() =>
                vault.OpenCachedImageAttachment("chat", "image", group, new CancellationToken(true)));
            Execute(vault, "UPDATE message_attachment_chunks SET ciphertext=zeroblob(length(ciphertext)) WHERE event_id='image';");
            Assert.ThrowsAny<CryptographicException>(() => vault.OpenCachedImageAttachment("chat", "image", group));
            Execute(vault, "DELETE FROM message_attachment_chunks WHERE event_id='image';");
            Assert.Null(vault.OpenCachedImageAttachment("chat", "image", group));
            Execute(vault, "UPDATE events SET is_withdrawn=1 WHERE event_id='image';");
            Assert.Throws<InvalidOperationException>(() => vault.OpenCachedImageAttachment("chat", "image", group));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(image);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DownloadReportsChunkProgressBeforeAnyDecode()
    {
        const int total = 400_000;
        byte[] first = RandomNumberGenerator.GetBytes(AttachmentManifest.ChunkBytes + 16);
        byte[] second = RandomNumberGenerator.GetBytes(total - AttachmentManifest.ChunkBytes + 16);
        var descriptor = new AttachmentDescriptor(new byte[16], total,
            [SHA384.HashData(first), SHA384.HashData(second)],
            new AttachmentInfo("file.bin", AttachmentKind.File, total));
        var reports = new List<AttachmentProgress>();
        IReadOnlyList<byte[]> chunks = await AttachmentTransfer.DownloadAsync(new ChunkTransport(first, second), descriptor,
            default, new SyncProgress(reports.Add));

        Assert.Equal(2, chunks.Count);
        Assert.Equal(3, reports.Count);
        Assert.All(reports, report => Assert.Equal(AttachmentPhase.Downloading, report.Phase));
        Assert.Equal((0, total), (reports[0].CompletedBytes, reports[0].TotalBytes));
        Assert.Equal((AttachmentManifest.ChunkBytes, total), (reports[1].CompletedBytes, reports[1].TotalBytes));
        Assert.Equal((total, total), (reports[2].CompletedBytes, reports[2].TotalBytes));
    }

    [Fact]
    public async Task PastedTextRemainsDistinctFromFilesAfterReopen()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-paste-stage-");
        string path = Path.Combine(directory.FullName, "test.vault");
        byte[] key = RandomNumberGenerator.GetBytes(32), group = RandomNumberGenerator.GetBytes(32);
        string text = "A pasted paragraph 🙂";
        try
        {
            Guid first, file, second;
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.EnsureConversation(new StoredConversation("chat", RandomNumberGenerator.GetBytes(32), group, false, false, false, 1));
                first = vault.StagePastedTextAttachment(group, "chat", text, default);
                file = await vault.StageFileAttachmentAsync(group, "Pasted text.txt", new MemoryStream([1, 2, 3]), default, "chat");
                second = vault.StagePastedTextAttachment(group, "chat", "Another paste", default);
                Assert.Throws<ArgumentException>(() => vault.StagePastedTextAttachment(group, "chat", "", default));
                Assert.Throws<InvalidOperationException>(() => vault.StagePastedTextAttachment(RandomNumberGenerator.GetBytes(32), "chat", text, default));
            }
            using var reopened = EncryptedVault.OpenExisting(path, key);
            var drafts = reopened.ReadAttachmentDrafts("chat", group);
            Assert.Equal(new[] { first, file, second }, drafts.Select(d => d.Id));
            Assert.Equal(new[] { true, false, true }, drafts.Select(d => d.IsPastedText));
            Assert.All(drafts, d => Assert.True(d.IsRegularFile));
            using var staged = reopened.ReadStagedAttachmentForTransfer(group, first);
            byte[] bytes = AttachmentManifest.Open(staged.Manifest, group, staged.Ciphertext);
            try { Assert.Equal(text, System.Text.Encoding.UTF8.GetString(bytes)); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(recursive: true); }
    }

    [Fact]
    public void ReopenRemovesInterruptedForwardsWithoutRemovingDrafts()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-forward-reopen-");
        string path = Path.Combine(directory.FullName, "test.vault");
        byte[] key = RandomNumberGenerator.GetBytes(32), group = RandomNumberGenerator.GetBytes(32);
        try
        {
            Guid forward, draft;
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.EnsureConversation(new StoredConversation("chat", RandomNumberGenerator.GetBytes(32), group, false, false, false, 1));
                draft = vault.StageTextAttachment(group, new string('x', 9000), chatId: "chat");
                forward = vault.StageForwardedAttachment(group, [1, 2, 3], new AttachmentInfo("forward.bin", AttachmentKind.File, 3), default);
                using var staged = vault.ReadStagedAttachmentForTransfer(group, forward);
            }
            using var reopened = EncryptedVault.OpenExisting(path, key);
            Assert.Equal(draft, Assert.Single(reopened.ReadAttachmentDrafts("chat", group)).Id);
            Assert.Throws<InvalidOperationException>(() => reopened.ReadStagedAttachmentForTransfer(group, forward));
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }

    [Fact]
    public void TextPreviewIsBoundedAndRejectsInvalidUtf8()
    {
        byte[] prefix = Enumerable.Repeat((byte)'a', 4095).ToArray();
        byte[] bytes = [.. prefix, .. System.Text.Encoding.UTF8.GetBytes("🙂end")];
        string text = AttachmentTextPreview.DecodePage(bytes, 0, out int nextOffset);
        Assert.Equal(prefix.Length, text.Length);
        Assert.Equal(prefix.Length, nextOffset);
        Assert.Equal("🙂end", AttachmentTextPreview.DecodePage(bytes, nextOffset, out nextOffset));
        Assert.Equal(bytes.Length, nextOffset);
        Assert.Throws<InvalidDataException>(() => AttachmentTextPreview.DecodePage([0xff], 0, out _));
    }

    [Fact]
    public async Task ConversationAttachmentDraftIsAtomicScopedAndRestored()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-draft-");
        string path = Path.Combine(directory.FullName, "test.vault");
        byte[] key = RandomNumberGenerator.GetBytes(32), group = RandomNumberGenerator.GetBytes(32);
        byte[] wrongGroup = RandomNumberGenerator.GetBytes(32);
        string text = new('x', 9000);
        try
        {
            Guid id;
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.EnsureConversation(new StoredConversation("chat", RandomNumberGenerator.GetBytes(32), group,
                    false, false, false, 1));
                vault.SaveDraft("chat", text, 1);
                id = vault.StageTextAttachment(group, text, chatId: "chat");
                Execute(vault, """
                    CREATE TEMP TRIGGER interrupt_draft BEFORE INSERT ON staged_attachment_chunks
                    BEGIN SELECT RAISE(ABORT, 'interrupted'); END;
                    """);
                Assert.Throws<SqliteException>(() => vault.StageTextAttachment(group, text + "y", chatId: "chat"));
                Assert.Equal(id, Assert.Single(vault.ReadAttachmentDrafts("chat", group)).Id);
                Assert.False(vault.DiscardAttachmentDraft("chat", wrongGroup, id));
                Assert.False(vault.DiscardAttachmentDraft("other", group, id));
                Assert.Throws<InvalidOperationException>(() => vault.StageTextAttachment(wrongGroup, text, chatId: "chat"));
                Execute(vault, """
                    CREATE TABLE single_draft_attachment(
                        chat_id TEXT PRIMARY KEY REFERENCES conversations(chat_id) ON DELETE CASCADE,
                        attachment_id BLOB NOT NULL UNIQUE REFERENCES staged_attachments(id) ON DELETE CASCADE
                    );
                    INSERT INTO single_draft_attachment SELECT chat_id,attachment_id FROM draft_attachments;
                    DROP TABLE draft_attachments;
                    ALTER TABLE single_draft_attachment RENAME TO draft_attachments;
                    PRAGMA user_version = 1;
                    """);
            }
            using var reopened = EncryptedVault.OpenExisting(path, key);
            var snapshot = Assert.Single(reopened.BuildWorkspaceSnapshot(false, false).Conversations);
            Assert.Equal(text, snapshot.Draft);
            var migrated = Assert.Single(snapshot.StagedFiles);
            Assert.Equal(id, migrated.Id);
            Assert.True(migrated.IsTextDraft);
            await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.StageFileAttachmentAsync(group, "file.txt",
                new MemoryStream([1, 2, 3]), default, "chat"));
            Assert.True(reopened.DiscardAttachmentDraft("chat", group, id));
            var ids = new List<Guid>();
            for (int i = 0; i < AttachmentDraft.MaxFiles; i++)
                ids.Add(await reopened.StageFileAttachmentAsync(group, $"file-{i}.txt",
                    new MemoryStream([1, 2, 3]), default, "chat"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => reopened.StageFileAttachmentAsync(group, "overflow.txt",
                new MemoryStream([4]), default, "chat"));
            Assert.Throws<InvalidOperationException>(() => reopened.StageTextAttachment(group, text, chatId: "chat"));
            Assert.Equal(ids, reopened.ReadAttachmentDrafts("chat", group).Select(d => d.Id));
            Assert.True(reopened.DiscardAttachmentDraft("chat", group, ids[1]));
            reopened.Dispose();
            using var final = EncryptedVault.OpenExisting(path, key);
            var restored = Assert.Single(final.BuildWorkspaceSnapshot(false, false).Conversations);
            Assert.Equal(text, restored.Draft);
            Assert.Equal(ids.Where((_, index) => index != 1), restored.StagedFiles.Select(d => d.Id));
            Assert.Equal(ids.Count - 1, Count(final, "SELECT COUNT(*) FROM staged_attachment_chunks;"));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(recursive: true);
        }
    }


    [Fact]
    public async Task FileStagingPreservesMetadataAndMigratesExistingTextChunks()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-file-stage-");
        string path = Path.Combine(directory.FullName, "test.vault");
        byte[] key = RandomNumberGenerator.GetBytes(32), group = RandomNumberGenerator.GetBytes(32);
        byte[] file = RandomNumberGenerator.GetBytes(4096);
        string draft = new string('x', 9000);
        try
        {
            Guid textId;
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                textId = vault.StageTextAttachment(group, draft);
                Execute(vault, """
                    CREATE TABLE old_stage(id BLOB PRIMARY KEY,group_id BLOB NOT NULL,
                        byte_count INTEGER NOT NULL CHECK(byte_count BETWEEN 8193 AND 8388608));
                    CREATE TABLE old_chunks(attachment_id BLOB NOT NULL REFERENCES old_stage(id) ON DELETE CASCADE,
                        chunk_index INTEGER NOT NULL,key BLOB NOT NULL,nonce BLOB NOT NULL,digest BLOB NOT NULL,
                        ciphertext BLOB NOT NULL,PRIMARY KEY(attachment_id,chunk_index));
                    INSERT INTO old_stage SELECT id,group_id,byte_count FROM staged_attachments;
                    INSERT INTO old_chunks SELECT * FROM staged_attachment_chunks;
                    DROP TABLE staged_attachment_chunks;
                    DROP TABLE staged_attachments;
                    ALTER TABLE old_stage RENAME TO staged_attachments;
                    ALTER TABLE old_chunks RENAME TO staged_attachment_chunks;
                    PRAGMA user_version = 1;
                    """);
            }
            using var reopened = EncryptedVault.OpenExisting(path, key);
            byte[] text = reopened.ReadStagedAttachment(group, textId);
            try { Assert.Equal(draft, System.Text.Encoding.UTF8.GetString(text)); }
            finally { CryptographicOperations.ZeroMemory(text); }
            using var source = new MemoryStream(file, writable: false);
            Guid id = await reopened.StageFileAttachmentAsync(group, "photo.png", source, default);
            using var staged = reopened.ReadStagedAttachmentForTransfer(group, id);
            var descriptor = AttachmentManifest.Describe(staged.Manifest, group);
            Assert.Equal(new AttachmentInfo("photo.png", AttachmentKind.Image, file.Length), descriptor.Info);
            byte[] opened = AttachmentManifest.Open(staged.Manifest, group, staged.Ciphertext);
            try { Assert.Equal(file, opened); }
            finally { CryptographicOperations.ZeroMemory(opened); }
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                reopened.StageFileAttachmentAsync(group, "photo.png", new MemoryStream(file), default, caption: new string('é', 300)));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                reopened.StageFileAttachmentAsync(group, "empty.txt", new MemoryStream(), default));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(file);
            directory.Delete(recursive: true);
        }
    }

    // Phones allow names that a PC doesn't, and an emoji can hold an invisible joiner.
    [Fact]
    public async Task FilesNamedOnAPhoneCanBeSent()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-names-");
        byte[] key = RandomNumberGenerator.GetBytes(32), group = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "test.vault"), key);
            async Task<AttachmentInfo> Stage(string name, string? caption = null)
            {
                Guid id = await vault.StageFileAttachmentAsync(group, name, new MemoryStream([1]), default, caption: caption);
                using var staged = vault.ReadStagedAttachmentForTransfer(group, id);
                return AttachmentManifest.Describe(staged.Manifest, group).Info;
            }

            Assert.Equal("Lunch 12_30_.jpg", (await Stage("Lunch 12:30?.jpg")).Name);
            Assert.Equal("photo.png", (await Stage("../photo.png")).Name);
            Assert.Equal("invoicegpj.exe", (await Stage("invoice\u202Egpj.exe")).Name);
            string longName = (await Stage(new string('ص', 200) + ".pdf")).Name;
            Assert.StartsWith("صصص", longName);
            Assert.EndsWith("ص.pdf", longName);
            Assert.Equal("👨\u200D👩\u200D👧 at the lake", (await Stage("photo.png", "👨\u200D👩\u200D👧\r\nat the\u202E lake")).Caption);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(recursive: true);
        }
    }

    // B-P3-11: the legacy staged_attachments rebuild ran with foreign keys
    // on, so dropping the old parent table cascade-deleted draft_attachments
    // links. The rebuild now runs with foreign keys off (verified before
    // commit); the draft link must survive reopening an old-format vault.
    [Fact]
    public void LegacyStagedRebuildKeepsDraftLinks()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-legacy-links-");
        string path = Path.Combine(directory.FullName, "test.vault");
        byte[] key = RandomNumberGenerator.GetBytes(32), group = RandomNumberGenerator.GetBytes(32);
        string text = new('x', 9000);
        try
        {
            Guid id;
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.EnsureConversation(new StoredConversation("chat", RandomNumberGenerator.GetBytes(32), group,
                    false, false, false, 1));
                vault.SaveDraft("chat", text, 1);
                id = vault.StageTextAttachment(group, text, chatId: "chat");
                Assert.Equal(id, Assert.Single(vault.ReadAttachmentDrafts("chat", group)).Id);
                Execute(vault, """
                    CREATE TABLE saved_draft_links(chat_id TEXT NOT NULL, attachment_id BLOB NOT NULL);
                    INSERT INTO saved_draft_links SELECT chat_id,attachment_id FROM draft_attachments;
                    DROP TABLE draft_attachments;
                    CREATE TABLE old_stage(id BLOB PRIMARY KEY,group_id BLOB NOT NULL,
                        byte_count INTEGER NOT NULL CHECK(byte_count BETWEEN 8193 AND 8388608));
                    CREATE TABLE old_chunks(attachment_id BLOB NOT NULL REFERENCES old_stage(id) ON DELETE CASCADE,
                        chunk_index INTEGER NOT NULL,key BLOB NOT NULL,nonce BLOB NOT NULL,digest BLOB NOT NULL,
                        ciphertext BLOB NOT NULL,PRIMARY KEY(attachment_id,chunk_index));
                    INSERT INTO old_stage SELECT id,group_id,byte_count FROM staged_attachments;
                    INSERT INTO old_chunks SELECT * FROM staged_attachment_chunks;
                    DROP TABLE staged_attachment_chunks;
                    DROP TABLE staged_attachments;
                    ALTER TABLE old_stage RENAME TO staged_attachments;
                    ALTER TABLE old_chunks RENAME TO staged_attachment_chunks;
                    CREATE TABLE draft_attachments (
                        chat_id TEXT NOT NULL REFERENCES conversations(chat_id) ON DELETE CASCADE,
                        attachment_id BLOB NOT NULL UNIQUE REFERENCES staged_attachments(id) ON DELETE CASCADE,
                        PRIMARY KEY(chat_id,attachment_id)
                    );
                    INSERT INTO draft_attachments SELECT chat_id,attachment_id FROM saved_draft_links;
                    DROP TABLE saved_draft_links;
                    PRAGMA user_version = 1;
                    """);
            }
            using var reopened = EncryptedVault.OpenExisting(path, key);
            Assert.Equal(id, Assert.Single(reopened.ReadAttachmentDrafts("chat", group)).Id);
            var snapshot = Assert.Single(reopened.BuildWorkspaceSnapshot(false, false).Conversations);
            Assert.Equal(id, Assert.Single(snapshot.StagedFiles).Id);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(recursive: true);
        }
    }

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

    [Fact]
    public async Task CaptionPersistsAcrossReopenAndReachesReceivedRows()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-caption-stage-");
        string path = Path.Combine(directory.FullName, "test.vault");
        byte[] key = RandomNumberGenerator.GetBytes(32), group = RandomNumberGenerator.GetBytes(32);
        byte[] image = RandomNumberGenerator.GetBytes(120);
        byte[] peer = RandomNumberGenerator.GetBytes(32);
        try
        {
            Guid id, pasted;
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.EnsureConversation(new StoredConversation("chat", peer, group, false, false, false, 1));
                id = await vault.StageFileAttachmentAsync(group, "photo.png", new MemoryStream(image), default, "chat", "  Lake at dawn  ");
                pasted = vault.StagePastedTextAttachment(group, "chat", "A paste", default);
                Assert.Equal("Lake at dawn", Assert.Single(vault.ReadAttachmentDrafts("chat", group), d => d.Id == id).Info.Caption);
                Assert.Throws<InvalidOperationException>(() => vault.SetAttachmentDraftCaption("chat", group, pasted, "nope"));
                Assert.Throws<InvalidDataException>(() => vault.SetAttachmentDraftCaption("chat", group, id, new string('x', 513)));
                Assert.False(vault.SetAttachmentDraftCaption("chat", group, Guid.NewGuid(), "nope"));
            }
            using var reopened = EncryptedVault.OpenExisting(path, key);
            Assert.Equal("Lake at dawn", Assert.Single(reopened.ReadAttachmentDrafts("chat", group), d => d.Id == id).Info.Caption);
            Assert.True(reopened.SetAttachmentDraftCaption("chat", group, id, "Edited caption"));
            Assert.True(reopened.SetAttachmentDraftCaption("chat", group, id, null));
            Assert.Null(Assert.Single(reopened.ReadAttachmentDrafts("chat", group), d => d.Id == id).Info.Caption);
            Assert.True(reopened.SetAttachmentDraftCaption("chat", group, id, "Edited caption"));
            using (var staged = reopened.ReadStagedAttachmentForTransfer(group, id))
            {
                Assert.Equal("Edited caption", AttachmentManifest.Describe(staged.Manifest, group).Info.Caption);
                reopened.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO events(event_id,chat_id,author_account_id,author_device_id,logical_seq,event_type,
                            body_text,delivery_state,created_at)
                        VALUES('captioned','chat',$peer,$device,1,'attachment','photo.png',0,1);
                        """;
                    cmd.Parameters.AddWithValue("$peer", peer);
                    cmd.Parameters.AddWithValue("$device", new byte[16]);
                    cmd.ExecuteNonQuery();
                    reopened.PromoteStagedAttachmentInTx(conn, tx, "captioned", "chat", group, id, staged.Manifest, null);
                });
            }
            Assert.Equal("Edited caption", reopened.ReadMessageAttachmentInfo("chat", "captioned", group).Caption);
            Assert.Equal("Edited caption", reopened.ReadSharedAttachmentInfo("chat", "captioned")?.Caption);
            Guid forward = reopened.StageForwardedAttachment(group, [1, 2, 3],
                new AttachmentInfo("copy.png", AttachmentKind.Image, 3, "Forwarded caption"), default);
            using var forwarded = reopened.ReadStagedAttachmentForTransfer(group, forward);
            Assert.Equal("Forwarded caption", AttachmentManifest.Describe(forwarded.Manifest, group).Info.Caption);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(image);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task PendingAttachmentQueueSurvivesReopenShowsStateAndCleansUpCanceledDrafts()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-pending-attachment-");
        string path = Path.Combine(directory.FullName, "test.vault");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] peer = RandomNumberGenerator.GetBytes(32);
        byte[] group = RandomNumberGenerator.GetBytes(32);
        byte[] image = RandomNumberGenerator.GetBytes(4096);
        string chatId = Convert.ToHexString(group);
        try
        {
            Guid attachmentId;
            string eventId;
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                Execute(vault, """
                    INSERT INTO account_meta(id,account_id,handle,display_name,own_device_id,is_approving_device,
                        service_p256_priv,service_p256_pub,mls_sig_priv,mls_sig_pub,archive_writer_priv,archive_writer_pub,
                        wrapped_admin_priv,head_digest,hw_recovery_gen,hw_sequence,hw_deletion_floor,hw_witness_ts,
                        is_retired,is_frozen)
                    VALUES(1,zeroblob(32),'self','Self',zeroblob(16),1,zeroblob(32),zeroblob(65),zeroblob(64),
                        zeroblob(64),zeroblob(64),zeroblob(64),NULL,zeroblob(32),0,0,0,0,0,0);
                    """);
                vault.EnsureConversation(new StoredConversation(chatId, peer, group, false, false, false, 1));
                vault.UpsertContact(new StoredContact(peer, RandomNumberGenerator.GetBytes(32), "peer", "Peer",
                    FriendTrustState.Verified, null, null, "FP-PEER", null, 1));
                attachmentId = await vault.StageFileAttachmentAsync(group, "photo.png", new MemoryStream(image),
                    default, chatId, "Weekend");
                var queued = vault.QueuePendingAttachmentSend(peer, chatId, group, attachmentId, 100);
                eventId = queued.EventId;
                Assert.Equal(MessageDeliveryState.Queued, queued.State);
                Assert.Equal(32, eventId.Length);
                Assert.Empty(vault.ReadAttachmentDrafts(chatId, group));
                Assert.True(vault.HasPendingOutbound(chatId));
                var pending = Assert.Single(vault.LoadPendingAttachmentSends(chatId: chatId));
                Assert.Equal(attachmentId, pending.AttachmentId);
                Assert.Equal(eventId, pending.EventId);
                var entry = Assert.Single(vault.BuildWorkspaceSnapshot(false, false).Conversations.Single().Messages);
                Assert.True(entry.IsPendingSend);
                Assert.Equal(MessageDeliveryState.Queued, entry.Delivery);
                Assert.Equal("photo.png", entry.Attachment?.Name);
                Assert.Equal("Weekend", entry.Attachment?.Caption);
                byte[]? cached = vault.OpenCachedImageAttachment(chatId, eventId, group);
                try { Assert.Equal(image, cached); }
                finally { if (cached is not null) CryptographicOperations.ZeroMemory(cached); }
                var repeated = vault.QueuePendingAttachmentSend(peer, chatId, group, attachmentId, 101);
                Assert.Equal(eventId, repeated.EventId);
                Assert.Equal(MessageDeliveryState.Queued, repeated.State);
                Assert.Single(vault.LoadPendingAttachmentSends(chatId: chatId));
            }
            using (var reopened = EncryptedVault.OpenExisting(path, key))
            {
                Assert.Single(reopened.LoadPendingAttachmentSends(chatId: chatId));
                Assert.True(reopened.UpdatePendingAttachmentSendState(chatId, eventId,
                    MessageDeliveryState.Failed, "Compare safety codes before sending."));
                var failed = Assert.Single(reopened.BuildWorkspaceSnapshot(false, false).Conversations.Single().Messages);
                Assert.Equal(MessageDeliveryState.Failed, failed.Delivery);
                Assert.Equal("Compare safety codes before sending.", failed.DeliveryNote);
                Assert.Empty(reopened.LoadPendingAttachmentSends(chatId: chatId, includeFailed: false));
                Assert.False(reopened.HasPendingOutbound(chatId));
                Assert.True(reopened.RetryPendingTextSend(chatId, eventId));
                Assert.Single(reopened.LoadPendingAttachmentSends(chatId: chatId, includeFailed: false));
                Assert.True(reopened.HasPendingOutbound(chatId));
                Assert.True(reopened.CancelPendingTextSend(chatId, eventId));
                Assert.Empty(reopened.LoadPendingAttachmentSends(chatId: chatId));
                Assert.Throws<InvalidOperationException>(() =>
                    reopened.ReadStagedAttachmentForTransfer(group, attachmentId));

                Execute(reopened, "UPDATE contacts SET trust_state=2;");
                Guid blockedId = await reopened.StageFileAttachmentAsync(group, "blocked.png",
                    new MemoryStream(image), default, chatId);
                var changed = Assert.Throws<InvalidOperationException>(() =>
                    reopened.QueuePendingAttachmentSend(peer, chatId, group, blockedId, 102));
                Assert.Contains("compare the safety codes", changed.Message);
                Execute(reopened, "UPDATE contacts SET trust_state=0;");
                Guid pasted = reopened.StagePastedTextAttachment(group, chatId, "Pasted offline", default);
                var invalid = Assert.Throws<InvalidOperationException>(() =>
                    reopened.QueuePendingAttachmentSend(peer, chatId, group, pasted, 103));
                Assert.Contains("cannot wait for a connection", invalid.Message);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(image);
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

    private sealed class SyncProgress(Action<AttachmentProgress> report) : IProgress<AttachmentProgress>
    {
        public void Report(AttachmentProgress value) => report(value);
    }

    private sealed class ChunkTransport(params byte[][] chunks) : IEncryptedAttachmentTransport
    {
        public Task<byte[]> ReadAttachmentChunkAsync(byte[] id, int index, CancellationToken ct) =>
            Task.FromResult(chunks[index]);
        public Task ReserveAttachmentAsync(byte[] id, int size, IReadOnlyList<byte[]> digests, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task PutAttachmentChunkAsync(byte[] id, int index, byte[] ciphertext, CancellationToken ct) =>
            throw new NotSupportedException();
        public Task CompleteAttachmentAsync(byte[] id, CancellationToken ct) => throw new NotSupportedException();
        public Task CancelAttachmentAsync(byte[] id, CancellationToken ct) => throw new NotSupportedException();
    }
}
