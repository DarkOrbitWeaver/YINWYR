using Microsoft.Data.Sqlite;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    internal void BindDraftAlbum(string chatId, byte[] group, IReadOnlyList<Guid> selected)
    {
        if (selected.Count is < 2 or > AttachmentDraft.MaxFiles || selected.Distinct().Count() != selected.Count)
            throw new ArgumentException("Invalid selection.", nameof(selected));
        RunWriteTransaction((conn, tx) =>
        {
            var drafts = ReadAttachmentDraftRows(conn, chatId, tx, group).Select(row => row.Draft).ToDictionary(draft => draft.Id);
            if (selected.Any(id => !drafts.ContainsKey(id))) throw new InvalidOperationException("The attachment selection changed.");
            var media = selected.Select(id => drafts[id]).Where(draft => draft.Album is null &&
                draft.Info.Kind is AttachmentKind.Image or AttachmentKind.Video).ToArray();
            if (media.Length < 2) return;

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE staged_attachments SET album_id=$album,album_index=$index,album_count=$count
                WHERE id=$id AND group_id=$group AND album_id IS NULL;
                """;
            cmd.Parameters.AddWithValue("$album", Guid.NewGuid().ToByteArray());
            cmd.Parameters.AddWithValue("$count", media.Length);
            cmd.Parameters.AddWithValue("$group", group);
            var index = cmd.Parameters.AddWithValue("$index", 0);
            var id = cmd.Parameters.AddWithValue("$id", Array.Empty<byte>());
            for (int i = 0; i < media.Length; i++)
            {
                index.Value = i;
                id.Value = media[i].Id.ToByteArray();
                if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("The attachment selection changed.");
            }
        });
    }

    private static AttachmentAlbumItem? ReadAlbumItem(SqliteDataReader rows, int firstColumn)
    {
        if (rows.IsDBNull(firstColumn)) return null;
        var result = new AttachmentAlbumItem(new Guid((byte[])rows[firstColumn]),
            rows.GetInt32(firstColumn + 1), rows.GetInt32(firstColumn + 2));
        result.Validate();
        return result;
    }

    // Album membership comes from the authenticated manifest. Conflicting positions
    // cannot hide another message or merge media from a different sending device.
    private static bool HasAlbumConflict(SqliteConnection conn, SqliteTransaction tx, string eventId, AttachmentAlbumItem album)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM message_attachments a
            JOIN events prior ON prior.event_id=a.event_id
            JOIN events incoming ON incoming.event_id=$event AND incoming.chat_id=prior.chat_id
                AND incoming.author_device_id=prior.author_device_id AND incoming.author_account_id=prior.author_account_id
            WHERE a.album_id=$album AND (a.album_index=$index OR a.album_count<>$count) LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$event", eventId);
        cmd.Parameters.AddWithValue("$album", album.Id.ToByteArray());
        cmd.Parameters.AddWithValue("$index", album.Index);
        cmd.Parameters.AddWithValue("$count", album.Count);
        return cmd.ExecuteScalar() is not null;
    }
}
