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

    private static Dictionary<string, MessageWindow> LoadLatestSummaryWindows(SqliteConnection conn, string ownName,
        byte[]? ownAccountId, string? activeChatId, IReadOnlyDictionary<string, (string Name, bool IsSaved)> contexts,
        out HashSet<string> pendingChats)
    {
        const string selectionSql = """
            WITH selected AS (
                SELECT (SELECT e.event_id FROM events e
                    WHERE e.chat_id=c.chat_id AND e.is_deleted_local=0 AND e.event_type NOT IN ('receipt','control')
                    ORDER BY e.created_at DESC,e.logical_seq DESC,e.event_id DESC LIMIT 1) AS event_id
                FROM conversations c WHERE c.is_hidden_local=0 AND ($active IS NULL OR c.chat_id<>$active)
            )
            """;
        void Bind(SqliteCommand cmd) => cmd.Parameters.AddWithValue("$active", (object?)activeChatId ?? DBNull.Value);
        var eventChats = new Dictionary<string, string>(StringComparer.Ordinal);
        var older = new Dictionary<string, bool>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = selectionSql + """
                SELECT e.event_id,e.chat_id,EXISTS(
                    SELECT 1 FROM events p WHERE p.chat_id=e.chat_id AND p.is_deleted_local=0
                        AND p.event_type NOT IN ('receipt','control')
                        AND (p.created_at,p.logical_seq,p.event_id)<(e.created_at,e.logical_seq,e.event_id))
                FROM selected s JOIN events e ON e.event_id=s.event_id;
                """;
            Bind(cmd);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string chatId = reader.GetString(1);
                eventChats.Add(reader.GetString(0), chatId);
                older.Add(chatId, reader.GetBoolean(2));
            }
        }
        var selection = new MessageSelection(selectionSql, Bind);
        var messages = LoadMessagesForChat(conn, "", ownName, "", ownAccountId, selection, false,
            eventId => contexts[eventChats[eventId]]);
        var windows = new Dictionary<string, MessageWindow>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            string chatId = eventChats[message.Id];
            windows.Add(chatId, new MessageWindow([message], older[chatId], false));
        }
        pendingChats = new HashSet<string>(StringComparer.Ordinal);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT chat_id FROM pending_text_sends
                UNION SELECT chat_id FROM pending_attachment_sends;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) pendingChats.Add(reader.GetString(0));
        }
        return windows;
    }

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
        // Queued local messages belong at the newest edge of a window.
        if (!hasNewer) AddPendingMessages(conn, messages, chatId, ownName, peerName, ownAccountId);
        return new MessageWindow(messages, hasOlder, hasNewer);
    }

    private static void AddPendingMessages(SqliteConnection conn, List<MessageEntry> messages, string chatId,
        string ownName, string peerName, byte[]? ownAccountId)
    {
        var pending = LoadPendingTextSendEntriesInTx(conn, chatId, ownName, peerName, ownAccountId);
        if (pending.Count == 0) return;
        var known = messages.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        messages.AddRange(pending.Where(m => known.Add(m.Id)));
        messages.Sort((left, right) => CompareCursor(left.Cursor!, right.Cursor!));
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

    // Revisions change in the same transaction as the content they describe.
    public long ReadHistoryRevision(string chatId, CancellationToken ct = default) => RunRead(conn =>
    {
        ct.ThrowIfCancellationRequested();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT MAX(metadata_revision, COALESCE((SELECT revision FROM history_revisions WHERE chat_id=$chat), 0))
            FROM history_revision_clock WHERE id=1;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        return Convert.ToInt64(cmd.ExecuteScalar());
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
