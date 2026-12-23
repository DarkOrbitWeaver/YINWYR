using Microsoft.Data.Sqlite;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    private const int MessageWindowSize = 150;
    // Keeps a resident range bounded even after many lazy-load pages.
    private const int MaxMessageRangeSize = 2000;

    private sealed record MessageSelection(string Sql, Action<SqliteCommand> Bind);

    private static MessageSelection WindowSelection(string chatId, MessageCursor? cursor, bool before, bool inclusive, int limit)
    {
        string boundary = cursor is null ? "" : $"AND (e.created_at,e.logical_seq,e.event_id) {(before ? "<" : ">")}" +
            (inclusive ? "=" : "") + " ($time,$sequence,$event) ";
        string order = cursor is null || before ? "DESC" : "ASC";
        string sql = $"""
            WITH selected AS (
                SELECT e.event_id FROM events e WHERE e.chat_id=$cid AND e.is_deleted_local=0
                    AND e.event_type NOT IN ('receipt','control') {boundary}
                ORDER BY e.created_at {order},e.logical_seq {order},e.event_id {order} LIMIT $limit
            )
            """ + " ";
        return new MessageSelection(sql, cmd =>
        {
            cmd.Parameters.AddWithValue("$cid", chatId);
            cmd.Parameters.AddWithValue("$limit", limit);
            if (cursor is null) return;
            cmd.Parameters.AddWithValue("$time", cursor.CreatedAt);
            cmd.Parameters.AddWithValue("$sequence", cursor.LogicalSequence);
            cmd.Parameters.AddWithValue("$event", cursor.EventId);
        });
    }

    private static MessageSelection RangeSelection(string chatId, MessageCursor oldest, MessageCursor newest, int limit)
    {
        string sql = """
            WITH selected AS (
                SELECT e.event_id FROM events e WHERE e.chat_id=$cid AND e.is_deleted_local=0
                    AND e.event_type NOT IN ('receipt','control')
                    AND (e.created_at,e.logical_seq,e.event_id) >= ($ftime,$fseq,$fevent)
                    AND (e.created_at,e.logical_seq,e.event_id) <= ($ttime,$tseq,$tevent)
                ORDER BY e.created_at ASC,e.logical_seq ASC,e.event_id ASC LIMIT $limit
            )
            """;
        return new MessageSelection(sql, cmd =>
        {
            cmd.Parameters.AddWithValue("$cid", chatId);
            cmd.Parameters.AddWithValue("$limit", limit);
            cmd.Parameters.AddWithValue("$ftime", oldest.CreatedAt);
            cmd.Parameters.AddWithValue("$fseq", oldest.LogicalSequence);
            cmd.Parameters.AddWithValue("$fevent", oldest.EventId);
            cmd.Parameters.AddWithValue("$ttime", newest.CreatedAt);
            cmd.Parameters.AddWithValue("$tseq", newest.LogicalSequence);
            cmd.Parameters.AddWithValue("$tevent", newest.EventId);
        });
    }

    private static int CompareCursor(MessageCursor left, MessageCursor right)
    {
        int compare = left.CreatedAt.CompareTo(right.CreatedAt);
        if (compare != 0) return compare;
        compare = left.LogicalSequence.CompareTo(right.LogicalSequence);
        return compare != 0 ? compare : string.CompareOrdinal(left.EventId, right.EventId);
    }

    private static MessageWindow LoadMessageWindow(SqliteConnection conn, string chatId, string ownName, string peerName,
        byte[]? ownAccountId, bool isSavedConversation, MessageCursor? cursor = null, bool before = true, bool inclusive = false,
        int limit = MessageWindowSize) =>
        LoadMessageSelection(conn, chatId, ownName, peerName, ownAccountId, isSavedConversation,
            WindowSelection(chatId, cursor, before, inclusive, limit));

    private static MessageWindow LoadMessageSelection(SqliteConnection conn, string chatId, string ownName, string peerName,
        byte[]? ownAccountId, bool isSavedConversation, MessageSelection selection)
    {
        var messages = LoadMessagesForChat(conn, chatId, ownName, peerName, ownAccountId, selection, isSavedConversation);
        bool hasOlder = false, hasNewer = false;
        if (messages.Count > 0)
        {
            var first = messages[0].Cursor!;
            var last = messages[^1].Cursor!;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT EXISTS(SELECT 1 FROM events WHERE chat_id=$chat AND is_deleted_local=0 AND event_type NOT IN ('receipt','control')
                    AND (created_at,logical_seq,event_id)<($ft,$fs,$fi)),
                    EXISTS(SELECT 1 FROM events WHERE chat_id=$chat AND is_deleted_local=0 AND event_type NOT IN ('receipt','control')
                    AND (created_at,logical_seq,event_id)>($lt,$ls,$li));
                """;
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$ft", first.CreatedAt);
            cmd.Parameters.AddWithValue("$fs", first.LogicalSequence);
            cmd.Parameters.AddWithValue("$fi", first.EventId);
            cmd.Parameters.AddWithValue("$lt", last.CreatedAt);
            cmd.Parameters.AddWithValue("$ls", last.LogicalSequence);
            cmd.Parameters.AddWithValue("$li", last.EventId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("Couldn't read message history.");
            hasOlder = reader.GetBoolean(0);
            hasNewer = reader.GetBoolean(1);
        }
        // Queued local text belongs at the newest edge of whichever window reaches it.
        if (!hasNewer)
        {
            var pending = LoadPendingTextSendEntriesInTx(conn, chatId, ownName, peerName, ownAccountId);
            if (pending.Count > 0)
            {
                var known = messages.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
                messages.AddRange(pending.Where(m => known.Add(m.Id)));
                if (messages.Count > 1)
                    messages.Sort((left, right) => CompareCursor(left.Cursor!, right.Cursor!));
            }
        }
        return new MessageWindow(messages, hasOlder, hasNewer);
    }
    private static (string OwnName, string PeerName, byte[]? OwnAccountId, bool IsSavedConversation)? ReadConversationHeader(
        SqliteConnection conn, string chatId)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COALESCE(a.display_name,'You'),a.account_id,COALESCE(n.alias,p.display_name,substr(hex(c.peer_account_id),1,8)),
                c.conversation_kind
            FROM conversations c LEFT JOIN account_meta a ON a.id=1 LEFT JOIN contacts p ON p.account_id=c.peer_account_id
                LEFT JOIN contact_aliases n ON n.account_id=c.peer_account_id
            WHERE c.chat_id=$chat AND c.is_hidden_local=0;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        bool isSaved = (ConversationKind)reader.GetInt32(3) == ConversationKind.SavedMessages;
        return (reader.GetString(0), isSaved ? "Saved messages" : reader.GetString(2),
            reader.IsDBNull(1) ? null : (byte[])reader[1], isSaved);
    }
    private static int CountUnreadMessages(SqliteConnection conn, string chatId, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COUNT(*) FROM events WHERE chat_id=$chat AND is_unread=1 AND is_deleted_local=0 AND event_type NOT IN ('receipt','control');";
        cmd.Parameters.AddWithValue("$chat", chatId);
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public MessageCursor? ReadFirstUnreadMessage(string chatId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT created_at,logical_seq,event_id FROM events
            WHERE chat_id=$chat AND is_unread=1 AND is_deleted_local=0 AND event_type NOT IN ('receipt','control')
            ORDER BY created_at,logical_seq,event_id LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new MessageCursor(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)) : null;
    });

    // Per-chat content signature used only to validate already-authorized UI history caches.
    // Unread flags and drafts stay out so merely opening a chat or typing does not invalidate it.
    public long ReadHistoryRevision(string chatId, CancellationToken ct = default) => RunRead(conn =>
    {
        ct.ThrowIfCancellationRequested();
        ulong hash = 14695981039346656037UL;
        void Mix(long value)
        {
            hash ^= unchecked((ulong)value);
            hash *= 1099511628211UL;
        }
        void MixText(string? value)
        {
            if (value is null) { Mix(-1); return; }
            var bytes = System.Text.Encoding.UTF8.GetBytes(value);
            Mix(bytes.Length);
            foreach (byte b in bytes)
            {
                hash ^= b;
                hash *= 1099511628211UL;
            }
        }
        void MixRow(SqliteDataReader reader)
        {
            for (int i = 0; i < reader.FieldCount; i++)
            {
                if (reader.IsDBNull(i)) Mix(-1);
                else if (reader.GetFieldType(i) == typeof(string)) MixText(reader.GetString(i));
                else if (reader.GetFieldType(i) == typeof(byte[])) MixText(Convert.ToHexString((byte[])reader.GetValue(i)));
                else Mix(reader.GetInt64(i));
            }
        }
        using (var events = conn.CreateCommand())
        {
            events.CommandText = """
                SELECT COUNT(*), COALESCE(SUM(delivery_state),0), COALESCE(SUM(is_deleted_local),0),
                    COALESCE(SUM(is_withdrawn),0), COALESCE(SUM(COALESCE(edited_at,0)),0),
                    COALESCE(SUM(COALESCE(edit_order,0)),0), COALESCE(SUM(length(body_text)),0),
                    COALESCE(SUM(length(event_type)),0), COALESCE(SUM(length(event_id)),0),
                    COALESCE(MAX(created_at),0), COALESCE(MAX(logical_seq),0),
                    COALESCE(SUM(COALESCE(expires_at,0)),0)
                FROM events WHERE chat_id=$chat;
                """;
            events.Parameters.AddWithValue("$chat", chatId);
            using var reader = events.ExecuteReader();
            if (reader.Read()) MixRow(reader);
        }
        using (var reactions = conn.CreateCommand())
        {
            reactions.CommandText = """
                SELECT COUNT(*), COALESCE(SUM(length(er.reaction_text)),0), COALESCE(SUM(er.updated_at),0),
                    COALESCE(SUM(length(er.mutation_id)),0), COALESCE(MAX(er.mutation_id),'')
                FROM event_reactions er JOIN events e ON e.event_id=er.event_id WHERE e.chat_id=$chat;
                """;
            reactions.Parameters.AddWithValue("$chat", chatId);
            using var reader = reactions.ExecuteReader();
            if (reader.Read()) MixRow(reader);
        }
        using (var pending = conn.CreateCommand())
        {
            pending.CommandText = """
                SELECT COUNT(*), COALESCE(SUM(delivery_state),0), COALESCE(SUM(length(body_text)),0),
                    COALESCE(SUM(length(COALESCE(reason,''))),0), COALESCE(MAX(created_at),0),
                    COALESCE(MAX(logical_seq),0)
                FROM pending_text_sends WHERE chat_id=$chat;
                """;
            pending.Parameters.AddWithValue("$chat", chatId);
            using var reader = pending.ExecuteReader();
            if (reader.Read()) MixRow(reader);
        }
        using (var pendingAttachments = conn.CreateCommand())
        {
            pendingAttachments.CommandText = """
                SELECT COUNT(*), COALESCE(SUM(delivery_state),0), COALESCE(SUM(logical_seq),0),
                    COALESCE(SUM(length(COALESCE(reason,''))),0), COALESCE(MAX(created_at),0)
                FROM pending_attachment_sends WHERE chat_id=$chat;
                """;
            pendingAttachments.Parameters.AddWithValue("$chat", chatId);
            using var reader = pendingAttachments.ExecuteReader();
            if (reader.Read()) MixRow(reader);
        }
        using (var attachments = conn.CreateCommand())
        {
            attachments.CommandText = """
                SELECT a.event_id, COALESCE(a.caption,''), a.file_name, a.file_kind, a.byte_count
                FROM message_attachments a JOIN events e ON e.event_id=a.event_id
                WHERE e.chat_id=$chat ORDER BY a.event_id;
                """;
            attachments.Parameters.AddWithValue("$chat", chatId);
            using var reader = attachments.ExecuteReader();
            while (reader.Read()) MixRow(reader);
        }
        using (var labels = conn.CreateCommand())
        {
            labels.CommandText = """
                SELECT COALESCE(a.display_name,''), COALESCE(p.display_name,''), COALESCE(n.alias,'')
                FROM conversations c LEFT JOIN account_meta a ON a.id=1
                LEFT JOIN contacts p ON p.account_id=c.peer_account_id
                LEFT JOIN contact_aliases n ON n.account_id=c.peer_account_id
                WHERE c.chat_id=$chat;
                """;
            labels.Parameters.AddWithValue("$chat", chatId);
            using var reader = labels.ExecuteReader();
            if (reader.Read()) MixRow(reader);
        }
        return unchecked((long)hash);
    });
    public MessageWindow? ReadConversationWindow(string chatId, MessageCursor? cursor, bool before = true, bool inclusive = false,
        int limit = MessageWindowSize) =>
        RunRead(conn =>
        {
            if (ReadConversationHeader(conn, chatId) is not { } header) return null;
            return LoadMessageWindow(conn, chatId, header.OwnName, header.PeerName, header.OwnAccountId,
                header.IsSavedConversation,
                cursor, before, inclusive, Math.Clamp(limit, 1, MaxMessageRangeSize));
        });

    // Reloads the messages already loaded into an open chat so lazy-loaded pages keep
    // their state after a send, reaction or sync refresh without dropping the window.
    public MessageWindow? ReadConversationRange(string chatId, MessageCursor oldest, MessageCursor newest) =>
        RunRead(conn =>
        {
            if (ReadConversationHeader(conn, chatId) is not { } header) return null;
            if (CompareCursor(oldest, newest) > 0) return new MessageWindow([], false, false);
            return LoadMessageSelection(conn, chatId, header.OwnName, header.PeerName, header.OwnAccountId,
                header.IsSavedConversation,
                RangeSelection(chatId, oldest, newest, MaxMessageRangeSize));
        });
    public MessageCursor? ReadMessageCursor(string chatId, string eventId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT e.created_at,e.logical_seq,e.event_id FROM events e JOIN conversations c ON c.chat_id=e.chat_id
            WHERE e.chat_id=$chat AND e.event_id=$event AND e.is_deleted_local=0 AND e.event_type NOT IN ('receipt','control')
                AND c.is_hidden_local=0;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$event", eventId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new MessageCursor(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)) : null;
    });

    public MessageSearchResults SearchConversation(string chatId, string term, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(term) || term.Length > 256) return new MessageSearchResults([], false);
        var matches = new List<MessageCursor>();
        MessageCursor? boundary = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var page = RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT created_at,logical_seq,event_id,body_text FROM events
                    WHERE chat_id=$chat AND is_deleted_local=0 AND is_withdrawn=0 AND event_type IN ('text','attachment')
                    """ + (boundary is null ? " " : " AND (created_at,logical_seq,event_id)<($time,$sequence,$event) ") +
                    "ORDER BY created_at DESC,logical_seq DESC,event_id DESC LIMIT 256;";
                cmd.Parameters.AddWithValue("$chat", chatId);
                if (boundary is not null)
                {
                    cmd.Parameters.AddWithValue("$time", boundary.CreatedAt);
                    cmd.Parameters.AddWithValue("$sequence", boundary.LogicalSequence);
                    cmd.Parameters.AddWithValue("$event", boundary.EventId);
                }
                using var reader = cmd.ExecuteReader();
                var rows = new List<(MessageCursor Cursor, string Body)>();
                while (reader.Read()) rows.Add((new MessageCursor(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)), reader.GetString(3)));
                return rows;
            });
            foreach (var row in page)
            {
                ct.ThrowIfCancellationRequested();
                if (row.Body.IndexOf(term, StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (matches.Count == 500) { matches.Reverse(); return new MessageSearchResults(matches, true); }
                matches.Add(row.Cursor);
            }
            if (page.Count < 256) { matches.Reverse(); return new MessageSearchResults(matches, false); }
            boundary = page[^1].Cursor;
        }
    }
}
