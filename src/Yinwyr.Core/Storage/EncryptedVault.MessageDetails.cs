namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    public MessageDetails? ReadMessageDetails(string chatId, string eventId, long now) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT CASE WHEN e.author_account_id=a.account_id THEN COALESCE(a.display_name,'You')
                        ELSE COALESCE(n.alias,p.display_name,substr(hex(e.author_account_id),1,8)) END AS author,
                COALESCE(e.author_account_id=a.account_id,0) AS is_own,e.created_at,e.edited_at,e.expires_at,
                e.is_withdrawn,e.delivery_state,e.event_type,c.conversation_kind
            FROM events e JOIN conversations c ON c.chat_id=e.chat_id
                LEFT JOIN account_meta a ON a.id=1 LEFT JOIN contacts p ON p.account_id=e.author_account_id
                LEFT JOIN contact_aliases n ON n.account_id=e.author_account_id
            WHERE e.chat_id=$chat AND e.event_id=$event AND e.is_deleted_local=0 AND c.is_hidden_local=0
                AND e.event_type NOT IN ('receipt','control') AND (e.expires_at IS NULL OR e.expires_at>$now);
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$event", eventId);
        cmd.Parameters.AddWithValue("$now", now);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return null;
        bool withdrawn = row.GetBoolean(5);
        long? expires = row.IsDBNull(4) ? null : row.GetInt64(4);
        bool isSavedConversation = (ConversationKind)row.GetInt32(8) == ConversationKind.SavedMessages;
        bool canSave = !isSavedConversation && !withdrawn && expires is null &&
            row.GetString(7) is "text" or "attachment";
        return new MessageDetails(row.GetString(0), row.GetBoolean(1), row.GetInt64(2),
            row.IsDBNull(3) ? null : row.GetInt64(3), expires, withdrawn, (MessageDeliveryState)row.GetInt32(6),
            canSave);
    });
}
