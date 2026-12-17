using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Storage;

public sealed record SharedAttachmentAlbum(int ExpectedCount, IReadOnlyList<SharedAttachmentEntry> Items);

public sealed partial class EncryptedVault
{
    public SharedAttachmentAlbum? ReadSharedAttachmentAlbum(string chatId, string eventId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT e.event_id,a.file_name,a.file_kind,a.byte_count,e.created_at,a.album_count
            FROM events anchor
            JOIN conversations c ON c.chat_id=anchor.chat_id AND c.is_hidden_local=0
            JOIN message_attachments target ON target.event_id=anchor.event_id
            JOIN message_attachments a ON a.album_id=target.album_id AND a.album_count=target.album_count
            JOIN events e ON e.event_id=a.event_id AND e.chat_id=anchor.chat_id
                AND e.author_account_id=anchor.author_account_id AND e.author_device_id=anchor.author_device_id
            WHERE anchor.event_id=$event AND anchor.chat_id=$chat
                AND anchor.is_withdrawn=0 AND anchor.is_deleted_local=0 AND anchor.expires_at IS NULL
                AND e.is_withdrawn=0 AND e.is_deleted_local=0 AND e.expires_at IS NULL
            ORDER BY a.album_index LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$event", eventId);
        cmd.Parameters.AddWithValue("$limit", AttachmentDraft.MaxFiles);
        using var rows = cmd.ExecuteReader();
        var items = new List<SharedAttachmentEntry>();
        int expected = 0;
        while (rows.Read())
        {
            var info = new AttachmentInfo(rows.GetString(1), (AttachmentKind)rows.GetInt32(2), rows.GetInt32(3));
            AttachmentManifest.ValidateInfo(info);
            if (info.Kind is not (AttachmentKind.Image or AttachmentKind.Video))
                throw new InvalidDataException("Invalid album media.");
            expected = rows.GetInt32(5);
            items.Add(new SharedAttachmentEntry(rows.GetString(0), info, rows.GetInt64(4)));
        }
        return items.Count == 0 ? null : new SharedAttachmentAlbum(expected, items);
    });

    public IReadOnlyList<SharedAttachmentEntry> ReadSharedAttachments(string chatId, SharedAttachmentFilter filter, int offset, int count)
    {
        if (!Enum.IsDefined(filter) || offset < 0 || count is < 1 or > 51) throw new ArgumentOutOfRangeException();
        string kinds = filter switch
        {
            SharedAttachmentFilter.Media => " AND a.file_kind IN (1,2)",
            SharedAttachmentFilter.Files => " AND a.file_kind IN (0,5)",
            SharedAttachmentFilter.Audio => " AND a.file_kind IN (3,4)",
            _ => ""
        };
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT e.event_id,a.file_name,a.file_kind,a.byte_count,e.created_at
                FROM message_attachments a JOIN events e ON e.event_id=a.event_id JOIN conversations c ON c.chat_id=e.chat_id
                WHERE e.chat_id=$chat AND e.is_withdrawn=0 AND e.is_deleted_local=0 AND c.is_hidden_local=0
                """ + kinds + " ORDER BY e.created_at DESC,e.logical_seq DESC,e.event_id DESC LIMIT $count OFFSET $offset;";
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$count", count);
            cmd.Parameters.AddWithValue("$offset", offset);
            using var reader = cmd.ExecuteReader();
            var result = new List<SharedAttachmentEntry>();
            while (reader.Read())
            {
                var info = new AttachmentInfo(reader.GetString(1), (AttachmentKind)reader.GetInt32(2), reader.GetInt32(3));
                AttachmentManifest.ValidateInfo(info);
                result.Add(new SharedAttachmentEntry(reader.GetString(0), info, reader.GetInt64(4)));
            }
            return result;
        });
    }

    public AttachmentInfo? ReadSharedAttachmentInfo(string chatId, string eventId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT a.file_name,a.file_kind,a.byte_count FROM message_attachments a JOIN events e ON e.event_id=a.event_id
                JOIN conversations c ON c.chat_id=e.chat_id WHERE e.chat_id=$chat AND e.event_id=$event
                AND e.is_withdrawn=0 AND e.is_deleted_local=0 AND c.is_hidden_local=0;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$event", eventId);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        var info = new AttachmentInfo(reader.GetString(0), (AttachmentKind)reader.GetInt32(1), reader.GetInt32(2));
        AttachmentManifest.ValidateInfo(info);
        return info;
    });
}
