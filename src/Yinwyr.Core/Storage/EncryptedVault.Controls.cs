using TextEncoding = System.Text.Encoding;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    private const int MaxPendingControls = 256;
    private const int MaxPendingControlsPerChat = 64;

    internal const string PendingControlsFullMessage =
        "Too many pending message changes. Delivery remains unacknowledged.";

    internal MessageRevision? ReadEditRevision(string chatId, string targetId, byte[] author) =>
        RunRead(conn => ReadEditRevisionInTx(conn, null, chatId, targetId, author));

    internal static MessageRevision? ReadEditRevisionInTx(SqliteConnection conn, SqliteTransaction? tx,
        string chatId, string targetId, byte[] author)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT COALESCE(edit_order,logical_seq),edit_mutation_id FROM events
            WHERE chat_id=$chat AND event_id=$target AND author_account_id=$author AND event_type='text'
              AND is_withdrawn=0 AND is_deleted_local=0;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$target", targetId);
        cmd.Parameters.AddWithValue("$author", author);
        using var row = cmd.ExecuteReader();
        return row.Read() ? new MessageRevision(row.GetInt64(0), row.GetString(1)) : null;
    }

    public void SaveMessageEditDraft(string chatId, string eventId, string body, MessageRevision revision)
    {
        body = MessageText.Normalize(body);
        if (string.IsNullOrWhiteSpace(body) || TextEncoding.UTF8.GetByteCount(body) > AuthenticatedAppEvent.MaxBodyUtf8Bytes)
            throw new ArgumentException("Enter a message within the text limit.", nameof(body));
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT EXISTS(SELECT 1 FROM message_edit_drafts WHERE event_id=$id),COUNT(*) FROM message_edit_drafts;
                """;
            cmd.Parameters.AddWithValue("$id", eventId);
            using (var row = cmd.ExecuteReader())
            {
                if (!row.Read() || row.GetInt32(0) == 0 && row.GetInt32(1) >= 32)
                    throw new InvalidOperationException("There is no room for another edit draft.");
            }
            cmd.CommandText = """
                INSERT INTO message_edit_drafts(event_id,chat_id,body_text,revision_order,revision_id)
                SELECT event_id,chat_id,$body,$order,$revision FROM events
                WHERE event_id=$id AND chat_id=$chat AND event_type='text' AND is_withdrawn=0 AND is_deleted_local=0
                  AND author_account_id=(SELECT account_id FROM account_meta WHERE id=1 AND is_retired=0 AND is_frozen=0)
                  AND COALESCE(edit_order,logical_seq)=$order AND edit_mutation_id=$revision
                ON CONFLICT(event_id) DO UPDATE SET body_text=excluded.body_text,
                  revision_order=excluded.revision_order,revision_id=excluded.revision_id;
                """;
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$body", body);
            cmd.Parameters.AddWithValue("$order", revision.Order);
            cmd.Parameters.AddWithValue("$revision", revision.MutationId);
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("The message changed or is no longer available.");
        });
    }

    public void DiscardMessageEditDraft(string chatId, string eventId) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM message_edit_drafts WHERE chat_id=$chat AND event_id=$id;";
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$id", eventId);
        cmd.ExecuteNonQuery();
    });

    internal static void ClearMatchingEditDraftInTx(SqliteConnection conn, SqliteTransaction tx, string chatId,
        string eventId, string body, MessageRevision revision)
    {
        string stored;
        using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT body_text FROM message_edit_drafts
                WHERE chat_id=$chat AND event_id=$id AND revision_order=$order AND revision_id=$revision;
                """;
            read.Parameters.AddWithValue("$chat", chatId);
            read.Parameters.AddWithValue("$id", eventId);
            read.Parameters.AddWithValue("$order", revision.Order);
            read.Parameters.AddWithValue("$revision", revision.MutationId);
            using var rows = read.ExecuteReader();
            if (!rows.Read()) return;
            stored = rows.IsDBNull(0) ? "" : rows.GetString(0);
        }
        // An edit draft kept from an older build can carry whitespace or newlines the edit no longer has.
        if (!string.Equals(MessageText.Normalize(stored), MessageText.Normalize(body), StringComparison.Ordinal)) return;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM message_edit_drafts WHERE chat_id=$chat AND event_id=$id
                AND revision_order=$order AND revision_id=$revision;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$id", eventId);
        cmd.Parameters.AddWithValue("$order", revision.Order);
        cmd.Parameters.AddWithValue("$revision", revision.MutationId);
        cmd.ExecuteNonQuery();
    }

    internal static bool ApplyMessageControlInTx(SqliteConnection conn, SqliteTransaction tx, string chatId,
        string targetId, byte[] author, ApplicationEventKind kind, string body, long order,
        string mutationId, long createdAt, bool deferMissing)
    {
        if (author.Length != 32 || string.IsNullOrWhiteSpace(targetId) || string.IsNullOrWhiteSpace(mutationId) ||
            TextEncoding.UTF8.GetByteCount(targetId) > 128 || TextEncoding.UTF8.GetByteCount(mutationId) > 128 ||
            targetId == mutationId || order is < 0 or > 253402300799 || createdAt is < 0 or > 253402300799 ||
            kind is not (ApplicationEventKind.EditMessage or ApplicationEventKind.WithdrawMessage or ApplicationEventKind.Reaction) ||
            TextEncoding.UTF8.GetByteCount(body) > (kind == ApplicationEventKind.Reaction ? 64 : AuthenticatedAppEvent.MaxBodyUtf8Bytes) ||
            kind == ApplicationEventKind.EditMessage && string.IsNullOrWhiteSpace(body) ||
            kind == ApplicationEventKind.WithdrawMessage && body.Length != 0)
            throw new InvalidDataException("Invalid message control.");

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT chat_id,author_account_id,event_type,is_withdrawn,is_deleted_local FROM events WHERE event_id=$target;
            """;
        cmd.Parameters.AddWithValue("$target", targetId);
        string? targetChat = null, targetType = null;
        byte[]? targetAuthor = null;
        bool unavailable = false;
        using (var row = cmd.ExecuteReader())
        {
            if (row.Read())
            {
                targetChat = row.GetString(0);
                targetAuthor = (byte[])row[1];
                targetType = row.GetString(2);
                unavailable = row.GetInt32(3) != 0 || row.GetInt32(4) != 0;
            }
        }
        if (targetChat is null)
        {
            if (!deferMissing) return false;
            cmd.CommandText = "SELECT 1 FROM deleted_suppression WHERE event_id=$target;";
            if (cmd.ExecuteScalar() is not null) return false;
            return SavePendingControl(conn, tx, chatId, targetId, author, kind, body, order, mutationId, createdAt);
        }
        if (targetChat != chatId || unavailable || targetType is not ("text" or "attachment") ||
            kind != ApplicationEventKind.Reaction && !targetAuthor!.AsSpan().SequenceEqual(author) ||
            kind == ApplicationEventKind.EditMessage && targetType != "text") return false;

        if (kind == ApplicationEventKind.Reaction)
            return ApplyReactionInTx(conn, tx, chatId, targetId, author, body, order, mutationId);

        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$target", targetId);
        cmd.Parameters.AddWithValue("$body", body);
        cmd.Parameters.AddWithValue("$order", order);
        cmd.Parameters.AddWithValue("$mutation", mutationId);
        cmd.Parameters.AddWithValue("$created", createdAt);
        cmd.CommandText = kind == ApplicationEventKind.EditMessage ? """
            UPDATE events SET body_text=$body,edited_at=$created,edit_order=$order,edit_mutation_id=$mutation
            WHERE event_id=$target AND (edit_order IS NULL OR $order>edit_order OR
                ($order=edit_order AND $mutation>edit_mutation_id COLLATE BINARY));
            """ : """
            UPDATE events SET is_withdrawn=1,body_text='',edited_at=$created,is_unread=0 WHERE event_id=$target;
            """;
        bool applied = cmd.ExecuteNonQuery() == 1;
        if (applied && kind == ApplicationEventKind.WithdrawMessage)
        {
            cmd.CommandText = "DELETE FROM event_reactions WHERE event_id=$target;";
            cmd.ExecuteNonQuery();
            cmd.CommandText = """
                UPDATE pending_text_sends SET delivery_state=$failed, reason=$reason
                WHERE chat_id=$chat AND reply_to_id=$target AND delivery_state<>$failed;
                """;
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
            cmd.Parameters.AddWithValue("$reason", ReplyTargetUnavailableMessage);
            cmd.ExecuteNonQuery();
        }
        return applied;
    }

    private static bool SavePendingControl(SqliteConnection conn, SqliteTransaction tx, string chatId, string targetId,
        byte[] author, ApplicationEventKind kind, string body, long order, string mutationId, long createdAt)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM pending_message_controls WHERE chat_id=$chat AND target_id=$target
                AND author_id=$author AND kind=$kind), COUNT(*), COALESCE(SUM(chat_id=$chat),0)
            FROM pending_message_controls;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$target", targetId);
        cmd.Parameters.AddWithValue("$author", author);
        cmd.Parameters.AddWithValue("$kind", (int)kind);
        using (var row = cmd.ExecuteReader())
        {
            if (!row.Read()) throw new InvalidDataException("Could not check pending message controls.");
            if (row.GetInt32(0) == 0 && (row.GetInt32(1) >= MaxPendingControls || row.GetInt32(2) >= MaxPendingControlsPerChat))
                throw new InvalidOperationException(PendingControlsFullMessage);
        }
        cmd.CommandText = """
            INSERT INTO pending_message_controls VALUES($chat,$target,$author,$kind,$body,$order,$mutation,$created)
            ON CONFLICT(chat_id,target_id,author_id,kind) DO UPDATE SET
                body_text=excluded.body_text,control_order=excluded.control_order,
                mutation_id=excluded.mutation_id,created_at=excluded.created_at
            WHERE excluded.control_order>pending_message_controls.control_order OR
                (excluded.control_order=pending_message_controls.control_order AND excluded.mutation_id>pending_message_controls.mutation_id COLLATE BINARY);
            """;
        cmd.Parameters.AddWithValue("$body", body);
        cmd.Parameters.AddWithValue("$order", order);
        cmd.Parameters.AddWithValue("$mutation", mutationId);
        cmd.Parameters.AddWithValue("$created", createdAt);
        cmd.ExecuteNonQuery();
        return true;
    }

    // Mirrors the capacity rule in SavePendingControl for the sender-side
    // deferred-reaction path, which maps a full queue to a Failed outcome
    // instead of the throw used inside a write transaction.
    internal bool HasPendingReactionControlCapacity(string chatId, string targetId, byte[] authorAccountId) =>
        RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT EXISTS(SELECT 1 FROM pending_message_controls WHERE chat_id=$chat AND target_id=$target
                    AND author_id=$author AND kind=$kind), COUNT(*), COALESCE(SUM(chat_id=$chat),0)
                FROM pending_message_controls;
                """;
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$target", targetId);
            cmd.Parameters.AddWithValue("$author", authorAccountId);
            cmd.Parameters.AddWithValue("$kind", (int)ApplicationEventKind.Reaction);
            using var row = cmd.ExecuteReader();
            return row.Read() && (row.GetInt32(0) != 0 ||
                (row.GetInt32(1) < MaxPendingControls && row.GetInt32(2) < MaxPendingControlsPerChat));
        });

    internal static void ResolvePendingControlsInTx(SqliteConnection conn, SqliteTransaction tx, string chatId, string targetId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT author_id,kind,body_text,control_order,mutation_id,created_at FROM pending_message_controls
            WHERE chat_id=$chat AND target_id=$target ORDER BY CASE kind WHEN 3 THEN 0 ELSE 1 END;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$target", targetId);
        var pending = new List<(byte[] Author, ApplicationEventKind Kind, string Body, long Order, string Mutation, long Created)>();
        using (var rows = cmd.ExecuteReader())
            while (rows.Read()) pending.Add(((byte[])rows[0], (ApplicationEventKind)rows.GetInt32(1), rows.GetString(2),
                rows.GetInt64(3), rows.GetString(4), rows.GetInt64(5)));
        if (pending.Count == 0) return;
        cmd.CommandText = "DELETE FROM pending_message_controls WHERE chat_id=$chat AND target_id=$target;";
        cmd.ExecuteNonQuery();
        foreach (var p in pending)
            ApplyMessageControlInTx(conn, tx, chatId, targetId, p.Author, p.Kind, p.Body, p.Order, p.Mutation, p.Created, false);
    }
}
