using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class MessageTextTests
{
    [Theory]
    [InlineData("hello", "hello")]
    [InlineData("  hello  ", "hello")]
    [InlineData("\n\nhello\n", "hello")]
    [InlineData("111\n333", "111\n333")]
    [InlineData("111\n\n333", "111\n\n333")]
    [InlineData("111\n\n\n\n\n333", "111\n\n333")]
    [InlineData("111\r\n\r\n\r\n333\r\n", "111\n\n333")]
    [InlineData("   \n\n  \r\n", "")]
    [InlineData(null, "")]
    public void NormalizeKeepsParagraphsAndDropsEdgeWhitespace(string? input, string expected) =>
        Assert.Equal(expected, MessageText.Normalize(input));

    [Fact]
    public void TypingKeepsTrailingSpacesAndDropsBlankLeadingLines()
    {
        Assert.Equal("first line", MessageText.WhileTyping("\n\nfirst line"));
        Assert.Equal("", MessageText.WhileTyping("\n"));
        Assert.Equal("word ", MessageText.WhileTyping("word "));
        Assert.Equal("a\n\nb", MessageText.WhileTyping("a\n\n\n\nb"));
        Assert.Equal("a\nb", MessageText.WhileTyping("a\r\nb"));
    }

    [Fact]
    public void DraftsSavedTextAndEditsStoreTheNormalForm()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-message-text-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            SeedAccount(vault);
            var saved = vault.EnsureSavedConversation() ?? throw new InvalidOperationException();
            vault.SaveDraftRevision(saved.ChatId, "  111\n\n\n\n\n333  ", 10);
            Assert.Equal("111\n\n333", Draft(vault, saved.ChatId));

            long revision = vault.SaveDraftRevision(saved.ChatId, "111\n\n333", 11);
            string eventId = vault.AppendSavedText(saved.ChatId, "  111\n\n\n\n\n333  ", null, 12, revision);
            var message = vault.BuildWorkspaceSnapshot(false, false).Conversations.Single(c => c.Id == saved.ChatId)
                .Messages.Single(m => m.Id == eventId);
            Assert.Equal("111\n\n333", message.Body);
            Assert.Throws<ArgumentException>(() => vault.AppendSavedText(saved.ChatId, " \n\n \t", null, 13));

            var messageRevision = message.Revision ?? throw new InvalidOperationException();
            Assert.True(vault.EditSavedMessage(saved.ChatId, eventId, "  1\n\n\n\n2  ", messageRevision, 14));
            var edited = vault.BuildWorkspaceSnapshot(false, false).Conversations.Single(c => c.Id == saved.ChatId)
                .Messages.Single(m => m.Id == eventId);
            Assert.Equal("1\n\n2", edited.Body);
            Assert.Equal("", Draft(vault, saved.ChatId));

            // Drafts saved by older builds before the rule still clear when the text is sent.
            SetLegacyDraft(vault, saved.ChatId, "  legacy note  \n\n\n", 50);
            var legacy = vault.BuildWorkspaceSnapshot(false, false).Conversations.Single(c => c.Id == saved.ChatId);
            Assert.Equal("legacy note", legacy.Draft);
            vault.AppendSavedText(saved.ChatId, "legacy note", null, 15, legacy.DraftRevision);
            Assert.Equal("", Draft(vault, saved.ChatId));

            // An edit draft saved before the rule clears when the edit is applied.
            var latest = vault.BuildWorkspaceSnapshot(false, false).Conversations.Single(c => c.Id == saved.ChatId)
                .Messages.Single(m => m.Id == eventId);
            var latestRevision = latest.Revision ?? throw new InvalidOperationException();
            SetLegacyEditDraft(vault, saved.ChatId, eventId, "  legacy edit \n\n\n", latestRevision);
            Assert.Equal("  legacy edit \n\n\n", vault.BuildWorkspaceSnapshot(false, false).Conversations
                .Single(c => c.Id == saved.ChatId).Messages.Single(m => m.Id == eventId).EditDraft);
            Assert.True(vault.EditSavedMessage(saved.ChatId, eventId, "legacy edit", latestRevision, 20));
            Assert.Null(vault.BuildWorkspaceSnapshot(false, false).Conversations
                .Single(c => c.Id == saved.ChatId).Messages.Single(m => m.Id == eventId).EditDraft);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    private static string Draft(EncryptedVault vault, string chatId) =>
        vault.BuildWorkspaceSnapshot(false, false).Conversations.Single(c => c.Id == chatId).Draft;

    private static void SetLegacyDraft(EncryptedVault vault, string chatId, string text, long revision)
    {
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO drafts(chat_id,draft_text,updated_at,revision) VALUES($cid,$txt,1,$rev)
                ON CONFLICT(chat_id) DO UPDATE SET draft_text=excluded.draft_text,revision=excluded.revision;
                """;
            cmd.Parameters.AddWithValue("$cid", chatId);
            cmd.Parameters.AddWithValue("$txt", text);
            cmd.Parameters.AddWithValue("$rev", revision);
            cmd.ExecuteNonQuery();
        });
    }

    private static void SetLegacyEditDraft(EncryptedVault vault, string chatId, string eventId, string text, MessageRevision revision)
    {
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO message_edit_drafts(event_id,chat_id,body_text,revision_order,revision_id)
                VALUES($id,$chat,$body,$order,$rev)
                ON CONFLICT(event_id) DO UPDATE SET body_text=excluded.body_text,
                  revision_order=excluded.revision_order,revision_id=excluded.revision_id;
                """;
            cmd.Parameters.AddWithValue("$id", eventId);
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$body", text);
            cmd.Parameters.AddWithValue("$order", revision.Order);
            cmd.Parameters.AddWithValue("$rev", revision.MutationId);
            cmd.ExecuteNonQuery();
        });
    }

    private static void SeedAccount(EncryptedVault vault)
    {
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
            cmd.Parameters.AddWithValue("$account", RandomNumberGenerator.GetBytes(32));
            cmd.Parameters.AddWithValue("$device", RandomNumberGenerator.GetBytes(16));
            cmd.Parameters.AddWithValue("$zero", zero);
            cmd.ExecuteNonQuery();
        });
    }
}
