using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    // Saves a locally typed text message that could not be sealed yet. It becomes a real
    // event with the same ID once fresh directory proofs are available during an online sync.
    internal SendOutcome? QueuePendingTextSend(byte[] peerAccountId, string? chatId, string bodyText, string? replyToId,
        long nowUnixSeconds)
    {
        if (peerAccountId.Length != 32) return null;
        if (string.IsNullOrEmpty(bodyText) || System.Text.Encoding.UTF8.GetByteCount(bodyText) > AuthenticatedAppEvent.MaxBodyUtf8Bytes)
            return null;
        byte[] peer = peerAccountId.ToArray();
        return RunWriteTransaction((conn, tx) =>
        {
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
                if (trust is null or DBNull || (FriendTrustState)Convert.ToInt32(trust) != FriendTrustState.Verified) return null;
            }
            if (replyToId is not null)
            {
                using var reply = conn.CreateCommand();
                reply.Transaction = tx;
                reply.CommandText = "SELECT 1 FROM events WHERE event_id=$e AND chat_id=$c AND is_deleted_local=0 AND is_withdrawn=0;";
                reply.Parameters.AddWithValue("$e", replyToId);
                reply.Parameters.AddWithValue("$c", resolvedChat);
                if (reply.ExecuteScalar() is null) replyToId = null;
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
            // A sent message must not reappear as a draft in the composer.
            using (var draft = conn.CreateCommand())
            {
                draft.Transaction = tx;
                draft.CommandText = "DELETE FROM drafts WHERE chat_id=$chat AND draft_text=$body;";
                draft.Parameters.AddWithValue("$chat", resolvedChat);
                draft.Parameters.AddWithValue("$body", bodyText);
                draft.ExecuteNonQuery();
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

    public bool CancelPendingTextSend(string chatId, string eventId) =>
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM pending_text_sends WHERE chat_id=$chat AND event_id=$event;";
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$event", eventId);
            return cmd.ExecuteNonQuery() == 1;
        });

    public bool HasPendingOutbound(string? chatId = null) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM pending_text_sends WHERE ($chat IS NULL OR chat_id=$chat))
                OR EXISTS(
                    SELECT 1 FROM outbox_attempts o JOIN events e ON e.event_id=o.event_id
                    WHERE ($chat IS NULL OR e.chat_id=$chat)
                      AND o.status NOT IN ('Accepted','Delivered','RevokedTarget','Expired','ExpiredUncertain'));
            """;
        cmd.Parameters.AddWithValue("$chat", (object?)chatId ?? DBNull.Value);
        return Convert.ToInt32(cmd.ExecuteScalar()) != 0;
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
            return cmd.ExecuteNonQuery() == 1;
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
                DateGroup: local.Date == DateTime.Today ? "Today" : local.ToString("d", CultureInfo.CurrentCulture),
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
        return list;
    }
}
