using Microsoft.Data.Sqlite;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    private const int MessageWindowSize = 150;

    private static string MessageWindowSelection(MessageCursor? cursor, bool before, bool inclusive)
    {
        string boundary = cursor is null ? "" : $"AND (e.created_at,e.logical_seq,e.event_id) {(before ? "<" : ">")}" +
            (inclusive ? "=" : "") + " ($time,$sequence,$event) ";
        string order = cursor is null || before ? "DESC" : "ASC";
        return $"""
            WITH selected AS (
                SELECT e.event_id FROM events e WHERE e.chat_id=$cid AND e.is_deleted_local=0
                    AND e.event_type NOT IN ('receipt','control') {boundary}
                ORDER BY e.created_at {order},e.logical_seq {order},e.event_id {order} LIMIT $limit
            )
            """ + " ";
    }

    private static void BindMessageWindow(SqliteCommand cmd, string chatId, MessageCursor? cursor, int limit)
    {
        cmd.Parameters.AddWithValue("$cid", chatId);
        cmd.Parameters.AddWithValue("$limit", limit);
        if (cursor is null) return;
        cmd.Parameters.AddWithValue("$time", cursor.CreatedAt);
        cmd.Parameters.AddWithValue("$sequence", cursor.LogicalSequence);
        cmd.Parameters.AddWithValue("$event", cursor.EventId);
    }

    private static MessageWindow LoadMessageWindow(SqliteConnection conn, string chatId, string ownName, string peerName,
        byte[]? ownAccountId, MessageCursor? cursor = null, bool before = true, bool inclusive = false, int limit = MessageWindowSize)
    {
        var messages = LoadMessagesForChat(conn, chatId, ownName, peerName, ownAccountId, cursor, before, inclusive, limit);
        if (messages.Count == 0) return new MessageWindow(messages, false, false);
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
        if (!reader.Read()) throw new InvalidOperationException("Couldn’t read message history.");
        return new MessageWindow(messages, reader.GetBoolean(0), reader.GetBoolean(1));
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

    public MessageWindow? ReadConversationWindow(string chatId, MessageCursor? cursor, bool before = true, bool inclusive = false) =>
        RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COALESCE(a.display_name,'You'),a.account_id,COALESCE(n.alias,p.display_name,substr(hex(c.peer_account_id),1,8))
                FROM conversations c LEFT JOIN account_meta a ON a.id=1 LEFT JOIN contacts p ON p.account_id=c.peer_account_id
                    LEFT JOIN contact_aliases n ON n.account_id=c.peer_account_id
                WHERE c.chat_id=$chat AND c.is_hidden_local=0;
                """;
            cmd.Parameters.AddWithValue("$chat", chatId);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            string ownName = reader.GetString(0), peerName = reader.GetString(2);
            byte[]? ownId = reader.IsDBNull(1) ? null : (byte[])reader[1];
            reader.Close();
            return LoadMessageWindow(conn, chatId, ownName, peerName, ownId, cursor, before, inclusive);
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
