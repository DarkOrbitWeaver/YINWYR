using System.Security.Cryptography;
using System.Text;
using System.Buffers;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Messaging;
using static Yinwyr.Core.Messaging.AttachmentManifest;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    private const int MaxStagedAttachmentBytes = 16 * 1024 * 1024;
    private const int MaxStagedAttachments = 32;
    private const string EmptyFile = "That file is empty.";
    private const string FileTooLarge = "That file is over 8 MB.";
    private const string FileChanged = "That file changed while it was being read. Try again.";
    private static readonly UTF8Encoding AttachmentUtf8 = new(false, true);

    internal Guid StageTextAttachment(ReadOnlySpan<byte> groupId, string text, CancellationToken ct = default, string? chatId = null)
    {
        ValidateAttachmentTarget(groupId);
        ct.ThrowIfCancellationRequested();
        if (text.Length > MaxBytes)
            throw new ArgumentException("This draft exceeds the attachment size limit.", nameof(text));
        int totalBytes = AttachmentUtf8.GetByteCount(text);
        if (totalBytes is <= AuthenticatedAppEvent.MaxBodyUtf8Bytes or > MaxBytes)
            throw new ArgumentException("Only drafts between the message and attachment size limits can become text files.", nameof(text));

        byte[] plaintext = AttachmentUtf8.GetBytes(text);
        try { return StageAttachment(groupId.ToArray(), plaintext, totalBytes, null, ct, chatId); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    internal Guid StagePastedTextAttachment(byte[] group, string chatId, string text, CancellationToken ct)
    {
        if (text.Length > MaxBytes) throw new ArgumentException("The paste exceeds the attachment limit.", nameof(text));
        int size = AttachmentUtf8.GetByteCount(text);
        if (size is < 1 or > MaxBytes) throw new ArgumentException("The paste exceeds the attachment limit.", nameof(text));
        byte[] bytes = AttachmentUtf8.GetBytes(text);
        try
        {
            return StageAttachment(group, bytes, size, new AttachmentInfo("Pasted text.txt", AttachmentKind.Text, size),
                ct, chatId, isPastedText: true);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal async Task<Guid> StageFileAttachmentAsync(byte[] group, string name, Stream source, CancellationToken ct,
        string? chatId = null, string? caption = null)
    {
        ValidateAttachmentTarget(group);
        name = AttachmentExportFile.SafeFileName(name);
        var kind = FileKind(name);
        AttachmentManifest.ValidateInfo(new AttachmentInfo(name, kind, 1, NormalizeCaption(caption)));
        long available = source.CanSeek ? source.Length - source.Position : MaxBytes;
        if (available < 1) throw new InvalidDataException(EmptyFile);
        if (available > MaxBytes) throw new InvalidDataException(FileTooLarge);
        int limit = (int)available;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(limit);
        try
        {
            int size = 0;
            while (size < limit)
            {
                int read = await source.ReadAsync(buffer.AsMemory(size, limit - size), ct).ConfigureAwait(false);
                if (read == 0) break;
                size += read;
            }
            byte[] extra = new byte[1];
            try
            {
                if (size == limit && await source.ReadAsync(extra, ct).ConfigureAwait(false) != 0)
                    throw new InvalidDataException(source.CanSeek ? FileChanged : FileTooLarge);
            }
            finally { CryptographicOperations.ZeroMemory(extra); }
            if (source.CanSeek && size != limit) throw new InvalidDataException(FileChanged);
            if (size == 0) throw new InvalidDataException(EmptyFile);
            var info = new AttachmentInfo(name, kind, size, NormalizeCaption(caption));
            return await Task.Run(() => StageAttachment(group, buffer, size, info, ct, chatId), ct).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static AttachmentKind FileKind(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif" => AttachmentKind.Image,
        ".mp4" or ".webm" or ".mov" => AttachmentKind.Video,
        ".mp3" or ".m4a" or ".wav" or ".ogg" or ".opus" or ".flac" => AttachmentKind.Audio,
        ".txt" => AttachmentKind.Text,
        _ => AttachmentKind.File
    };

    internal Guid StageForwardedAttachment(byte[] group, byte[] plaintext, AttachmentInfo info, CancellationToken ct)
    {
        AttachmentManifest.ValidateInfo(info);
        if (plaintext.Length != info.Size) throw new InvalidDataException("The attachment size changed.");
        return StageAttachment(group, plaintext, plaintext.Length, info, ct, null, isForward: true);
    }

    internal Guid StageVoiceAttachment(byte[] group, string chatId, VoiceNotePcm note, CancellationToken ct)
    {
        byte[] wave = note.EncodeWave();
        try
        {
            var info = new AttachmentInfo("Voice.wav", AttachmentKind.Voice, wave.Length);
            AttachmentManifest.ValidateInfo(info);
            return StageAttachment(group, wave, wave.Length, info, ct, chatId);
        }
        finally { CryptographicOperations.ZeroMemory(wave); }
    }

    internal Guid StageLocalSticker(byte[] group, string chatId, Guid stickerId, CancellationToken ct)
    {
        byte[] png = ReadLocalSticker(stickerId);
        try
        {
            var info = new AttachmentInfo("Sticker.png", AttachmentKind.Sticker, png.Length);
            if (!MarkLocalStickerUsed(stickerId)) throw new InvalidOperationException("The sticker is unavailable.");
            return StageAttachment(group, png, png.Length, info, ct, chatId);
        }
        finally { CryptographicOperations.ZeroMemory(png); }
    }

    private Guid StageAttachment(byte[] group, byte[] plaintext, int totalBytes, AttachmentInfo? info,
        CancellationToken ct, string? chatId, bool isForward = false, bool isPastedText = false)
    {
        ValidateAttachmentTarget(group);
        ct.ThrowIfCancellationRequested();
        var id = Guid.NewGuid();
        byte[] idBytes = id.ToByteArray();
        int count = ChunkCount(totalBytes);
        RunWriteTransaction((conn, tx) =>
        {
            if (chatId is not null)
            {
                using var draft = conn.CreateCommand();
                draft.Transaction = tx;
                draft.CommandText = "SELECT 1 FROM conversations WHERE chat_id=$chat AND group_id_hex=hex($group) AND is_hidden_local=0;";
                draft.Parameters.AddWithValue("$chat", chatId);
                draft.Parameters.AddWithValue("$group", group);
                if (draft.ExecuteScalar() is null)
                    throw new InvalidOperationException("This conversation is no longer available.");
                var current = ReadAttachmentDraftRows(conn, chatId, tx).Select(row => row.Draft).ToArray();
                if (info is null)
                {
                    if (current.Any(d => !d.IsTextDraft))
                        throw new InvalidOperationException("Remove or send the staged files before converting this text.");
                    draft.CommandText = """
                        DELETE FROM staged_attachments WHERE id IN
                            (SELECT attachment_id FROM draft_attachments WHERE chat_id=$chat);
                        """;
                    draft.ExecuteNonQuery();
                }
                else if (info.Kind is AttachmentKind.Voice or AttachmentKind.Sticker)
                {
                    if (current.Length != 0) throw new InvalidOperationException("This conversation already has staged files.");
                }
                else if (current.Length >= AttachmentDraft.MaxFiles || current.Any(d => !d.IsRegularFile))
                    throw new InvalidOperationException("There is no room for another file in this conversation.");
            }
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
            insert.CommandText = """
                INSERT INTO staged_attachments(id,group_id,byte_count,file_name,file_kind,caption,is_forward,is_pasted_text)
                VALUES($id,$group,$size,$name,$kind,$caption,$forward,$pasted);
                """;
            insert.Parameters.AddWithValue("$id", idBytes);
            insert.Parameters.AddWithValue("$group", group);
            insert.Parameters.AddWithValue("$size", totalBytes);
            insert.Parameters.AddWithValue("$name", (object?)info?.Name ?? DBNull.Value);
            insert.Parameters.AddWithValue("$kind", info is null ? DBNull.Value : (int)info.Kind);
            insert.Parameters.AddWithValue("$caption", (object?)info?.Caption ?? DBNull.Value);
            insert.Parameters.AddWithValue("$forward", isForward ? 1 : 0);
            insert.Parameters.AddWithValue("$pasted", isPastedText ? 1 : 0);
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
            if (chatId is not null)
            {
                using var link = conn.CreateCommand();
                link.Transaction = tx;
                link.CommandText = "INSERT INTO draft_attachments VALUES($chat,$id);";
                link.Parameters.AddWithValue("$chat", chatId);
                link.Parameters.AddWithValue("$id", idBytes);
                link.ExecuteNonQuery();
            }
        });
        return id;
    }

    internal IReadOnlyList<AttachmentDraft> ReadAttachmentDrafts(string chatId, byte[] group) => RunRead(conn =>
        ReadAttachmentDraftRows(conn, chatId, group: group).Select(row => row.Draft).ToArray());

    internal bool HasAttachmentDraft(string chatId, byte[] group, Guid id) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT 1 FROM draft_attachments d JOIN staged_attachments a ON a.id=d.attachment_id
            WHERE d.chat_id=$chat AND d.attachment_id=$id AND a.group_id=$group;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$id", id.ToByteArray());
        cmd.Parameters.AddWithValue("$group", group);
        return cmd.ExecuteScalar() is not null;
    });

    private static List<(string ChatId, AttachmentDraft Draft)> ReadAttachmentDraftRows(
        SqliteConnection conn, string? chatId = null, SqliteTransaction? tx = null, byte[]? group = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT d.chat_id,a.id,a.byte_count,a.file_name,a.file_kind,a.album_id,a.album_index,a.album_count,a.is_pasted_text,a.caption FROM draft_attachments d
            JOIN staged_attachments a ON a.id=d.attachment_id
            JOIN conversations c ON c.chat_id=d.chat_id AND c.group_id_hex=hex(a.group_id)
            WHERE c.is_hidden_local=0 AND ($chat IS NULL OR d.chat_id=$chat) AND ($group IS NULL OR a.group_id=$group)
            ORDER BY d.rowid;
            """;
        cmd.Parameters.AddWithValue("$chat", (object?)chatId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$group", (object?)group ?? DBNull.Value);
        using var rows = cmd.ExecuteReader();
        var drafts = new List<(string ChatId, AttachmentDraft Draft)>();
        while (rows.Read())
        {
            bool text = rows.IsDBNull(3);
            int size = rows.GetInt32(2);
            var info = text ? new AttachmentInfo("Message.txt", AttachmentKind.Text, size)
                : new AttachmentInfo(rows.GetString(3), (AttachmentKind)rows.GetInt32(4), size,
                    rows.IsDBNull(9) ? null : rows.GetString(9));
            AttachmentManifest.ValidateInfo(info);
            bool pasted = rows.GetBoolean(8);
            if (pasted && (text || info.Kind != AttachmentKind.Text))
                throw new InvalidDataException("Invalid pasted text draft.");
            drafts.Add((rows.GetString(0), new AttachmentDraft(new Guid((byte[])rows[1]), info, text, ReadAlbumItem(rows, 5), pasted)));
        }
        return drafts;
    }

    internal bool DiscardAttachmentDraft(string chatId, byte[] group, Guid id) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            DELETE FROM staged_attachments WHERE id=$id AND group_id=$group AND id IN
                (SELECT attachment_id FROM draft_attachments WHERE chat_id=$chat);
            """;
        cmd.Parameters.AddWithValue("$id", id.ToByteArray());
        cmd.Parameters.AddWithValue("$group", group);
        cmd.Parameters.AddWithValue("$chat", chatId);
        return cmd.ExecuteNonQuery() == 1;
    });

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
                SELECT a.byte_count, c.chunk_index, length(c.ciphertext), c.digest, c.ciphertext, c.nonce, c.key,
                    a.file_name,a.file_kind,a.album_id,a.album_index,a.album_count,a.caption
                FROM staged_attachments a LEFT JOIN staged_attachment_chunks c ON c.attachment_id = a.id
                WHERE a.id = $id AND a.group_id = $group
                ORDER BY c.chunk_index;
                """;
            cmd.Parameters.AddWithValue("$id", idBytes);
            cmd.Parameters.AddWithValue("$group", group);
            using var rows = cmd.ExecuteReader();
            if (!rows.Read()) throw new InvalidOperationException("The staged attachment is unavailable for this chat.");
            int totalBytes = rows.GetInt32(0);
            if (totalBytes is < 1 or > MaxBytes)
                throw new InvalidDataException("Invalid staged attachment size.");
            AttachmentInfo? info = rows.IsDBNull(7) ? null : new AttachmentInfo(rows.GetString(7),
                (AttachmentKind)rows.GetInt32(8), totalBytes, rows.IsDBNull(12) ? null : rows.GetString(12));
            int count = ChunkCount(totalBytes);
            byte[][] chunks = new byte[count][];
            // Preallocate so resizing never leaves an obsolete buffer containing chunk keys.
            using var writer = new CborCanonicalWriter(MaxEncodedBytes);
            WriteHeader(writer, group, idBytes, totalBytes, info, ReadAlbumItem(rows, 9));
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
        var descriptor = AttachmentManifest.Describe(manifest, group);
        var info = descriptor.Info;
        var album = descriptor.Album;
        if (album is { } item && HasAlbumConflict(conn, tx, eventId, item)) album = null;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO message_attachments(event_id,group_id,manifest,file_name,file_kind,byte_count,caption,album_id,album_index,album_count)
            VALUES($event,$group,$manifest,$name,$kind,$size,$caption,$album,$position,$count);
            """;
        cmd.Parameters.AddWithValue("$event", eventId);
        cmd.Parameters.AddWithValue("$group", group);
        cmd.Parameters.AddWithValue("$manifest", manifest);
        cmd.Parameters.AddWithValue("$name", info.Name);
        cmd.Parameters.AddWithValue("$kind", (int)info.Kind);
        cmd.Parameters.AddWithValue("$size", info.Size);
        cmd.Parameters.AddWithValue("$caption", (object?)info.Caption ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$album", (object?)album?.Id.ToByteArray() ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$position", (object?)album?.Index ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$count", (object?)album?.Count ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    private static void MigrateMessageAttachmentInfo(SqliteConnection conn, SqliteTransaction tx)
    {
        while (true)
        {
            var batch = new List<(string Id, AttachmentInfo Info)>();
            using (var read = conn.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT event_id,group_id,manifest FROM message_attachments WHERE file_name IS NULL LIMIT 64;";
                using var rows = read.ExecuteReader();
                while (rows.Read())
                {
                    byte[] manifest = (byte[])rows[2];
                    try { batch.Add((rows.GetString(0), AttachmentManifest.Describe(manifest, (byte[])rows[1]).Info)); }
                    finally { CryptographicOperations.ZeroMemory(manifest); }
                }
            }
            if (batch.Count == 0) return;
            using var update = conn.CreateCommand();
            update.Transaction = tx;
            update.CommandText = "UPDATE message_attachments SET file_name=$name,file_kind=$kind,byte_count=$size WHERE event_id=$id;";
            var name = update.Parameters.AddWithValue("$name", "");
            var kind = update.Parameters.AddWithValue("$kind", 0);
            var size = update.Parameters.AddWithValue("$size", 0);
            var id = update.Parameters.AddWithValue("$id", "");
            foreach (var item in batch)
            {
                name.Value = item.Info.Name;
                kind.Value = (int)item.Info.Kind;
                size.Value = item.Info.Size;
                id.Value = item.Id;
                update.ExecuteNonQuery();
            }
        }
    }

    internal void PromoteStagedAttachmentInTx(SqliteConnection conn, SqliteTransaction tx, string eventId,
        string chatId, byte[] group, Guid id, byte[] manifest, string? matchingDraft, long draftRevision = 0)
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
        if (matchingDraft is null) return;
        ClearMatchingDraftInTx(conn, tx, chatId, matchingDraft, draftRevision);
    }

    internal bool SetAttachmentDraftCaption(string chatId, byte[] group, Guid id, string? caption)
    {
        string? normalized = NormalizeCaption(caption);
        return RunWriteTransaction((conn, tx) =>
        {
            using var read = conn.CreateCommand();
            read.Transaction = tx;
            read.CommandText = """
                SELECT a.file_name,a.file_kind,a.byte_count,a.is_pasted_text FROM draft_attachments d
                JOIN staged_attachments a ON a.id=d.attachment_id
                WHERE d.chat_id=$chat AND d.attachment_id=$id AND a.group_id=$group;
                """;
            read.Parameters.AddWithValue("$chat", chatId);
            read.Parameters.AddWithValue("$id", id.ToByteArray());
            read.Parameters.AddWithValue("$group", group);
            using var rows = read.ExecuteReader();
            if (!rows.Read()) return false;
            if (rows.IsDBNull(0) || rows.GetBoolean(3))
                throw new InvalidOperationException("This draft cannot have a caption.");
            AttachmentManifest.ValidateInfo(new AttachmentInfo(rows.GetString(0),
                (AttachmentKind)rows.GetInt32(1), rows.GetInt32(2), normalized));
            rows.Close();
            using var update = conn.CreateCommand();
            update.Transaction = tx;
            update.CommandText = "UPDATE staged_attachments SET caption=$caption WHERE id=$id AND group_id=$group;";
            update.Parameters.AddWithValue("$caption", (object?)normalized ?? DBNull.Value);
            update.Parameters.AddWithValue("$id", id.ToByteArray());
            update.Parameters.AddWithValue("$group", group);
            return update.ExecuteNonQuery() == 1;
        });
    }

    private static void MigrateMessageAttachmentCaptions(SqliteConnection conn, SqliteTransaction tx)
    {
        // Runs once when the caption column is added. Null captions stay null, so
        // completion is tracked by offset instead of a marker value.
        int offset = 0;
        while (true)
        {
            var batch = new List<(string Id, string? Caption)>();
            using (var read = conn.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT event_id,group_id,manifest FROM message_attachments LIMIT 64 OFFSET $offset;";
                read.Parameters.AddWithValue("$offset", offset);
                using var rows = read.ExecuteReader();
                while (rows.Read())
                {
                    byte[] manifest = (byte[])rows[2];
                    try { batch.Add((rows.GetString(0), AttachmentManifest.Describe(manifest, (byte[])rows[1]).Info.Caption)); }
                    finally { CryptographicOperations.ZeroMemory(manifest); }
                }
            }
            if (batch.Count == 0) return;
            offset += batch.Count;
            using var update = conn.CreateCommand();
            update.Transaction = tx;
            update.CommandText = "UPDATE message_attachments SET caption=$caption WHERE event_id=$id;";
            var caption = update.Parameters.AddWithValue("$caption", DBNull.Value);
            var id = update.Parameters.AddWithValue("$id", "");
            foreach (var item in batch)
            {
                caption.Value = (object?)item.Caption ?? DBNull.Value;
                id.Value = item.Id;
                update.ExecuteNonQuery();
            }
        }
    }

    internal AttachmentInfo ReadMessageAttachmentInfo(string chatId, string eventId, byte[] group) =>
        DescribeMessageAttachment(chatId, eventId, group).Info;

    internal AttachmentDescriptor DescribeMessageAttachment(string chatId, string eventId, byte[] group) => RunRead(conn =>
    {
        ValidateAttachmentTarget(group);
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
        try { return AttachmentManifest.Describe(manifest, group); }
        finally { CryptographicOperations.ZeroMemory(manifest); }
    });

    // These reads never contact the transport. The caller owns and must clear the returned plaintext.
    public byte[]? OpenCachedImageAttachment(string chatId, string eventId, byte[] group, CancellationToken ct = default) =>
        OpenCachedMediaAttachment(chatId, eventId, group, AttachmentKind.Image, ct);

    public byte[]? OpenCachedStickerAttachment(string chatId, string eventId, byte[] group, CancellationToken ct = default)
    {
        byte[]? bytes = OpenCachedMediaAttachment(chatId, eventId, group, AttachmentKind.Sticker, ct);
        if (bytes is null) return null;
        try { Messaging.LocalSticker.ValidatePng(bytes); return bytes; }
        catch { CryptographicOperations.ZeroMemory(bytes); throw; }
    }

    public byte[]? OpenCachedImageOrStickerAttachment(string chatId, string eventId, byte[] group, bool allowSticker, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var stored = ReadAttachmentForDisplay(chatId, eventId, group, forForward: false);
        var descriptor = AttachmentManifest.Describe(stored.Manifest, group);
        if (descriptor.Info.Kind == AttachmentKind.Image)
        {
            return stored.Ciphertext.Count == 0 ? null : AttachmentManifest.Open(stored.Manifest, group, stored.Ciphertext, ct);
        }
        if (allowSticker && descriptor.Info.Kind == AttachmentKind.Sticker)
        {
            if (stored.Ciphertext.Count == 0) return null;
            byte[] bytes = AttachmentManifest.Open(stored.Manifest, group, stored.Ciphertext, ct);
            try { Messaging.LocalSticker.ValidatePng(bytes); return bytes; }
            catch { CryptographicOperations.ZeroMemory(bytes); throw; }
        }
        return null;
    }

    public byte[]? OpenCachedVideoAttachment(string chatId, string eventId, byte[] group, CancellationToken ct = default) =>
        OpenCachedMediaAttachment(chatId, eventId, group, AttachmentKind.Video, ct);

    private byte[]? OpenCachedMediaAttachment(string chatId, string eventId, byte[] group, AttachmentKind kind, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var stored = ReadAttachmentForDisplay(chatId, eventId, group, forForward: false);
        var descriptor = AttachmentManifest.Describe(stored.Manifest, group);
        if (descriptor.Info.Kind != kind)
            throw new InvalidDataException("The attachment kind changed.");
        if (stored.Ciphertext.Count == 0) return null;
        return AttachmentManifest.Open(stored.Manifest, group, stored.Ciphertext, ct);
    }

    // Metadata preview only: never contacts the transport. The caller owns the plaintext.
    public byte[]? OpenCachedAudioAttachment(string chatId, string eventId, byte[] group, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var stored = ReadAttachmentForDisplay(chatId, eventId, group, forForward: false);
        var descriptor = AttachmentManifest.Describe(stored.Manifest, group);
        if (descriptor.Info.Kind != AttachmentKind.Audio)
            throw new InvalidDataException("The attachment is not audio.");
        if (stored.Ciphertext.Count == 0) return null;
        return AttachmentManifest.Open(stored.Manifest, group, stored.Ciphertext, ct);
    }

    // Local waveform decoding only: never contacts the transport. The caller owns the plaintext.
    public byte[]? OpenCachedVoiceAttachment(string chatId, string eventId, byte[] group, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        using var stored = ReadAttachmentForDisplay(chatId, eventId, group, forForward: false);
        var descriptor = AttachmentManifest.Describe(stored.Manifest, group);
        if (descriptor.Info.Kind != AttachmentKind.Voice)
            throw new InvalidDataException("The attachment is not a voice note.");
        if (stored.Ciphertext.Count == 0) return null;
        return AttachmentManifest.Open(stored.Manifest, group, stored.Ciphertext, ct);
    }

    private StagedAttachment ReadAttachmentForDisplay(string chatId, string eventId, byte[] group, bool forForward)
    {
        if (!forForward)
        {
            Guid? pending = RunRead(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT p.attachment_id FROM pending_attachment_sends p
                    JOIN conversations c ON c.chat_id=p.chat_id AND c.group_id_hex=hex($group)
                    WHERE p.chat_id=$chat AND p.event_id=$event AND c.is_hidden_local=0;
                    """;
                cmd.Parameters.AddWithValue("$chat", chatId);
                cmd.Parameters.AddWithValue("$event", eventId);
                cmd.Parameters.AddWithValue("$group", group);
                return cmd.ExecuteScalar() is byte[] bytes && bytes.Length == 16 ? new Guid(bytes) : (Guid?)null;
            });
            if (pending is { } attachmentId) return ReadStagedAttachmentForTransfer(group, attachmentId);
        }
        return ReadMessageAttachment(chatId, eventId, group, forForward);
    }

    internal static void RequireForwardAttachmentInTx(SqliteConnection conn, SqliteTransaction tx,
        string chatId, string eventId, byte[] expectedDigest)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT a.manifest FROM message_attachments a JOIN events e ON e.event_id=a.event_id
              JOIN conversations c ON c.chat_id=e.chat_id
            WHERE e.chat_id=$chat AND e.event_id=$event AND e.event_type='attachment' AND e.expires_at IS NULL
              AND e.is_withdrawn=0 AND e.is_deleted_local=0 AND c.is_hidden_local=0;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$event", eventId);
        if (cmd.ExecuteScalar() is not byte[] manifest)
            throw new InvalidOperationException("The source attachment is no longer available.");
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(SHA384.HashData(manifest), expectedDigest))
                throw new InvalidOperationException("The source attachment changed.");
        }
        finally { CryptographicOperations.ZeroMemory(manifest); }
    }

    internal StagedAttachment ReadMessageAttachment(string chatId, string eventId, byte[] group, bool forForward = false)
    {
        ValidateAttachmentTarget(group);
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT a.manifest FROM message_attachments a JOIN events e ON e.event_id=a.event_id
                  JOIN conversations c ON c.chat_id=e.chat_id
                WHERE a.event_id=$event AND e.chat_id=$chat AND a.group_id=$group
                  AND e.is_withdrawn=0 AND e.is_deleted_local=0;
                """;
            if (forForward)
                cmd.CommandText = cmd.CommandText.TrimEnd(';') + " AND e.expires_at IS NULL AND c.is_hidden_local=0 AND e.event_type='attachment';";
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
        IReadOnlyList<byte[]> chunks, long cacheEpoch)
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
            RecordDownloadCacheChangeInTx(conn, tx, cacheEpoch);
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
