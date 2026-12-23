namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    // The service drops a finished upload after this long (deliverySeconds in attachments.ts).
    private const long UploadLifetimeSeconds = 7 * 24 * 3600;

    public MessageDetails? ReadMessageDetails(string chatId, string eventId, long now) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT CASE WHEN e.author_account_id=a.account_id THEN COALESCE(a.display_name,'You')
                        ELSE COALESCE(n.alias,p.display_name,substr(hex(e.author_account_id),1,8)) END AS author,
                COALESCE(e.author_account_id=a.account_id,0) AS is_own,e.created_at,e.edited_at,e.expires_at,
                e.is_withdrawn,e.delivery_state,e.event_type,c.conversation_kind,f.upload_deleted,
                COALESCE(e.author_device_id=a.own_device_id,0)
            FROM events e JOIN conversations c ON c.chat_id=e.chat_id
                LEFT JOIN account_meta a ON a.id=1 LEFT JOIN contacts p ON p.account_id=e.author_account_id
                LEFT JOIN contact_aliases n ON n.account_id=e.author_account_id
                LEFT JOIN message_attachments f ON f.event_id=e.event_id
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
        var delivery = (MessageDeliveryState)row.GetInt32(6);
        var upload = isSavedConversation || row.IsDBNull(9) || !row.GetBoolean(1) || !row.GetBoolean(10) ? UploadState.None
            : row.GetBoolean(9) ? UploadState.Deleted
            : delivery is MessageDeliveryState.Sent or MessageDeliveryState.Delivered && now - row.GetInt64(2) < UploadLifetimeSeconds
                ? UploadState.Available : UploadState.None;
        return new MessageDetails(row.GetString(0), row.GetBoolean(1), row.GetInt64(2),
            row.IsDBNull(3) ? null : row.GetInt64(3), expires, withdrawn, delivery, canSave, upload);
    });

    internal void MarkUploadDeleted(string eventId) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE message_attachments SET upload_deleted=1 WHERE event_id=$event;";
        cmd.Parameters.AddWithValue("$event", eventId);
        cmd.ExecuteNonQuery();
    });
}
