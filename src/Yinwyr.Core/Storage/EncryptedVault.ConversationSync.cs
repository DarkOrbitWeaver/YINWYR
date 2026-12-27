using Microsoft.Data.Sqlite;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    private const int ReadBatchSize = 64;
    private const int MaxPendingOwnerReads = 8192;
    private const int MaxPendingOwnerPreferences = 1024;
    private const long OwnerReadLifetime = 7 * 24 * 3600;

    private static bool IsSyncChat(string? chatId) =>
        chatId is { Length: 64 } && chatId.All(c => c is >= '0' and <= '9' or >= 'A' and <= 'F');

    internal static void ValidateConversationSync(AuthenticatedAppEvent change)
    {
        if (!IsSyncChat(change.TargetEventId) || change.BodyText.Length != 0 ||
            change.ExpiresAtUnixSeconds is not null || change.BinaryPayload is not { } payload)
            throw new InvalidDataException("Invalid conversation sync event.");

        if (change.Kind == ApplicationEventKind.ConversationPreference)
        {
            if (payload.Length != 2 || payload[0] > 1 || payload[1] > (payload[0] == 0 ? 2 : 1) ||
                change.LogicalSequence is < 1 or > 9_007_199_254_740_991)
                throw new InvalidDataException("Invalid conversation preference.");
        }
        else
        {
            if (change.LogicalSequence != 0) throw new InvalidDataException("Invalid read sync sequence.");
            ReadOwnerReadIds(payload);
        }
    }

    private static string[] ReadOwnerReadIds(byte[] payload)
    {
        var reader = new CborCanonicalReader(payload);
        var ids = new string[reader.ReadArrayHeader(ReadBatchSize)];
        if (ids.Length == 0) throw new InvalidDataException("Empty read sync event.");
        for (int i = 0; i < ids.Length; i++)
        {
            ids[i] = reader.ReadText(128);
            if (string.IsNullOrEmpty(ids[i])) throw new InvalidDataException("Invalid read message ID.");
        }
        reader.EnsureConsumed();
        return ids;
    }

    private static byte[]? ReadConversationSyncOwner(SqliteConnection conn, SqliteTransaction tx,
        string chatId, bool needsSibling = true)
    {
        if (!IsSyncChat(chatId)) return null;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT a.own_device_id FROM account_meta a JOIN conversations c ON c.chat_id=$chat
            WHERE a.id=1 AND a.is_retired=0 AND a.is_frozen=0 AND c.is_hidden_local=0
                AND c.conversation_kind IN (0,2)
                AND ($needsSibling=0 OR EXISTS(SELECT 1 FROM devices d WHERE d.device_id<>a.own_device_id AND d.pending_removal=0));
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$needsSibling", needsSibling);
        return cmd.ExecuteScalar() as byte[];
    }

    private static void QueueConversationPreferences(SqliteConnection conn, SqliteTransaction tx,
        ConversationEntry previous, ConversationEntry next)
    {
        byte[]? owner = ReadConversationSyncOwner(conn, tx, next.Id, needsSibling: false);
        if (owner is null) return;
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (previous.IsPinned != next.IsPinned || previous.IsArchived != next.IsArchived)
        {
            byte placement = next.IsArchived ? (byte)2 : next.IsPinned ? (byte)1 : (byte)0;
            QueueConversationPreference(conn, tx, owner, next.Id, 0, placement, now);
        }
        if (previous.IsMuted != next.IsMuted)
            QueueConversationPreference(conn, tx, owner, next.Id, 1, next.IsMuted ? (byte)1 : (byte)0, now);
    }

    private static void QueueConversationPreference(SqliteConnection conn, SqliteTransaction tx,
        byte[] owner, string chatId, byte field, byte value, long now)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT COALESCE((SELECT revision FROM owner_conversation_preferences WHERE chat_id=$chat AND field=$field),0)+1;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$field", field);
        long revision = Convert.ToInt64(cmd.ExecuteScalar());
        string eventId = NewLocalEventId();
        StoreConversationPreference(conn, tx, chatId, field, value, revision, eventId);
        QueueOwnerSyncInTx(conn, tx, owner, eventId, ApplicationEventKind.ConversationPreference,
            "", chatId, revision, now, [field, value]);
    }

    private static bool StoreConversationPreference(SqliteConnection conn, SqliteTransaction tx,
        string chatId, byte field, byte value, long revision, string eventId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO owner_conversation_preferences VALUES($chat,$field,$value,$revision,$id)
            ON CONFLICT(chat_id,field) DO UPDATE SET value=excluded.value, revision=excluded.revision, event_id=excluded.event_id
            WHERE excluded.revision>revision OR (excluded.revision=revision AND excluded.event_id>event_id COLLATE BINARY);
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$field", field);
        cmd.Parameters.AddWithValue("$value", value);
        cmd.Parameters.AddWithValue("$revision", revision);
        cmd.Parameters.AddWithValue("$id", eventId);
        return cmd.ExecuteNonQuery() == 1;
    }

    private static void ApplyConversationPreference(SqliteConnection conn, SqliteTransaction tx,
        AuthenticatedAppEvent change, string chatId, byte field, byte value)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$field", field);
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM conversations WHERE chat_id=$chat AND conversation_kind IN (0,2))
                OR EXISTS(SELECT 1 FROM owner_conversation_preferences WHERE chat_id=$chat AND field=$field)
                OR (SELECT COUNT(*) FROM owner_conversation_preferences p
                    WHERE NOT EXISTS(SELECT 1 FROM conversations c WHERE c.chat_id=p.chat_id)) < $max;
            """;
        cmd.Parameters.AddWithValue("$max", MaxPendingOwnerPreferences);
        if (Convert.ToInt64(cmd.ExecuteScalar()) == 0 ||
            !StoreConversationPreference(conn, tx, chatId, field, value, change.LogicalSequence, change.EventId))
            return;

        cmd.CommandText = field == 0
            ? """
                UPDATE conversations SET is_pinned=($value=1), is_archived=($value=2)
                WHERE chat_id=$chat AND conversation_kind IN (0,2) AND is_hidden_local=0
                    AND NOT EXISTS(SELECT 1 FROM contacts WHERE account_id=conversations.peer_account_id
                                   AND trust_state=$identityChanged);
                """
            : "UPDATE conversations SET is_muted=$value WHERE chat_id=$chat AND conversation_kind IN (0,2) AND is_hidden_local=0;";
        cmd.Parameters.AddWithValue("$value", value);
        if (field == 0) cmd.Parameters.AddWithValue("$identityChanged", (int)FriendTrustState.IdentityChanged);
        cmd.ExecuteNonQuery();
    }

    private static void QueueConversationRead(SqliteConnection conn, SqliteTransaction tx,
        string chatId, byte[] owner, IReadOnlyList<string> ids)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (string[] batch in ids.Chunk(ReadBatchSize))
        {
            using var writer = new CborCanonicalWriter();
            writer.WriteArrayHeader(batch.Length);
            foreach (string id in batch) writer.WriteText(id);
            QueueOwnerSyncInTx(conn, tx, owner, NewLocalEventId(), ApplicationEventKind.ConversationRead,
                "", chatId, 0, now, writer.ToArray());
        }
    }

    private static int MarkReadAndQueue(SqliteConnection conn, SqliteTransaction tx, SqliteCommand update,
        string chatId, byte[]? owner)
    {
        if (owner is null) return update.ExecuteNonQuery();

        update.CommandText = update.CommandText.TrimEnd(';') + " RETURNING event_id,event_type,expires_at;";
        var shareable = new List<string>();
        int changed = 0;
        using (var reader = update.ExecuteReader())
        {
            while (reader.Read())
            {
                changed++;
                if (reader.IsDBNull(2) && reader.GetString(1) is "text" or "attachment")
                    shareable.Add(reader.GetString(0));
            }
        }
        QueueConversationRead(conn, tx, chatId, owner, shareable);
        return changed;
    }

    private static void ApplyConversationRead(SqliteConnection conn, SqliteTransaction tx,
        string chatId, byte[] payload, long now)
    {
        string[] ids = ReadOwnerReadIds(payload);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM owner_read_markers WHERE expires_at<=$now;";
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$expiry", checked(now + OwnerReadLifetime));
        cmd.Parameters.AddWithValue("$max", MaxPendingOwnerReads);
        var eventId = cmd.Parameters.AddWithValue("$id", "");
        foreach (string id in ids)
        {
            eventId.Value = id;
            cmd.CommandText = """
                UPDATE events SET is_unread=0 WHERE chat_id=$chat AND event_id=$id AND is_unread=1
                    AND event_type IN ('text','attachment') AND expires_at IS NULL;
                INSERT OR IGNORE INTO owner_read_markers
                SELECT $chat,$id,$expiry WHERE NOT EXISTS(SELECT 1 FROM events WHERE event_id=$id)
                    AND (SELECT COUNT(*) FROM owner_read_markers)<$max;
                """;
            cmd.ExecuteNonQuery();
        }
    }
}
