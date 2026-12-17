using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Messaging;
using static Yinwyr.Core.Messaging.AttachmentManifest;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    private const int MaxStagedAttachmentBytes = 16 * 1024 * 1024;
    private const int MaxStagedAttachments = 32;
    private static readonly UTF8Encoding AttachmentUtf8 = new(false, true);

    internal Guid StageTextAttachment(ReadOnlySpan<byte> groupId, string text, CancellationToken ct = default)
    {
        ValidateAttachmentTarget(groupId);
        ct.ThrowIfCancellationRequested();
        if (text.Length > MaxBytes)
            throw new ArgumentException("This draft exceeds the attachment size limit.", nameof(text));
        int totalBytes = AttachmentUtf8.GetByteCount(text);
        if (totalBytes is <= AuthenticatedAppEvent.MaxBodyUtf8Bytes or > MaxBytes)
            throw new ArgumentException("Only drafts between the message and attachment size limits can become text files.", nameof(text));

        byte[] group = groupId.ToArray();
        var id = Guid.NewGuid();
        byte[] idBytes = id.ToByteArray();
        int count = ChunkCount(totalBytes);
        RunWriteTransaction((conn, tx) =>
        {
            using var quota = conn.CreateCommand();
            quota.Transaction = tx;
            quota.CommandText = """
                SELECT COUNT(*) < $count AND COALESCE(SUM(byte_count), 0) <= $remaining
                FROM staged_attachments;
                """;
            quota.Parameters.AddWithValue("$count", MaxStagedAttachments);
            quota.Parameters.AddWithValue("$remaining", MaxStagedAttachmentBytes - totalBytes);
            if (Convert.ToInt64(quota.ExecuteScalar()) != 1)
                throw new InvalidOperationException("There is no room for another staged attachment.");

            using var insert = conn.CreateCommand();
            insert.Transaction = tx;
            insert.CommandText = "INSERT INTO staged_attachments VALUES($id, $group, $size);";
            insert.Parameters.AddWithValue("$id", idBytes);
            insert.Parameters.AddWithValue("$group", group);
            insert.Parameters.AddWithValue("$size", totalBytes);
            insert.ExecuteNonQuery();

            using var chunk = conn.CreateCommand();
            chunk.Transaction = tx;
            chunk.CommandText = """
                INSERT INTO staged_attachment_chunks(attachment_id, chunk_index, key, nonce, digest, ciphertext)
                VALUES($id, $index, $key, $nonce, $digest, $bytes);
                """;
            chunk.Parameters.AddWithValue("$id", idBytes);
            var indexParam = chunk.Parameters.AddWithValue("$index", 0);
            var keyParam = chunk.Parameters.AddWithValue("$key", Array.Empty<byte>());
            var nonceParam = chunk.Parameters.AddWithValue("$nonce", Array.Empty<byte>());
            var digestParam = chunk.Parameters.AddWithValue("$digest", Array.Empty<byte>());
            var ciphertextParam = chunk.Parameters.AddWithValue("$bytes", Array.Empty<byte>());

            byte[] plaintext = AttachmentUtf8.GetBytes(text);
            try
            {
                for (int index = 0, offset = 0; index < count; index++)
                {
                    ct.ThrowIfCancellationRequested();
                    int length = Math.Min(ChunkBytes, totalBytes - offset);
                    byte[] key = RandomNumberGenerator.GetBytes(32);
                    try
                    {
                        byte[] nonce = RandomNumberGenerator.GetBytes(12);
                        byte[] ciphertext = new byte[length + TagBytes];
                        using var aes = new AesGcm(key, TagBytes);
                        aes.Encrypt(nonce, plaintext.AsSpan(offset, length), ciphertext.AsSpan(0, length),
                            ciphertext.AsSpan(length), ChunkAad(group, idBytes, totalBytes, index, count));
                        indexParam.Value = index;
                        keyParam.Value = key;
                        nonceParam.Value = nonce;
                        digestParam.Value = SHA384.HashData(ciphertext);
                        ciphertextParam.Value = ciphertext;
                        chunk.ExecuteNonQuery();
                    }
                    finally { CryptographicOperations.ZeroMemory(key); }
                    offset += length;
                }
                ct.ThrowIfCancellationRequested();
            }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        });
        return id;
    }

    // The caller owns the returned plaintext. Nothing is released until every chunk verifies.
    internal byte[] ReadStagedAttachment(ReadOnlySpan<byte> groupId, Guid id, CancellationToken ct = default)
    {
        using var attachment = ReadStagedAttachmentForTransfer(groupId, id, ct);
        return AttachmentManifest.Open(attachment.Manifest, groupId, attachment.Ciphertext, ct);
    }

    internal StagedAttachment ReadStagedAttachmentForTransfer(ReadOnlySpan<byte> groupId, Guid id, CancellationToken ct = default)
    {
        ValidateAttachmentTarget(groupId);
        byte[] group = groupId.ToArray();
        byte[] idBytes = id.ToByteArray();
        return RunRead(conn =>
        {
            ct.ThrowIfCancellationRequested();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT a.byte_count, c.chunk_index, length(c.ciphertext), c.digest, c.ciphertext, c.nonce, c.key
                FROM staged_attachments a LEFT JOIN staged_attachment_chunks c ON c.attachment_id = a.id
                WHERE a.id = $id AND a.group_id = $group
                ORDER BY c.chunk_index;
                """;
            cmd.Parameters.AddWithValue("$id", idBytes);
            cmd.Parameters.AddWithValue("$group", group);
            using var rows = cmd.ExecuteReader();
            if (!rows.Read()) throw new InvalidOperationException("The staged attachment is unavailable for this chat.");
            int totalBytes = rows.GetInt32(0);
            if (totalBytes is <= AuthenticatedAppEvent.MaxBodyUtf8Bytes or > MaxBytes)
                throw new InvalidDataException("Invalid staged attachment size.");
            int count = ChunkCount(totalBytes);
            byte[][] chunks = new byte[count][];
            // Preallocate so resizing never leaves an obsolete buffer containing chunk keys.
            using var writer = new CborCanonicalWriter(MaxEncodedBytes);
            WriteHeader(writer, group, idBytes, totalBytes);
            int offset = 0;
            int index = 0;
            do
            {
                ct.ThrowIfCancellationRequested();
                int length = Math.Min(ChunkBytes, totalBytes - offset);
                if (index >= count || rows.IsDBNull(1) || rows.GetInt32(1) != index ||
                    rows.GetInt64(2) != length + TagBytes)
                    throw new InvalidDataException("Invalid staged attachment chunk.");

                byte[] ciphertext = (byte[])rows[4];
                byte[] digest = (byte[])rows[3];
                if (!CryptographicOperations.FixedTimeEquals(SHA384.HashData(ciphertext), digest))
                    throw new CryptographicException("Staged attachment digest mismatch.");
                byte[] key = (byte[])rows[6];
                try { WriteChunk(writer, (byte[])rows[5], digest, key); }
                finally { CryptographicOperations.ZeroMemory(key); }
                chunks[index++] = ciphertext;
                offset += length;
            } while (rows.Read());

            ct.ThrowIfCancellationRequested();
            if (index != count || offset != totalBytes)
                throw new InvalidDataException("The staged attachment is incomplete.");
            return new StagedAttachment(writer.ToArray(), chunks);
        });
    }

    internal bool DiscardStagedAttachment(ReadOnlySpan<byte> groupId, Guid id)
    {
        ValidateAttachmentTarget(groupId);
        byte[] group = groupId.ToArray();
        return RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM staged_attachments WHERE id = $id AND group_id = $group;";
            cmd.Parameters.AddWithValue("$id", id.ToByteArray());
            cmd.Parameters.AddWithValue("$group", group);
            return cmd.ExecuteNonQuery() == 1;
        });
    }

    private static void InsertMessageAttachmentInTx(SqliteConnection conn, SqliteTransaction tx,
        string eventId, byte[] group, byte[] manifest)
    {
        AttachmentManifest.Validate(manifest, group);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO message_attachments VALUES($event,$group,$manifest);";
        cmd.Parameters.AddWithValue("$event", eventId);
        cmd.Parameters.AddWithValue("$group", group);
        cmd.Parameters.AddWithValue("$manifest", manifest);
        cmd.ExecuteNonQuery();
    }

    internal void PromoteStagedAttachmentInTx(SqliteConnection conn, SqliteTransaction tx, string eventId,
        string chatId, byte[] group, Guid id, byte[] manifest, string matchingDraft)
    {
        InsertMessageAttachmentInTx(conn, tx, eventId, group, manifest);
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO message_attachment_chunks(event_id,chunk_index,ciphertext)
            SELECT $event,c.chunk_index,c.ciphertext FROM staged_attachment_chunks c
            JOIN staged_attachments a ON a.id=c.attachment_id WHERE a.id=$id AND a.group_id=$group;
            """;
        cmd.Parameters.AddWithValue("$event", eventId);
        cmd.Parameters.AddWithValue("$id", id.ToByteArray());
        cmd.Parameters.AddWithValue("$group", group);
        int count = cmd.ExecuteNonQuery();
        if (count != AttachmentManifest.Describe(manifest, group).Digests.Count)
            throw new InvalidOperationException("The staged attachment changed.");
        cmd.CommandText = "DELETE FROM staged_attachments WHERE id=$id AND group_id=$group;";
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("The staged attachment changed.");
        cmd.CommandText = "DELETE FROM drafts WHERE chat_id=$chat AND draft_text=$draft;";
        cmd.Parameters.Clear();
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$draft", matchingDraft);
        cmd.ExecuteNonQuery();
    }

    internal StagedAttachment ReadMessageAttachment(string chatId, string eventId, byte[] group)
    {
        ValidateAttachmentTarget(group);
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT a.manifest FROM message_attachments a JOIN events e ON e.event_id=a.event_id
                WHERE a.event_id=$event AND e.chat_id=$chat AND a.group_id=$group
                  AND e.is_withdrawn=0 AND e.is_deleted_local=0;
                """;
            cmd.Parameters.AddWithValue("$event", eventId);
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$group", group);
            if (cmd.ExecuteScalar() is not byte[] manifest)
                throw new InvalidOperationException("The attachment is no longer available.");
            try
            {
                var descriptor = AttachmentManifest.Describe(manifest, group);
                cmd.CommandText = """
                    SELECT chunk_index,length(ciphertext),ciphertext FROM message_attachment_chunks
                    WHERE event_id=$event ORDER BY chunk_index;
                    """;
                using var rows = cmd.ExecuteReader();
                var chunks = new List<byte[]>();
                while (rows.Read())
                {
                    int index = chunks.Count;
                    int expected = Math.Min(ChunkBytes, descriptor.Size - index * ChunkBytes) + TagBytes;
                    if (index >= descriptor.Digests.Count || rows.GetInt32(0) != index || rows.GetInt32(1) != expected)
                        throw new InvalidDataException("Invalid cached attachment.");
                    chunks.Add((byte[])rows[2]);
                }
                if (chunks.Count != 0 && chunks.Count != descriptor.Digests.Count)
                    throw new InvalidDataException("Incomplete cached attachment.");
                return new StagedAttachment(manifest, chunks);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(manifest);
                throw;
            }
        });
    }

    internal void CacheMessageAttachment(string chatId, string eventId, byte[] group, byte[] manifest,
        IReadOnlyList<byte[]> chunks)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT a.manifest FROM message_attachments a JOIN events e ON e.event_id=a.event_id
                WHERE a.event_id=$event AND e.chat_id=$chat AND a.group_id=$group
                  AND e.is_withdrawn=0 AND e.is_deleted_local=0;
                """;
            cmd.Parameters.AddWithValue("$event", eventId);
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$group", group);
            if (cmd.ExecuteScalar() is not byte[] current)
                throw new InvalidOperationException("The attachment changed while downloading.");
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(current, manifest))
                    throw new InvalidOperationException("The attachment changed while downloading.");
            }
            finally { CryptographicOperations.ZeroMemory(current); }
            var descriptor = AttachmentManifest.Describe(manifest, group);
            if (chunks.Count != descriptor.Digests.Count) throw new InvalidDataException("Incomplete attachment.");
            cmd.Parameters.Clear();
            cmd.CommandText = """
                INSERT INTO message_attachment_chunks(event_id,chunk_index,ciphertext)
                VALUES($event,$index,$bytes) ON CONFLICT(event_id,chunk_index) DO NOTHING;
                """;
            cmd.Parameters.AddWithValue("$event", eventId);
            var index = cmd.Parameters.AddWithValue("$index", 0);
            var bytes = cmd.Parameters.AddWithValue("$bytes", Array.Empty<byte>());
            for (int i = 0; i < chunks.Count; i++)
            {
                if (!CryptographicOperations.FixedTimeEquals(SHA384.HashData(chunks[i]), descriptor.Digests[i]))
                    throw new CryptographicException("Attachment chunk digest mismatch.");
                index.Value = i;
                bytes.Value = chunks[i];
                cmd.ExecuteNonQuery();
            }
        });
    }

    private static void ValidateAttachmentTarget(ReadOnlySpan<byte> groupId)
    {
        if (groupId.Length != 32) throw new ArgumentException("An attachment requires a full conversation group ID.", nameof(groupId));
    }

}

internal sealed class StagedAttachment(byte[] manifest, IReadOnlyList<byte[]> ciphertext) : IDisposable
{
    // The manifest contains keys and must stay inside the MLS application message.
    internal byte[] Manifest { get; } = manifest;
    internal IReadOnlyList<byte[]> Ciphertext { get; } = ciphertext;

    public void Dispose() => CryptographicOperations.ZeroMemory(Manifest);
}
