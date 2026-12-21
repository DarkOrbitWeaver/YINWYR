using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Storage;

public enum DocumentTaskKind
{
    Attachment,
    Sticker,
    Export
}

public sealed record PendingDocumentTask(Guid Id, DocumentTaskKind Kind, string? ChatId, string? EventId, long ExpiresAt);

public sealed partial class EncryptedVault
{
    private const int DocumentTaskLifetimeSeconds = 180;

    public PendingDocumentTask BeginDocumentTask(DocumentTaskKind kind, string? chatId = null, string? eventId = null)
    {
        ValidateDocumentTask(kind, chatId, eventId);
        var task = new PendingDocumentTask(Guid.NewGuid(), kind, chatId, eventId,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds() + DocumentTaskLifetimeSeconds);
        RunWriteTransaction((conn, tx) =>
        {
            RequireDocumentTarget(conn, tx, task);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO pending_document_task(slot,id,kind,chat_id,event_id,expires_at)
                VALUES(1,$id,$kind,$chat,$event,$expiry);
                """;
            cmd.Parameters.AddWithValue("$id", task.Id.ToByteArray());
            cmd.Parameters.AddWithValue("$kind", (int)kind);
            cmd.Parameters.AddWithValue("$chat", (object?)chatId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$event", (object?)eventId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$expiry", task.ExpiresAt);
            cmd.ExecuteNonQuery();
        });
        return task;
    }

    public PendingDocumentTask? ReadDocumentTask(Guid id, DocumentTaskKind kind) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT kind,chat_id,event_id,expires_at FROM pending_document_task WHERE slot=1 AND id=$id;";
        cmd.Parameters.AddWithValue("$id", id.ToByteArray());
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        var task = new PendingDocumentTask(id, (DocumentTaskKind)reader.GetInt32(0),
            reader.IsDBNull(1) ? null : reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.GetInt64(3));
        reader.Close();
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (task.Kind != kind || task.ExpiresAt <= now || task.ExpiresAt > now + DocumentTaskLifetimeSeconds) return null;
        ValidateDocumentTask(task.Kind, task.ChatId, task.EventId);
        RequireDocumentTarget(conn, null, task);
        return task;
    });

    public bool IsAttachmentExportable(string chatId, string eventId)
    {
        ValidateDocumentTask(DocumentTaskKind.Export, chatId, eventId);
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT 1 FROM message_attachments a JOIN events e ON e.event_id=a.event_id
                JOIN conversations c ON c.chat_id=e.chat_id
                WHERE e.chat_id=$chat AND e.event_id=$event AND c.is_hidden_local=0
                AND e.event_type='attachment' AND e.is_withdrawn=0 AND e.is_deleted_local=0 AND e.expires_at IS NULL
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$event", eventId);
            return cmd.ExecuteScalar() is not null;
        });
    }

    // A new process must never recreate an SFrame sender for the same call context:
    // its memory-only counter would restart at zero under the identical key.
    public void ClaimCallMediaKeyContext(byte[] callId, byte[] groupId, ulong epoch, Yinwyr.Core.Calls.CallTrackKind track,
        byte[] senderDeviceId, long nowUnixSeconds)
    {
        if (callId.Length != 32 || groupId.Length != 32 || senderDeviceId.Length != 16)
            throw new ArgumentException("Invalid call media context.");
        if (epoch > long.MaxValue) throw new ArgumentOutOfRangeException(nameof(epoch));
        RunWriteTransaction((conn, tx) =>
        {
            // Server calls live 4 hours and pending invitations 2 minutes; a 7-day
            // claim cannot reopen a still-usable call context.
            using var purge = conn.CreateCommand();
            purge.Transaction = tx;
            purge.CommandText = "DELETE FROM call_media_key_contexts WHERE claimed_at < $cutoff;";
            purge.Parameters.AddWithValue("$cutoff", nowUnixSeconds - 7L * 24 * 3600);
            purge.ExecuteNonQuery();
            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT OR IGNORE INTO call_media_key_contexts
                    (call_id, group_id, epoch, track, sender_device_id, claimed_at)
                VALUES($call, $group, $epoch, $track, $device, $now);
                """;
            insert.Parameters.AddWithValue("$call", callId);
            insert.Parameters.AddWithValue("$group", groupId);
            insert.Parameters.AddWithValue("$epoch", (long)epoch);
            insert.Parameters.AddWithValue("$track", (int)track);
            insert.Parameters.AddWithValue("$device", senderDeviceId);
            insert.Parameters.AddWithValue("$now", nowUnixSeconds);
            if (insert.ExecuteNonQuery() != 1)
                throw new CryptographicException("Call media continuity was lost; rebuild the call.");
        });
    }

    public void EndDocumentTask(Guid id) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM pending_document_task WHERE slot=1 AND id=$id;";
        cmd.Parameters.AddWithValue("$id", id.ToByteArray());
        cmd.ExecuteNonQuery();
    });

    private static void ValidateDocumentTask(DocumentTaskKind kind, string? chatId, string? eventId)
    {
        if (!Enum.IsDefined(kind) ||
            (kind == DocumentTaskKind.Sticker && (chatId is not null || eventId is not null)) ||
            (kind != DocumentTaskKind.Sticker && (chatId is null || chatId.Length != 64 || !chatId.All(Uri.IsHexDigit))) ||
            (kind != DocumentTaskKind.Export && eventId is not null) ||
            (kind == DocumentTaskKind.Export && (string.IsNullOrWhiteSpace(eventId) ||
                System.Text.Encoding.UTF8.GetByteCount(eventId) > 128 || eventId.Any(char.IsControl))))
            throw new ArgumentException("Invalid document task.");
    }

    private static void RequireDocumentTarget(SqliteConnection conn, SqliteTransaction? tx, PendingDocumentTask task)
    {
        if (task.Kind == DocumentTaskKind.Sticker) return;
        if (task.Kind == DocumentTaskKind.Attachment)
        {
            var drafts = ReadAttachmentDraftRows(conn, task.ChatId, tx);
            if (drafts.Count >= AttachmentDraft.MaxFiles || drafts.Any(row => !row.Draft.IsRegularFile))
                throw new InvalidOperationException("This conversation cannot take more files.");
        }
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = task.Kind == DocumentTaskKind.Attachment
            ? """
                SELECT 1 FROM conversations c WHERE c.chat_id=$chat AND c.is_hidden_local=0;
                """
            : """
                SELECT 1 FROM message_attachments a JOIN events e ON e.event_id=a.event_id
                JOIN conversations c ON c.chat_id=e.chat_id
                WHERE e.chat_id=$chat AND e.event_id=$event AND c.is_hidden_local=0
                AND e.event_type='attachment' AND e.is_withdrawn=0 AND e.is_deleted_local=0 AND e.expires_at IS NULL;
                """;
        cmd.Parameters.AddWithValue("$chat", task.ChatId!);
        if (task.Kind == DocumentTaskKind.Export)
        {
            cmd.Parameters.AddWithValue("$event", task.EventId!);
        }
        if (cmd.ExecuteScalar() is null) throw new InvalidOperationException("The document task target changed.");
    }
}
