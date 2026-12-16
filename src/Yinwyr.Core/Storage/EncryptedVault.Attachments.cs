using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    internal const int MaxAttachmentBytes = 8 * 1024 * 1024;
    internal const int AttachmentChunkBytes = 256 * 1024;
    private const int MaxStagedAttachmentBytes = 16 * 1024 * 1024;
    private const int MaxStagedAttachments = 32;
    private const int AttachmentTagBytes = 16;
    private static readonly UTF8Encoding AttachmentUtf8 = new(false, true);

    internal Guid StageTextAttachment(ReadOnlySpan<byte> groupId, string text, CancellationToken ct = default)
    {
        ValidateAttachmentTarget(groupId);
        ct.ThrowIfCancellationRequested();
        if (text.Length > MaxAttachmentBytes)
            throw new ArgumentException("This draft exceeds the attachment size limit.", nameof(text));
        int totalBytes = AttachmentUtf8.GetByteCount(text);
        if (totalBytes is <= AuthenticatedAppEvent.MaxBodyUtf8Bytes or > MaxAttachmentBytes)
            throw new ArgumentException("Only drafts between the message and attachment size limits can become text files.", nameof(text));

        byte[] group = groupId.ToArray();
        var id = Guid.NewGuid();
        byte[] idBytes = id.ToByteArray();
        int count = AttachmentChunkCount(totalBytes);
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
                    int length = Math.Min(AttachmentChunkBytes, totalBytes - offset);
                    byte[] key = RandomNumberGenerator.GetBytes(32);
                    try
                    {
                        byte[] nonce = RandomNumberGenerator.GetBytes(12);
                        byte[] ciphertext = new byte[length + AttachmentTagBytes];
                        using var aes = new AesGcm(key, AttachmentTagBytes);
                        aes.Encrypt(nonce, plaintext.AsSpan(offset, length), ciphertext.AsSpan(0, length),
                            ciphertext.AsSpan(length), AttachmentAad(group, idBytes, totalBytes, index, count));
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
            if (totalBytes is <= AuthenticatedAppEvent.MaxBodyUtf8Bytes or > MaxAttachmentBytes)
                throw new InvalidDataException("Invalid staged attachment size.");
            int count = AttachmentChunkCount(totalBytes);
            byte[] plaintext = new byte[totalBytes];
            int offset = 0;
            int index = 0;
            try
            {
                do
                {
                    ct.ThrowIfCancellationRequested();
                    int length = Math.Min(AttachmentChunkBytes, totalBytes - offset);
                    if (index >= count || rows.IsDBNull(1) || rows.GetInt32(1) != index ||
                        rows.GetInt64(2) != length + AttachmentTagBytes)
                        throw new InvalidDataException("Invalid staged attachment chunk.");

                    byte[] ciphertext = (byte[])rows[4];
                    if (!CryptographicOperations.FixedTimeEquals(SHA384.HashData(ciphertext), (byte[])rows[3]))
                        throw new CryptographicException("Staged attachment digest mismatch.");
                    byte[] key = (byte[])rows[6];
                    try
                    {
                        using var aes = new AesGcm(key, AttachmentTagBytes);
                        aes.Decrypt((byte[])rows[5], ciphertext.AsSpan(0, length), ciphertext.AsSpan(length),
                            plaintext.AsSpan(offset, length), AttachmentAad(group, idBytes, totalBytes, index, count));
                    }
                    finally { CryptographicOperations.ZeroMemory(key); }
                    offset += length;
                    index++;
                } while (rows.Read());

                ct.ThrowIfCancellationRequested();
                if (index != count || offset != totalBytes)
                    throw new InvalidDataException("The staged attachment is incomplete.");
                return plaintext;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(plaintext);
                throw;
            }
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

    private static int AttachmentChunkCount(int size) => (size + AttachmentChunkBytes - 1) / AttachmentChunkBytes;

    private static void ValidateAttachmentTarget(ReadOnlySpan<byte> groupId)
    {
        if (groupId.Length != 32) throw new ArgumentException("An attachment requires a full conversation group ID.", nameof(groupId));
    }

    private static byte[] AttachmentAad(ReadOnlySpan<byte> group, ReadOnlySpan<byte> id, int totalBytes, int index, int count)
    {
        ReadOnlySpan<byte> domain = "yinwyr-attachment-chunk-v1"u8;
        byte[] aad = new byte[domain.Length + 32 + 16 + 12];
        domain.CopyTo(aad);
        group.CopyTo(aad.AsSpan(domain.Length));
        id.CopyTo(aad.AsSpan(domain.Length + 32));
        var fields = aad.AsSpan(domain.Length + 48);
        BinaryPrimitives.WriteInt32BigEndian(fields, totalBytes);
        BinaryPrimitives.WriteInt32BigEndian(fields[4..], index);
        BinaryPrimitives.WriteInt32BigEndian(fields[8..], count);
        return aad;
    }
}
