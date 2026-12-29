using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    internal const string ReplyTargetUnavailableMessage =
        "The message you're replying to is no longer available. Review your reply.";

    internal static bool ReplyTargetExistsInTx(SqliteConnection conn, SqliteTransaction? tx, string chatId, string replyToId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM events
            WHERE chat_id=$chat AND event_id=$event AND is_deleted_local=0 AND is_withdrawn=0
              AND event_type IN ('text','attachment');
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$event", replyToId);
        return cmd.ExecuteScalar() is not null;
    }

    internal bool IsReplyTargetAvailable(string chatId, string? replyToId) =>
        string.IsNullOrWhiteSpace(replyToId) ||
        RunRead(conn => ReplyTargetExistsInTx(conn, null, chatId, replyToId));

    internal static bool PendingSendExistsInTx(SqliteConnection conn, SqliteTransaction? tx, string chatId, string eventId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM pending_text_sends WHERE chat_id=$chat AND event_id=$event AND delivery_state<>$failed
            UNION ALL
            SELECT 1 FROM pending_attachment_sends WHERE chat_id=$chat AND event_id=$event AND delivery_state<>$failed;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$event", eventId);
        cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
        return cmd.ExecuteScalar() is not null;
    }

    // Order base for a reaction whose target is still a pending send: the pending
    // row's logical sequence, bumped past any reaction already deferred for it.
    internal long? TryReadPendingReactionOrder(string chatId, string targetEventId, byte[] authorAccountId) =>
        RunRead<long?>(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT MAX(seq) FROM (
                    SELECT logical_seq AS seq FROM pending_text_sends
                    WHERE chat_id=$chat AND event_id=$target AND delivery_state<>$failed
                    UNION ALL
                    SELECT logical_seq FROM pending_attachment_sends
                    WHERE chat_id=$chat AND event_id=$target AND delivery_state<>$failed
                );
                """;
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$target", targetEventId);
            cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
            if (cmd.ExecuteScalar() is not long pendingSeq) return null;
            cmd.CommandText = """
                SELECT control_order FROM pending_message_controls
                WHERE chat_id=$chat AND target_id=$target AND author_id=$author AND kind=$kind;
                """;
            cmd.Parameters.AddWithValue("$author", authorAccountId);
            cmd.Parameters.AddWithValue("$kind", (int)ApplicationEventKind.Reaction);
            return cmd.ExecuteScalar() is long deferred ? Math.Max(pendingSeq, deferred) : pendingSeq;
        });

    internal static void ClearMatchingDraftInTx(SqliteConnection conn, SqliteTransaction tx, string chatId,
        string bodyText, long draftRevision)
    {
        if (draftRevision <= 0) return;
        string stored;
        using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT draft_text,revision FROM drafts WHERE chat_id=$chat;";
            read.Parameters.AddWithValue("$chat", chatId);
            using var rows = read.ExecuteReader();
            if (!rows.Read() || rows.GetInt64(1) != draftRevision) return;
            stored = rows.IsDBNull(0) ? "" : rows.GetString(0);
        }
        // A draft kept from an older build can carry whitespace or newlines the message no longer has.
        if (!string.Equals(MessageText.Normalize(stored), MessageText.Normalize(bodyText), StringComparison.Ordinal)) return;
        using var draft = conn.CreateCommand();
        draft.Transaction = tx;
        draft.CommandText = "UPDATE drafts SET draft_text='' WHERE chat_id=$chat AND revision=$revision;";
        draft.Parameters.AddWithValue("$chat", chatId);
        draft.Parameters.AddWithValue("$revision", draftRevision);
        draft.ExecuteNonQuery();
    }

    // Saves a locally typed text message that could not be sealed yet. It becomes a real
    // event with the same ID once fresh directory proofs are available during an online sync.
    internal SendOutcome? QueuePendingTextSend(byte[] peerAccountId, string? chatId, string bodyText, string? replyToId,
        long nowUnixSeconds, long draftRevision = 0)
    {
        if (peerAccountId.Length != 32) return null;
        bodyText = MessageText.Normalize(bodyText);
        if (string.IsNullOrEmpty(bodyText) || System.Text.Encoding.UTF8.GetByteCount(bodyText) > AuthenticatedAppEvent.MaxBodyUtf8Bytes)
            return null;
        byte[] peer = peerAccountId.ToArray();
        return RunWriteTransaction((conn, tx) =>
        {
            using (var account = conn.CreateCommand())
            {
                account.Transaction = tx;
                account.CommandText = "SELECT is_retired,is_frozen FROM account_meta WHERE id=1;";
                using var rows = account.ExecuteReader();
                if (!rows.Read() || rows.GetInt32(0) != 0 || rows.GetInt32(1) != 0) return null;
            }
            string? resolvedChat = chatId;
            if (string.IsNullOrEmpty(resolvedChat))
            {
                using var find = conn.CreateCommand();
                find.Transaction = tx;
                find.CommandText = """
                    SELECT chat_id FROM conversations WHERE peer_account_id=$peer AND is_hidden_local=0
                    ORDER BY last_activity DESC LIMIT 1;
                    """;
                find.Parameters.AddWithValue("$peer", peer);
                resolvedChat = find.ExecuteScalar() as string;
            }
            if (string.IsNullOrEmpty(resolvedChat)) return null;

            using (var conv = conn.CreateCommand())
            {
                conv.Transaction = tx;
                conv.CommandText = "SELECT 1 FROM conversations WHERE chat_id=$chat AND peer_account_id=$peer AND is_hidden_local=0;";
                conv.Parameters.AddWithValue("$chat", resolvedChat);
                conv.Parameters.AddWithValue("$peer", peer);
                if (conv.ExecuteScalar() is null) return null;
            }
            using (var contact = conn.CreateCommand())
            {
                contact.Transaction = tx;
                contact.CommandText = "SELECT trust_state FROM contacts WHERE account_id=$peer;";
                contact.Parameters.AddWithValue("$peer", peer);
                object? trust = contact.ExecuteScalar();
                if (trust is null or DBNull || (FriendTrustState)Convert.ToInt32(trust) is not (FriendTrustState.Verified or FriendTrustState.Pinned)) return null;
            }
            if (replyToId is not null && !ReplyTargetExistsInTx(conn, tx, resolvedChat, replyToId))
                return new SendOutcome("", MessageDeliveryState.Failed, ReplyTargetUnavailableMessage);

            long nextSeq;
            using (var seq = conn.CreateCommand())
            {
                seq.Transaction = tx;
                seq.CommandText = """
                    SELECT MAX(seq) FROM (
                        SELECT logical_seq AS seq FROM events WHERE chat_id=$chat AND created_at=$now
                        UNION ALL
                        SELECT logical_seq FROM pending_text_sends WHERE chat_id=$chat AND created_at=$now
                    );
                    """;
                seq.Parameters.AddWithValue("$chat", resolvedChat);
                seq.Parameters.AddWithValue("$now", nowUnixSeconds);
                object? max = seq.ExecuteScalar();
                nextSeq = max is null or DBNull ? nowUnixSeconds : Math.Max(nowUnixSeconds, Convert.ToInt64(max) + 1);
            }

            string eventId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO pending_text_sends(event_id,chat_id,peer_account_id,body_text,reply_to_id,
                        created_at,logical_seq,delivery_state,reason)
                    VALUES($id,$chat,$peer,$body,$reply,$now,$seq,$state,NULL);
                    """;
                insert.Parameters.AddWithValue("$id", eventId);
                insert.Parameters.AddWithValue("$chat", resolvedChat);
                insert.Parameters.AddWithValue("$peer", peer);
                insert.Parameters.AddWithValue("$body", bodyText);
                insert.Parameters.AddWithValue("$reply", (object?)replyToId ?? DBNull.Value);
                insert.Parameters.AddWithValue("$now", nowUnixSeconds);
                insert.Parameters.AddWithValue("$seq", nextSeq);
                insert.Parameters.AddWithValue("$state", (int)MessageDeliveryState.Queued);
                insert.ExecuteNonQuery();
            }
            using (var touch = conn.CreateCommand())
            {
                touch.Transaction = tx;
                touch.CommandText = """
                    UPDATE conversations
                    SET last_activity = CASE WHEN last_activity < $now THEN $now ELSE last_activity END
                    WHERE chat_id = $chat;
                    """;
                touch.Parameters.AddWithValue("$now", nowUnixSeconds);
                touch.Parameters.AddWithValue("$chat", resolvedChat);
                touch.ExecuteNonQuery();
            }
            // Only the exact draft revision that was sent is cleared. A later draft
            // with identical text has a newer revision and stays in the composer.
            ClearMatchingDraftInTx(conn, tx, resolvedChat, bodyText, draftRevision);
            return new SendOutcome(eventId, MessageDeliveryState.Queued);
        });
    }

    internal SendOutcome QueuePendingAttachmentSend(byte[] peerAccountId, string chatId, byte[] groupId,
        Guid attachmentId, long nowUnixSeconds)
    {
        if (peerAccountId.Length != 32 || groupId.Length != 32)
            throw new ArgumentException("Invalid pending attachment target.");
        byte[] peer = peerAccountId.ToArray();
        byte[] group = groupId.ToArray();
        byte[] id = attachmentId.ToByteArray();
        return RunWriteTransaction((conn, tx) =>
        {
            using (var account = conn.CreateCommand())
            {
                account.Transaction = tx;
                account.CommandText = "SELECT is_retired,is_frozen FROM account_meta WHERE id=1;";
                using var rows = account.ExecuteReader();
                if (!rows.Read() || rows.GetInt32(0) != 0 || rows.GetInt32(1) != 0)
                    throw new InvalidOperationException("This device can no longer send messages.");
            }
            using (var conv = conn.CreateCommand())
            {
                conv.Transaction = tx;
                conv.CommandText = """
                    SELECT 1 FROM conversations
                    WHERE chat_id=$chat AND peer_account_id=$peer AND group_id_hex=hex($group) AND is_hidden_local=0;
                    """;
                conv.Parameters.AddWithValue("$chat", chatId);
                conv.Parameters.AddWithValue("$peer", peer);
                conv.Parameters.AddWithValue("$group", group);
                if (conv.ExecuteScalar() is null) throw new InvalidOperationException("The conversation changed.");
            }
            using (var contact = conn.CreateCommand())
            {
                contact.Transaction = tx;
                contact.CommandText = "SELECT trust_state FROM contacts WHERE account_id=$peer;";
                contact.Parameters.AddWithValue("$peer", peer);
                object? trust = contact.ExecuteScalar();
                FriendTrustState? state = trust is null or DBNull ? null : (FriendTrustState)Convert.ToInt32(trust);
                if (MessagingEngine.DescribeTrustRefusal(state) is { } refusal) throw new InvalidOperationException(refusal);
            }
            using (var existing = conn.CreateCommand())
            {
                existing.Transaction = tx;
                existing.CommandText = """
                    SELECT event_id,delivery_state,reason FROM pending_attachment_sends
                    WHERE attachment_id=$id AND chat_id=$chat AND peer_account_id=$peer;
                    """;
                existing.Parameters.AddWithValue("$id", id);
                existing.Parameters.AddWithValue("$chat", chatId);
                existing.Parameters.AddWithValue("$peer", peer);
                using var rows = existing.ExecuteReader();
                if (rows.Read())
                {
                    return new SendOutcome(rows.GetString(0), (MessageDeliveryState)Convert.ToInt32(rows.GetInt32(1)),
                        rows.IsDBNull(2) ? null : rows.GetString(2));
                }
            }
            using (var draft = conn.CreateCommand())
            {
                draft.Transaction = tx;
                draft.CommandText = """
                    SELECT a.file_name,a.file_kind,a.is_pasted_text
                    FROM draft_attachments d JOIN staged_attachments a ON a.id=d.attachment_id
                    WHERE d.chat_id=$chat AND d.attachment_id=$id AND a.group_id=$group;
                    """;
                draft.Parameters.AddWithValue("$chat", chatId);
                draft.Parameters.AddWithValue("$id", id);
                draft.Parameters.AddWithValue("$group", group);
                using var rows = draft.ExecuteReader();
                if (!rows.Read()) throw new InvalidOperationException("The attachment draft changed.");
                int kind = rows.IsDBNull(1) ? -1 : rows.GetInt32(1);
                bool regular = !rows.IsDBNull(0) && !rows.GetBoolean(2) && kind is >= 0 and <= 6;
                rows.Close();
                if (!regular) throw new InvalidOperationException("This draft cannot wait for a connection.");
            }
            long nextSeq;
            using (var seq = conn.CreateCommand())
            {
                seq.Transaction = tx;
                seq.CommandText = """
                    SELECT MAX(seq) FROM (
                        SELECT logical_seq AS seq FROM events WHERE chat_id=$chat AND created_at=$now
                        UNION ALL
                        SELECT logical_seq FROM pending_text_sends WHERE chat_id=$chat AND created_at=$now
                        UNION ALL
                        SELECT logical_seq FROM pending_attachment_sends WHERE chat_id=$chat AND created_at=$now
                    );
                    """;
                seq.Parameters.AddWithValue("$chat", chatId);
                seq.Parameters.AddWithValue("$now", nowUnixSeconds);
                object? max = seq.ExecuteScalar();
                nextSeq = max is null or DBNull ? nowUnixSeconds : Math.Max(nowUnixSeconds, Convert.ToInt64(max) + 1);
            }
            string eventId = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            using (var insert = conn.CreateCommand())
            {
                insert.Transaction = tx;
                insert.CommandText = """
                    INSERT INTO pending_attachment_sends(event_id,chat_id,peer_account_id,attachment_id,
                        created_at,logical_seq,delivery_state,reason)
                    VALUES($id,$chat,$peer,$attachment,$now,$seq,$state,NULL);
                    """;
                insert.Parameters.AddWithValue("$id", eventId);
                insert.Parameters.AddWithValue("$chat", chatId);
                insert.Parameters.AddWithValue("$peer", peer);
                insert.Parameters.AddWithValue("$attachment", id);
                insert.Parameters.AddWithValue("$now", nowUnixSeconds);
                insert.Parameters.AddWithValue("$seq", nextSeq);
                insert.Parameters.AddWithValue("$state", (int)MessageDeliveryState.Queued);
                insert.ExecuteNonQuery();
            }
            using (var draft = conn.CreateCommand())
            {
                draft.Transaction = tx;
                draft.CommandText = "DELETE FROM draft_attachments WHERE chat_id=$chat AND attachment_id=$id;";
                draft.Parameters.AddWithValue("$chat", chatId);
                draft.Parameters.AddWithValue("$id", id);
                draft.ExecuteNonQuery();
            }
            using (var touch = conn.CreateCommand())
            {
                touch.Transaction = tx;
                touch.CommandText = """
                    UPDATE conversations SET last_activity = CASE WHEN last_activity < $now THEN $now ELSE last_activity END
                    WHERE chat_id = $chat;
                    """;
                touch.Parameters.AddWithValue("$now", nowUnixSeconds);
                touch.Parameters.AddWithValue("$chat", chatId);
                touch.ExecuteNonQuery();
            }
            return new SendOutcome(eventId, MessageDeliveryState.Queued);
        });
    }

    public IReadOnlyList<StoredPendingTextSend> LoadPendingTextSends(string? chatId = null, byte[]? peerAccountId = null,
        bool includeFailed = true)
    {
        return RunRead(conn =>
        {
            var list = new List<StoredPendingTextSend>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT event_id, chat_id, peer_account_id, body_text, reply_to_id, created_at, logical_seq,
                       delivery_state, reason
                FROM pending_text_sends
                WHERE ($chat IS NULL OR chat_id = $chat)
                  AND ($peer IS NULL OR peer_account_id = $peer)
                  AND ($includeFailed = 1 OR delivery_state != $failed)
                ORDER BY created_at, logical_seq, event_id LIMIT 200;
                """;
            cmd.Parameters.AddWithValue("$chat", (object?)chatId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$peer", (object?)peerAccountId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$includeFailed", includeFailed ? 1 : 0);
            cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new StoredPendingTextSend(
                    reader.GetString(0),
                    reader.GetString(1),
                    (byte[])reader[2],
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetInt64(5),
                    reader.GetInt64(6),
                    (MessageDeliveryState)Convert.ToInt32(reader[7]),
                    reader.IsDBNull(8) ? null : reader.GetString(8)));
            }
            return list;
        });
    }

    public IReadOnlyList<StoredPendingAttachmentSend> LoadPendingAttachmentSends(string? chatId = null,
        byte[]? peerAccountId = null, bool includeFailed = true)
    {
        return RunRead(conn =>
        {
            var list = new List<StoredPendingAttachmentSend>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT event_id,chat_id,peer_account_id,attachment_id,created_at,logical_seq,delivery_state,reason
                FROM pending_attachment_sends
                WHERE ($chat IS NULL OR chat_id=$chat)
                  AND ($peer IS NULL OR peer_account_id=$peer)
                  AND ($includeFailed=1 OR delivery_state != $failed)
                ORDER BY created_at,logical_seq,event_id LIMIT 200;
                """;
            cmd.Parameters.AddWithValue("$chat", (object?)chatId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$peer", (object?)peerAccountId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$includeFailed", includeFailed ? 1 : 0);
            cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                byte[] attachment = (byte[])reader[3];
                if (attachment.Length != 16) throw new InvalidDataException("Invalid pending attachment identity.");
                list.Add(new StoredPendingAttachmentSend(
                    reader.GetString(0),
                    reader.GetString(1),
                    (byte[])reader[2],
                    new Guid(attachment),
                    reader.GetInt64(4),
                    reader.GetInt64(5),
                    (MessageDeliveryState)Convert.ToInt32(reader[6]),
                    reader.IsDBNull(7) ? null : reader.GetString(7)));
            }
            return list;
        });
    }

    public bool UpdatePendingTextSendState(string chatId, string eventId, MessageDeliveryState state, string? reason) =>
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE pending_text_sends SET delivery_state=$state, reason=$reason WHERE chat_id=$chat AND event_id=$event;";
            cmd.Parameters.AddWithValue("$state", (int)state);
            cmd.Parameters.AddWithValue("$reason", (object?)reason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$event", eventId);
            return cmd.ExecuteNonQuery() == 1;
        });

    internal bool UpdatePendingAttachmentSendState(string chatId, string eventId, MessageDeliveryState state, string? reason) =>
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE pending_attachment_sends SET delivery_state=$state,reason=$reason WHERE chat_id=$chat AND event_id=$event;";
            cmd.Parameters.AddWithValue("$state", (int)state);
            cmd.Parameters.AddWithValue("$reason", (object?)reason ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$event", eventId);
            return cmd.ExecuteNonQuery() == 1;
        });

    // A contact who reset their identity continues in a new chat. What still waits in the old one can
    // never be sealed, so it has to say so instead of waiting and being retried for ever.
    internal bool FailPendingSendsOutside(string chatId, byte[] peerAccountId) =>
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE pending_text_sends SET delivery_state=$failed, reason=$reason
                WHERE peer_account_id=$peer AND chat_id<>$chat AND delivery_state<>$failed;
                UPDATE pending_attachment_sends SET delivery_state=$failed, reason=$reason
                WHERE peer_account_id=$peer AND chat_id<>$chat AND delivery_state<>$failed;
                """;
            cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
            cmd.Parameters.AddWithValue("$reason", "This chat belongs to an earlier identity of this contact. Send it again in the current chat.");
            cmd.Parameters.AddWithValue("$peer", peerAccountId);
            cmd.Parameters.AddWithValue("$chat", chatId);
            return cmd.ExecuteNonQuery() > 0;
        });

    // Says why queued texts are waiting. Returns true when that changed.
    internal bool SetPendingSendNote(string chatId, string? note) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE pending_text_sends SET reason=$note WHERE chat_id=$chat AND delivery_state=$queued AND reason IS NOT $note;";
        cmd.Parameters.AddWithValue("$note", (object?)note ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
        return cmd.ExecuteNonQuery() > 0;
    });

    internal SendOutcome? ReadSendOutcome(string eventId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT delivery_state, reason FROM pending_text_sends WHERE event_id=$event
            UNION ALL SELECT delivery_state, NULL FROM events WHERE event_id=$event LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$event", eventId);
        using var row = cmd.ExecuteReader();
        return row.Read() ? new SendOutcome(eventId, (MessageDeliveryState)row.GetInt32(0), row.IsDBNull(1) ? null : row.GetString(1)) : null;
    });

    public bool CancelPendingTextSend(string chatId, string eventId) =>
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM pending_text_sends WHERE chat_id=$chat AND event_id=$event;";
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$event", eventId);
            int affected = cmd.ExecuteNonQuery();
            if (affected == 0)
            {
                cmd.CommandText = """
                    DELETE FROM staged_attachments WHERE id IN
                        (SELECT attachment_id FROM pending_attachment_sends WHERE chat_id=$chat AND event_id=$event);
                    """;
                affected += cmd.ExecuteNonQuery();
                cmd.CommandText = "DELETE FROM pending_attachment_sends WHERE chat_id=$chat AND event_id=$event;";
                affected += cmd.ExecuteNonQuery();
            }
            return affected > 0;
        });

    public bool HasPendingOutbound(string? chatId = null) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM pending_text_sends
                          WHERE ($chat IS NULL OR chat_id=$chat) AND delivery_state != $failed)
                OR EXISTS(SELECT 1 FROM pending_attachment_sends
                          WHERE ($chat IS NULL OR chat_id=$chat) AND delivery_state != $failed)
                OR EXISTS(
                    SELECT 1 FROM outbox_attempts o JOIN events e ON e.event_id=o.event_id
                    WHERE ($chat IS NULL OR e.chat_id=$chat)
                      AND o.status NOT IN ('Accepted','Delivered','RevokedTarget','Expired','ExpiredUncertain'))
                OR EXISTS(SELECT 1 FROM pending_group_sends WHERE ($chat IS NULL OR chat_id=$chat));
            """;
        cmd.Parameters.AddWithValue("$chat", (object?)chatId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
        return Convert.ToInt32(cmd.ExecuteScalar()) != 0;
    });

    // Earliest time pending outbound work should be tried again, or null when
    // nothing is pending. Queued text and attachment sends still need
    // processing, so they are due now, unless they wait for a new contact's
    // answer or for the user to lift a block or check a changed identity.
    // Attempts mirror the dispatchable statuses in GetPendingOutboxAttempts.
    // This only times local retry loops. Send authority still comes from the
    // engine checks when an attempt is actually tried.
    public long? GetEarliestPendingRetryUnixSeconds(long nowUnixSeconds) => RunRead<long?>(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            WITH stopped AS (
                SELECT account_id FROM contacts WHERE trust_state NOT IN ($verified,$pinned)
            ), waiting AS (
                SELECT account_id FROM stopped
                UNION SELECT peer_account_id FROM outgoing_introductions
                    WHERE peer_account_id NOT IN (SELECT peer_account_id FROM received_mailbox_capabilities)
            )
            SELECT MIN(due) FROM (
                SELECT $now AS due WHERE EXISTS(SELECT 1 FROM pending_text_sends
                          WHERE delivery_state != $failed AND peer_account_id NOT IN waiting)
                      OR EXISTS(SELECT 1 FROM pending_attachment_sends
                          WHERE delivery_state != $failed AND peer_account_id NOT IN waiting)
                UNION ALL
                SELECT o.next_retry_at FROM outbox_attempts o JOIN events e ON e.event_id = o.event_id
                    WHERE o.status IN ('Queued','WaitingProof','Sealed','Uncertain') AND NOT EXISTS
                        (SELECT 1 FROM conversations c WHERE c.chat_id = e.chat_id AND c.peer_account_id IN stopped)
                UNION ALL
                SELECT retry_at FROM outgoing_introductions WHERE peer_account_id NOT IN stopped
                UNION ALL
                SELECT MAX($now,o.next_retry_at) FROM owner_sync_outbox o JOIN devices d ON d.device_id=o.target_device_id
                    WHERE $ownerSync AND o.accepted=0 AND d.pending_removal=0
                UNION ALL
                SELECT MAX($now,profile_retry_at) FROM local_profile WHERE profile_retry_at IS NOT NULL
                UNION ALL
                SELECT next_retry_at FROM pending_group_sends
            );
            """;
        cmd.Parameters.AddWithValue("$verified", (int)FriendTrustState.Verified);
        cmd.Parameters.AddWithValue("$pinned", (int)FriendTrustState.Pinned);
        cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
        cmd.Parameters.AddWithValue("$now", nowUnixSeconds);
        cmd.Parameters.AddWithValue("$ownerSync", AccountAvailability.CanLinkDevices);
        object? due = cmd.ExecuteScalar();
        return due is null || due == DBNull.Value ? null : Convert.ToInt64(due);
    });

    public IReadOnlyList<byte[]> LoadPendingOutboundPeerIds() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT peer_account_id FROM (
                SELECT peer_account_id FROM pending_text_sends WHERE delivery_state != $failed
                UNION
                SELECT peer_account_id FROM pending_attachment_sends WHERE delivery_state != $failed
                UNION
                SELECT c.peer_account_id
                FROM outbox_attempts o
                JOIN events e ON e.event_id = o.event_id
                JOIN conversations c ON c.chat_id = e.chat_id
                WHERE o.status NOT IN ('Accepted','Delivered','RevokedTarget','Expired','ExpiredUncertain')
                  AND c.peer_account_id IS NOT NULL
                UNION
                SELECT peer_account_id FROM outgoing_introductions
            )
            ORDER BY hex(peer_account_id);
            """;
        cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
        var peers = new List<byte[]>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            byte[] peer = (byte[])reader[0];
            if (peer.Length == 32) peers.Add(peer);
        }
        return peers;
    });

    public bool RetryPendingTextSend(string chatId, string eventId) =>
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE pending_text_sends SET delivery_state=$queued, reason=NULL
                WHERE chat_id=$chat AND event_id=$event;
                """;
            cmd.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$event", eventId);
            int affected = cmd.ExecuteNonQuery();
            if (affected == 0)
            {
                cmd.CommandText = """
                    UPDATE pending_attachment_sends SET delivery_state=$queued, reason=NULL
                    WHERE chat_id=$chat AND event_id=$event;
                    """;
                affected = cmd.ExecuteNonQuery();
            }
            return affected == 1;
        });

    internal static List<MessageEntry> LoadPendingTextSendEntriesInTx(SqliteConnection conn, string chatId,
        string ownName, string peerName, byte[]? ownAccountId)
    {
        var list = new List<MessageEntry>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.event_id, p.body_text, p.reply_to_id, p.created_at, p.logical_seq, p.delivery_state, p.reason,
                   e.author_account_id AS reply_author, e.body_text AS reply_body,
                   e.is_withdrawn AS reply_withdrawn, e.is_deleted_local AS reply_deleted
            FROM pending_text_sends p
            LEFT JOIN events e ON e.event_id = p.reply_to_id AND e.chat_id = p.chat_id
            WHERE p.chat_id = $chat
            ORDER BY p.created_at, p.logical_seq, p.event_id LIMIT 200;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string eventId = r.GetString(0);
            long createdAt = r.GetInt64(3);
            long logicalSeq = r.GetInt64(4);
            var local = DateTimeOffset.FromUnixTimeSeconds(createdAt).ToLocalTime();
            string? replyAuthor = null;
            string? replyPreview = null;
            if (!r.IsDBNull(2))
            {
                if (r.IsDBNull(7))
                {
                    replyAuthor = "Unavailable";
                    replyPreview = "Message deleted";
                }
                else
                {
                    byte[] replyAuthorId = (byte[])r[7];
                    replyAuthor = ownAccountId is not null && replyAuthorId.AsSpan().SequenceEqual(ownAccountId) ? ownName : peerName;
                    bool withdrawn = Convert.ToInt32(r[9]) != 0;
                    bool deleted = Convert.ToInt32(r[10]) != 0;
                    string raw = withdrawn || deleted ? "Message deleted" : (string)r[8];
                    replyPreview = raw.Length > 120 ? raw[..120] + "…" : raw;
                }
            }
            list.Add(new MessageEntry(
                eventId,
                ownName,
                r.GetString(1),
                local.ToString("HH:mm", CultureInfo.InvariantCulture),
                IsOwn: true,
                IsUnread: false,
                (MessageDeliveryState)Convert.ToInt32(r[5]),
                DateGroup: MessageTime.Day(local.DateTime, DateTime.Today),
                ReplyAuthor: replyAuthor,
                ReplyPreview: replyPreview,
                IsEdited: false,
                IsWithdrawn: false,
                Reactions: null,
                OwnReaction: null,
                Attachment: null,
                Revision: null,
                EditDraft: null,
                EditDraftRevision: null,
                CanForward: false,
                CanSave: false,
                Cursor: new MessageCursor(createdAt, logicalSeq, eventId),
                Album: null,
                IsPendingSend: true,
                DeliveryNote: r.IsDBNull(6) ? null : r.GetString(6)));
        }
        using (var attachments = conn.CreateCommand())
        {
            attachments.CommandText = """
                SELECT p.event_id,p.created_at,p.logical_seq,p.delivery_state,p.reason,
                       a.file_name,a.file_kind,a.byte_count,a.caption,a.album_id,a.album_index,a.album_count
                FROM pending_attachment_sends p
                JOIN staged_attachments a ON a.id=p.attachment_id
                WHERE p.chat_id=$chat
                ORDER BY p.created_at,p.logical_seq,p.event_id LIMIT 200;
                """;
            attachments.Parameters.AddWithValue("$chat", chatId);
            using var rows = attachments.ExecuteReader();
            while (rows.Read())
            {
                string eventId = rows.GetString(0);
                long createdAt = rows.GetInt64(1);
                long logicalSeq = rows.GetInt64(2);
                if (rows.IsDBNull(5) || rows.IsDBNull(6)) throw new InvalidDataException("Pending attachment is incomplete.");
                var local = DateTimeOffset.FromUnixTimeSeconds(createdAt).ToLocalTime();
                var info = new AttachmentInfo(rows.GetString(5), (AttachmentKind)rows.GetInt32(6),
                    rows.GetInt32(7), rows.IsDBNull(8) ? null : rows.GetString(8));
                AttachmentManifest.ValidateInfo(info);
                list.Add(new MessageEntry(
                    eventId,
                    ownName,
                    info.Caption ?? info.Name,
                    local.ToString("HH:mm", CultureInfo.InvariantCulture),
                    IsOwn: true,
                    IsUnread: false,
                    (MessageDeliveryState)Convert.ToInt32(rows.GetInt32(3)),
                    DateGroup: MessageTime.Day(local.DateTime, DateTime.Today),
                    ReplyAuthor: null,
                    ReplyPreview: null,
                    IsEdited: false,
                    IsWithdrawn: false,
                    Reactions: null,
                    OwnReaction: null,
                    Attachment: info,
                    Revision: null,
                    EditDraft: null,
                    EditDraftRevision: null,
                    CanForward: false,
                    CanSave: false,
                    Cursor: new MessageCursor(createdAt, logicalSeq, eventId),
                    Album: ReadAlbumItem(rows, 9),
                    IsPendingSend: true,
                    DeliveryNote: rows.IsDBNull(4) ? null : rows.GetString(4)));
            }
        }
        return list;
    }
}
