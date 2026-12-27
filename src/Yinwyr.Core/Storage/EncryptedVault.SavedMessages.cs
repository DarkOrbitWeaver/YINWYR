using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Storage;

public sealed class AttachmentNotDownloadedException()
    : InvalidOperationException("Download this attachment before saving it to Saved messages.");

public sealed partial class EncryptedVault
{
    private static readonly byte[] SavedConversationDomain = System.Text.Encoding.UTF8.GetBytes("YINWYR-SAVED-MESSAGES-V1\0");
    private static readonly UTF8Encoding SavedMessageUtf8 = new(false, true);

    private sealed record SavedConversationOwner(byte[] AccountId, byte[] DeviceId);

    private sealed record LegacySavedRow(
        string EventId,
        long SavedAt,
        string? ChatId,
        string? EventType,
        string? Body,
        bool Unavailable,
        ConversationKind SourceKind);

    // Stable self-chat id derived from the account so linked devices resolve the same conversation.
    public StoredConversation? EnsureSavedConversation()
    {
        return RunWriteTransaction((conn, tx) => EnsureSavedConversationInTx(conn, tx));
    }

    private static StoredConversation? EnsureSavedConversationInTx(SqliteConnection conn, SqliteTransaction tx)
    {
        byte[] accountId;
        using (var account = conn.CreateCommand())
        {
            account.Transaction = tx;
            account.CommandText = """
                SELECT account_id FROM account_meta
                WHERE id=1 AND is_retired=0 AND is_frozen=0;
                """;
            using var row = account.ExecuteReader();
            if (!row.Read()) return null;
            accountId = (byte[])row[0];
        }

        string chatId = DeriveSavedConversationId(accountId);
        byte[] groupId = Convert.FromHexString(chatId);
        long lastActivity = 0;
        using (var existing = conn.CreateCommand())
        {
            existing.Transaction = tx;
            existing.CommandText = "SELECT peer_account_id,group_id_hex,conversation_kind,last_activity FROM conversations WHERE chat_id=$chat;";
            existing.Parameters.AddWithValue("$chat", chatId);
            using var row = existing.ExecuteReader();
            if (row.Read())
            {
                byte[] peer = (byte[])row[0];
                string group = row.GetString(1);
                int kind = row.GetInt32(2);
                if (kind != (int)ConversationKind.SavedMessages || !peer.AsSpan().SequenceEqual(accountId) ||
                    !string.Equals(group, chatId, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("Saved Messages identity conflicts with an existing conversation.");
                lastActivity = row.GetInt64(3);
            }
        }

        using (var save = conn.CreateCommand())
        {
            save.Transaction = tx;
            save.CommandText = """
                INSERT INTO conversations(chat_id,peer_account_id,group_id_hex,is_pinned,is_muted,is_archived,last_activity,conversation_kind)
                VALUES($chat,$account,$group,1,0,0,0,1)
                ON CONFLICT(chat_id) DO UPDATE SET is_pinned=1,is_archived=0,is_muted=0,is_hidden_local=0,conversation_kind=1;
                """;
            save.Parameters.AddWithValue("$chat", chatId);
            save.Parameters.AddWithValue("$account", accountId);
            save.Parameters.AddWithValue("$group", chatId);
            save.ExecuteNonQuery();
        }
        return new StoredConversation(chatId, accountId, groupId, true, false, false, lastActivity,
            ConversationKind.SavedMessages);
    }

    public bool IsSavedConversation(string chatId)
    {
        if (string.IsNullOrEmpty(chatId) || chatId.Length > 128) return false;
        return RunRead(conn => IsSavedConversationInTx(conn, null, chatId));
    }

    public string AppendSavedText(string chatId, string body, string? replyToId, long nowUnixSeconds,
        long draftRevision = 0)
    {
        body = MessageText.Normalize(body);
        if (string.IsNullOrWhiteSpace(body) || SavedMessageUtf8.GetByteCount(body) > AuthenticatedAppEvent.MaxBodyUtf8Bytes)
            throw new ArgumentException("Enter a message within the text limit.", nameof(body));
        string? reply = string.IsNullOrWhiteSpace(replyToId) ? null : replyToId;
        return RunWriteTransaction((conn, tx) =>
        {
            var owner = RequireSavedConversationInTx(conn, tx, chatId);
            if (reply is not null && !LocalMessageExistsInTx(conn, tx, chatId, reply))
                throw new InvalidOperationException("The reply target is no longer available.");
            string eventId = NewLocalEventId();
            long sequence = NextLocalSequenceInTx(conn, tx, chatId, nowUnixSeconds);
            bool hasSiblings = QueueOwnerSyncInTx(conn, tx, owner.DeviceId, eventId, ApplicationEventKind.TextMessage,
                body, reply, sequence, nowUnixSeconds);
            var delivery = hasSiblings ? MessageDeliveryState.Queued : MessageDeliveryState.Saved;
            var stored = new StoredChatEvent(eventId, chatId, owner.AccountId, owner.DeviceId, sequence,
                "text", body, reply, delivery, nowUnixSeconds, null, false, false);
            if (!InsertEventInternal(conn, tx, stored))
                throw new InvalidOperationException("The saved message could not be committed.");
            ClearMatchingDraftInTx(conn, tx, chatId, body, draftRevision);
            TouchConversationInternal(conn, tx, chatId, nowUnixSeconds);
            return eventId;
        });
    }

    public string AppendSavedAttachment(string chatId, Guid draftId, string? matchingDraft, long nowUnixSeconds,
        CancellationToken ct = default, long draftRevision = 0)
    {
        ct.ThrowIfCancellationRequested();
        var conversation = LoadConversation(chatId)
            ?? throw new InvalidOperationException("Saved Messages is unavailable.");
        if (conversation.Kind != ConversationKind.SavedMessages)
            throw new InvalidOperationException("This is not Saved Messages.");
        byte[] groupId = conversation.GroupId;
        using var staged = ReadStagedAttachmentForTransfer(groupId, draftId, ct);
        var info = AttachmentManifest.Describe(staged.Manifest, groupId).Info;
        string label = info.Kind == AttachmentKind.Text ? "Text file" : info.Name;
        ct.ThrowIfCancellationRequested();
        return RunWriteTransaction((conn, tx) =>
        {
            var owner = RequireSavedConversationInTx(conn, tx, chatId);
            using (var draft = conn.CreateCommand())
            {
                draft.Transaction = tx;
                draft.CommandText = "SELECT 1 FROM draft_attachments WHERE chat_id=$chat AND attachment_id=$id;";
                draft.Parameters.AddWithValue("$chat", chatId);
                draft.Parameters.AddWithValue("$id", draftId.ToByteArray());
                if (draft.ExecuteScalar() is null)
                    throw new InvalidOperationException("This attachment draft is no longer available.");
            }
            string eventId = NewLocalEventId();
            long sequence = NextLocalSequenceInTx(conn, tx, chatId, nowUnixSeconds);
            var delivery = QueueOwnerSyncInTx(conn, tx, owner.DeviceId, eventId,
                ApplicationEventKind.FileAttachment, "", null, sequence, nowUnixSeconds)
                ? MessageDeliveryState.Queued : MessageDeliveryState.Saved;
            var stored = new StoredChatEvent(eventId, chatId, owner.AccountId, owner.DeviceId, sequence,
                "attachment", label, null, delivery, nowUnixSeconds, null, false, false);
            if (!InsertEventInternal(conn, tx, stored))
                throw new InvalidOperationException("The saved attachment could not be committed.");
            PromoteStagedAttachmentInTx(conn, tx, eventId, chatId, groupId, draftId, staged.Manifest, matchingDraft, draftRevision);
            TouchConversationInternal(conn, tx, chatId, nowUnixSeconds);
            return eventId;
        });
    }

    public string SaveTextCopyToSaved(string sourceChatId, string sourceEventId, long nowUnixSeconds)
    {
        var saved = EnsureSavedConversation()
            ?? throw new InvalidOperationException("Saved Messages is unavailable.");
        return RunWriteTransaction((conn, tx) =>
        {
            using var read = conn.CreateCommand();
            read.Transaction = tx;
            read.CommandText = """
                SELECT e.body_text FROM events e JOIN conversations c ON c.chat_id=e.chat_id
                WHERE e.chat_id=$chat AND e.event_id=$event AND c.conversation_kind=0 AND c.is_hidden_local=0
                    AND e.event_type='text' AND e.is_deleted_local=0 AND e.is_withdrawn=0 AND e.expires_at IS NULL;
                """;
            read.Parameters.AddWithValue("$chat", sourceChatId);
            read.Parameters.AddWithValue("$event", sourceEventId);
            if (read.ExecuteScalar() is not string body)
                throw new InvalidOperationException("The source message changed or is no longer available.");
            var owner = RequireSavedConversationInTx(conn, tx, saved.ChatId);
            string eventId = NewLocalEventId();
            long sequence = NextLocalSequenceInTx(conn, tx, saved.ChatId, nowUnixSeconds);
            bool hasSiblings = QueueOwnerSyncInTx(conn, tx, owner.DeviceId, eventId,
                ApplicationEventKind.TextMessage, body, null, sequence, nowUnixSeconds);
            var delivery = hasSiblings ? MessageDeliveryState.Queued : MessageDeliveryState.Saved;
            var stored = new StoredChatEvent(eventId, saved.ChatId, owner.AccountId, owner.DeviceId, sequence,
                "text", body, null, delivery, nowUnixSeconds, null, false, false);
            if (!InsertEventInternal(conn, tx, stored))
                throw new InvalidOperationException("The saved message could not be committed.");
            TouchConversationInternal(conn, tx, saved.ChatId, nowUnixSeconds);
            return eventId;
        });
    }

    public string SaveCachedAttachmentCopyToSaved(string sourceChatId, string sourceEventId, long nowUnixSeconds,
        CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var saved = EnsureSavedConversation()
            ?? throw new InvalidOperationException("Saved Messages is unavailable.");
        var source = LoadConversation(sourceChatId)
            ?? throw new InvalidOperationException("The source conversation is no longer available.");
        if (source.Kind != ConversationKind.Direct)
            throw new InvalidOperationException("A saved message needs a direct conversation source.");
        using var stored = ReadMessageAttachment(sourceChatId, sourceEventId, source.GroupId, forForward: true);
        if (stored.Ciphertext.Count == 0)
            throw new AttachmentNotDownloadedException();
        byte[] digest = SHA384.HashData(stored.Manifest);
        var info = AttachmentManifest.Describe(stored.Manifest, source.GroupId).Info;
        byte[] plaintext = AttachmentManifest.Open(stored.Manifest, source.GroupId, stored.Ciphertext, ct);
        Guid stagedId;
        try
        {
            stagedId = StageForwardedAttachment(saved.GroupId, plaintext, info, ct);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
        try
        {
            using var staged = ReadStagedAttachmentForTransfer(saved.GroupId, stagedId, ct);
            string label = info.Kind == AttachmentKind.Text ? "Text file" : info.Name;
            ct.ThrowIfCancellationRequested();
            return RunWriteTransaction((conn, tx) =>
            {
                RequireForwardAttachmentInTx(conn, tx, sourceChatId, sourceEventId, digest);
                var owner = RequireSavedConversationInTx(conn, tx, saved.ChatId);
                string eventId = NewLocalEventId();
                long sequence = NextLocalSequenceInTx(conn, tx, saved.ChatId, nowUnixSeconds);
                var delivery = QueueOwnerSyncInTx(conn, tx, owner.DeviceId, eventId,
                    ApplicationEventKind.FileAttachment, "", null, sequence, nowUnixSeconds)
                    ? MessageDeliveryState.Queued : MessageDeliveryState.Saved;
                var copy = new StoredChatEvent(eventId, saved.ChatId, owner.AccountId, owner.DeviceId, sequence,
                    "attachment", label, null, delivery, nowUnixSeconds, null, false, false);
                if (!InsertEventInternal(conn, tx, copy))
                    throw new InvalidOperationException("The saved attachment could not be committed.");
                PromoteStagedAttachmentInTx(conn, tx, eventId, saved.ChatId, saved.GroupId, stagedId,
                    staged.Manifest, matchingDraft: null);
                TouchConversationInternal(conn, tx, saved.ChatId, nowUnixSeconds);
                return eventId;
            });
        }
        finally
        {
            DiscardStagedAttachment(saved.GroupId, stagedId);
        }
    }

    public bool EditSavedMessage(string chatId, string eventId, string body, MessageRevision expectedRevision,
        long nowUnixSeconds)
    {
        body = MessageText.Normalize(body);
        if (string.IsNullOrWhiteSpace(body) || SavedMessageUtf8.GetByteCount(body) > AuthenticatedAppEvent.MaxBodyUtf8Bytes)
            throw new ArgumentException("Enter a message within the text limit.", nameof(body));
        if (expectedRevision.Order >= 253402300799) throw new InvalidOperationException("This message can't be edited.");
        return RunWriteTransaction((conn, tx) =>
        {
            var owner = RequireSavedConversationInTx(conn, tx, chatId);
            var current = ReadEditRevisionInTx(conn, tx, chatId, eventId, owner.AccountId);
            if (current != expectedRevision) return false;
            long order = Math.Max(nowUnixSeconds, expectedRevision.Order + 1);
            string mutationId = NewLocalEventId();
            if (!ApplyMessageControlInTx(conn, tx, chatId, eventId, owner.AccountId,
                    ApplicationEventKind.EditMessage, body, order, mutationId, nowUnixSeconds, deferMissing: false))
                return false;
            QueueOwnerSyncInTx(conn, tx, owner.DeviceId, mutationId, ApplicationEventKind.EditMessage,
                body, eventId, order, nowUnixSeconds);
            ClearMatchingEditDraftInTx(conn, tx, chatId, eventId, body, expectedRevision);
            TouchConversationInternal(conn, tx, chatId, nowUnixSeconds);
            return true;
        });
    }

    public bool WithdrawSavedMessage(string chatId, string eventId, long nowUnixSeconds)
    {
        return RunWriteTransaction((conn, tx) =>
        {
            var owner = RequireSavedConversationInTx(conn, tx, chatId);
            string mutationId = NewLocalEventId();
            if (!ApplyMessageControlInTx(conn, tx, chatId, eventId, owner.AccountId,
                    ApplicationEventKind.WithdrawMessage, "", nowUnixSeconds, mutationId, nowUnixSeconds, false))
                return false;
            QueueOwnerSyncInTx(conn, tx, owner.DeviceId, mutationId, ApplicationEventKind.WithdrawMessage,
                "", eventId, nowUnixSeconds, nowUnixSeconds);
            TouchConversationInternal(conn, tx, chatId, nowUnixSeconds);
            return true;
        });
    }

    // Earlier builds kept bookmarks that pointed at messages in other chats. Move readable
    // entries into the Saved Messages conversation once; uncached attachment bookmarks stay
    // untouched so opening the vault never triggers a network fetch or loses the reference.
    public void MigrateLegacySavedMessages(CancellationToken ct = default)
    {
        var saved = EnsureSavedConversation();
        if (saved is null || !RunRead(HasLegacySavedMessagesTable)) return;
        IReadOnlyList<LegacySavedRow> rows = RunRead(ReadLegacySavedRows);
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            if (row.ChatId is null || row.EventType is null || row.Unavailable ||
                row.SourceKind == ConversationKind.SavedMessages)
            {
                DeleteLegacySavedBookmark(row.EventId);
                continue;
            }
            try
            {
                if (row.EventType == "text") MigrateLegacyText(row, saved, ct);
                else if (row.EventType == "attachment") MigrateLegacyAttachment(row, saved, ct);
                else DeleteLegacySavedBookmark(row.EventId);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or InvalidDataException or
                CryptographicException or InvalidOperationException or ArgumentException or SqliteException)
            {
                // Keep an unreadable or not-yet-downloaded legacy bookmark for a later attempt.
            }
        }
        RunWriteTransaction((conn, tx) =>
        {
            using var count = conn.CreateCommand();
            count.Transaction = tx;
            count.CommandText = "SELECT COUNT(*) FROM saved_messages;";
            if (Convert.ToInt64(count.ExecuteScalar()) != 0) return;
            using var drop = conn.CreateCommand();
            drop.Transaction = tx;
            drop.CommandText = """
                DROP TRIGGER IF EXISTS remove_unavailable_saved_message;
                DROP TABLE IF EXISTS saved_messages;
                """;
            drop.ExecuteNonQuery();
        });
    }

    private void MigrateLegacyText(LegacySavedRow row, StoredConversation saved, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        RunWriteTransaction((conn, tx) =>
        {
            using var bookmark = conn.CreateCommand();
            bookmark.Transaction = tx;
            bookmark.CommandText = "SELECT 1 FROM saved_messages WHERE event_id=$event;";
            bookmark.Parameters.AddWithValue("$event", row.EventId);
            if (bookmark.ExecuteScalar() is null) return;
            RequireLegacyTextSourceInTx(conn, tx, row);
            var owner = RequireSavedConversationInTx(conn, tx, saved.ChatId);
            string eventId = NewLocalEventId();
            long sequence = NextLocalSequenceInTx(conn, tx, saved.ChatId, row.SavedAt);
            var copy = new StoredChatEvent(eventId, saved.ChatId, owner.AccountId, owner.DeviceId, sequence,
                "text", row.Body!, null, MessageDeliveryState.Saved, row.SavedAt, null, false, false);
            if (!InsertEventInternal(conn, tx, copy))
                throw new InvalidOperationException("The legacy saved message could not be copied.");
            DeleteLegacySavedBookmarkInTx(conn, tx, row.EventId);
            TouchConversationInternal(conn, tx, saved.ChatId, row.SavedAt);
        });
    }

    private void MigrateLegacyAttachment(LegacySavedRow row, StoredConversation saved, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string sourceChatId = row.ChatId!;
        var source = LoadConversation(sourceChatId)
            ?? throw new InvalidOperationException("The legacy source chat is unavailable.");
        if (source.Kind != ConversationKind.Direct)
            throw new InvalidOperationException("The legacy source is not a direct chat.");
        using var stored = ReadMessageAttachment(sourceChatId, row.EventId, source.GroupId, forForward: true);
        if (stored.Ciphertext.Count == 0) throw new InvalidOperationException("The legacy attachment is not cached.");
        byte[] digest = SHA384.HashData(stored.Manifest);
        var info = AttachmentManifest.Describe(stored.Manifest, source.GroupId).Info;
        byte[] plaintext = AttachmentManifest.Open(stored.Manifest, source.GroupId, stored.Ciphertext, ct);
        Guid stagedId;
        try
        {
            stagedId = StageForwardedAttachment(saved.GroupId, plaintext, info, ct);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
        try
        {
            using var staged = ReadStagedAttachmentForTransfer(saved.GroupId, stagedId, ct);
            string label = info.Kind == AttachmentKind.Text ? "Text file" : info.Name;
            ct.ThrowIfCancellationRequested();
            RunWriteTransaction((conn, tx) =>
            {
                using var bookmark = conn.CreateCommand();
                bookmark.Transaction = tx;
                bookmark.CommandText = "SELECT 1 FROM saved_messages WHERE event_id=$event;";
                bookmark.Parameters.AddWithValue("$event", row.EventId);
                if (bookmark.ExecuteScalar() is null) return;
                RequireForwardAttachmentInTx(conn, tx, sourceChatId, row.EventId, digest);
                var owner = RequireSavedConversationInTx(conn, tx, saved.ChatId);
                string eventId = NewLocalEventId();
                long sequence = NextLocalSequenceInTx(conn, tx, saved.ChatId, row.SavedAt);
                var copy = new StoredChatEvent(eventId, saved.ChatId, owner.AccountId, owner.DeviceId, sequence,
                    "attachment", label, null, MessageDeliveryState.Saved, row.SavedAt, null, false, false);
                if (!InsertEventInternal(conn, tx, copy))
                    throw new InvalidOperationException("The legacy saved attachment could not be copied.");
                PromoteStagedAttachmentInTx(conn, tx, eventId, saved.ChatId, saved.GroupId, stagedId,
                    staged.Manifest, matchingDraft: null);
                DeleteLegacySavedBookmarkInTx(conn, tx, row.EventId);
                TouchConversationInternal(conn, tx, saved.ChatId, row.SavedAt);
            });
        }
        finally
        {
            DiscardStagedAttachment(saved.GroupId, stagedId);
        }
    }

    private static bool QueueOwnerSyncInTx(SqliteConnection conn, SqliteTransaction tx, byte[] ownDeviceId,
        string eventId, ApplicationEventKind kind, string bodyText, string? targetEventId,
        long logicalSequence, long createdAt, byte[]? payload = null)
    {
        var targets = new List<byte[]>();
        using (var q = conn.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = "SELECT device_id FROM devices WHERE pending_removal=0;";
            using var r = q.ExecuteReader();
            while (r.Read())
            {
                byte[] dev = (byte[])r[0];
                if (!dev.AsSpan().SequenceEqual(ownDeviceId)) targets.Add(dev);
            }
        }
        if (targets.Count == 0) return false;
        foreach (byte[] target in targets)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO owner_sync_outbox(event_id,target_device_id,kind,body_text,target_event_id,logical_sequence,created_at,binary_payload)
                VALUES($eid,$target,$kind,$body,$ref,$seq,$ts,$payload)
                ON CONFLICT(event_id,target_device_id) DO NOTHING;
                """;
            ins.Parameters.AddWithValue("$eid", eventId);
            ins.Parameters.AddWithValue("$target", target);
            ins.Parameters.AddWithValue("$kind", (int)kind);
            ins.Parameters.AddWithValue("$body", bodyText);
            ins.Parameters.AddWithValue("$ref", (object?)targetEventId ?? DBNull.Value);
            ins.Parameters.AddWithValue("$seq", logicalSequence);
            ins.Parameters.AddWithValue("$ts", createdAt);
            ins.Parameters.AddWithValue("$payload", (object?)payload ?? DBNull.Value);
            ins.ExecuteNonQuery();
        }
        return true;
    }

    internal static string DeriveSavedConversationId(ReadOnlySpan<byte> accountId)
    {
        byte[] input = new byte[SavedConversationDomain.Length + accountId.Length];
        SavedConversationDomain.CopyTo(input, 0);
        accountId.CopyTo(input.AsSpan(SavedConversationDomain.Length));
        return Convert.ToHexString(SHA256.HashData(input));
    }

    private static bool IsSavedConversationInTx(SqliteConnection conn, SqliteTransaction? tx, string chatId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM conversations WHERE chat_id=$chat AND conversation_kind=1 AND is_hidden_local=0;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        return cmd.ExecuteScalar() is not null;
    }

    private static SavedConversationOwner RequireSavedConversationInTx(SqliteConnection conn, SqliteTransaction tx, string chatId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT c.peer_account_id,c.group_id_hex,a.account_id,a.own_device_id
            FROM conversations c JOIN account_meta a ON a.id=1
            WHERE c.chat_id=$chat AND c.conversation_kind=1 AND c.is_hidden_local=0
                AND a.is_retired=0 AND a.is_frozen=0;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) throw new InvalidOperationException("Saved Messages is unavailable.");
        byte[] peer = (byte[])row[0];
        byte[] account = (byte[])row[2];
        if (!peer.AsSpan().SequenceEqual(account) || !string.Equals(row.GetString(1), chatId, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Saved Messages identity is inconsistent.");
        return new SavedConversationOwner(account, (byte[])row[3]);
    }

    private static bool LocalMessageExistsInTx(SqliteConnection conn, SqliteTransaction tx, string chatId, string eventId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM events WHERE chat_id=$chat AND event_id=$event AND is_deleted_local=0 AND is_withdrawn=0
                AND event_type IN ('text','attachment');
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$event", eventId);
        return cmd.ExecuteScalar() is not null;
    }

    private static long NextLocalSequenceInTx(SqliteConnection conn, SqliteTransaction tx, string chatId, long nowUnixSeconds)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE(MAX(logical_seq),0) FROM events WHERE chat_id=$chat;";
        cmd.Parameters.AddWithValue("$chat", chatId);
        long previous = Convert.ToInt64(cmd.ExecuteScalar());
        if (previous >= 253402300799) throw new InvalidOperationException("The saved message sequence is full.");
        return Math.Max(nowUnixSeconds, previous + 1);
    }

    private static string NewLocalEventId() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static bool HasLegacySavedMessagesTable(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='saved_messages';";
        return Convert.ToInt32(cmd.ExecuteScalar()) != 0;
    }

    private static IReadOnlyList<LegacySavedRow> ReadLegacySavedRows(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT s.event_id,s.saved_at,e.chat_id,e.event_type,e.body_text,e.is_withdrawn,e.is_deleted_local,
                e.expires_at,c.is_hidden_local,c.conversation_kind
            FROM saved_messages s
            LEFT JOIN events e ON e.event_id=s.event_id
            LEFT JOIN conversations c ON c.chat_id=e.chat_id
            ORDER BY s.saved_at ASC,s.event_id ASC;
            """;
        using var rows = cmd.ExecuteReader();
        var result = new List<LegacySavedRow>();
        while (rows.Read())
        {
            bool unavailable = rows.IsDBNull(2) || rows.IsDBNull(3) || rows.GetInt32(5) != 0 ||
                rows.GetInt32(6) != 0 || !rows.IsDBNull(7) || rows.IsDBNull(8) || rows.GetInt32(8) != 0;
            result.Add(new LegacySavedRow(
                rows.GetString(0), rows.GetInt64(1), rows.IsDBNull(2) ? null : rows.GetString(2),
                rows.IsDBNull(3) ? null : rows.GetString(3), rows.IsDBNull(4) ? null : rows.GetString(4),
                unavailable, rows.IsDBNull(9) ? ConversationKind.Direct : (ConversationKind)rows.GetInt32(9)));
        }
        return result;
    }

    private static void RequireLegacyTextSourceInTx(SqliteConnection conn, SqliteTransaction tx, LegacySavedRow row)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM events e JOIN conversations c ON c.chat_id=e.chat_id
            WHERE e.chat_id=$chat AND e.event_id=$event AND e.event_type='text' AND e.body_text=$body COLLATE BINARY
                AND e.is_deleted_local=0 AND e.is_withdrawn=0 AND e.expires_at IS NULL
                AND c.conversation_kind=0 AND c.is_hidden_local=0;
            """;
        cmd.Parameters.AddWithValue("$chat", row.ChatId!);
        cmd.Parameters.AddWithValue("$event", row.EventId);
        cmd.Parameters.AddWithValue("$body", row.Body ?? "");
        if (cmd.ExecuteScalar() is null)
            throw new InvalidOperationException("The legacy saved message changed or is no longer available.");
    }

    private void DeleteLegacySavedBookmark(string eventId)
    {
        RunWriteTransaction((conn, tx) => DeleteLegacySavedBookmarkInTx(conn, tx, eventId));
    }

    private static void DeleteLegacySavedBookmarkInTx(SqliteConnection conn, SqliteTransaction tx, string eventId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM saved_messages WHERE event_id=$event;";
        cmd.Parameters.AddWithValue("$event", eventId);
        cmd.ExecuteNonQuery();
    }
}
