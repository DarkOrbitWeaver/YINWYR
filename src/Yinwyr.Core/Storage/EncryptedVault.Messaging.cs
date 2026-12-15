using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    public void UpsertContact(StoredContact contact, bool isFriend = true)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO contacts(account_id, recovery_pub, handle, display_name, trust_state, inbox_write_cap, inbox_read_cap, fingerprint, added_note, is_friend, updated_at)
                VALUES($aid, $rpub, $handle, $dname, $trust, $wcap, $rcap, $fp, $note, $friend, $ts)
                ON CONFLICT(account_id) DO UPDATE SET
                    recovery_pub = excluded.recovery_pub,
                    handle = excluded.handle,
                    display_name = excluded.display_name,
                    trust_state = excluded.trust_state,
                    inbox_write_cap = excluded.inbox_write_cap,
                    inbox_read_cap = excluded.inbox_read_cap,
                    fingerprint = excluded.fingerprint,
                    added_note = excluded.added_note,
                    is_friend = excluded.is_friend,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$aid", contact.AccountId);
            cmd.Parameters.AddWithValue("$rpub", contact.RecoveryPublicKey);
            cmd.Parameters.AddWithValue("$handle", contact.Handle);
            cmd.Parameters.AddWithValue("$dname", contact.DisplayName);
            cmd.Parameters.AddWithValue("$trust", (int)contact.Trust);
            cmd.Parameters.AddWithValue("$wcap", (object?)contact.InboxWriteCapability ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$rcap", (object?)contact.InboxReadCapability ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$fp", contact.VerificationFingerprint);
            cmd.Parameters.AddWithValue("$note", (object?)contact.AddedNote ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$friend", isFriend ? 1 : 0);
            cmd.Parameters.AddWithValue("$ts", contact.UpdatedAtUnixSeconds);
            cmd.ExecuteNonQuery();
        });
    }

    public StoredContact? FindContact(ReadOnlySpan<byte> accountId)
    {
        byte[] aid = accountId.ToArray();
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM contacts WHERE account_id = $aid;";
            cmd.Parameters.AddWithValue("$aid", aid);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return ReadContact(r);
        });
    }

    internal SemaphoreSlim MessagingGate { get; } = new(1, 1);

    public void EnsureConversation(StoredConversation conv)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO conversations(chat_id, peer_account_id, group_id_hex, is_pinned, is_muted, is_archived, last_activity)
                VALUES($cid, $peer, $gid, $pin, $mute, $arch, $ts)
                ON CONFLICT(chat_id) DO UPDATE SET
                    last_activity = MAX(conversations.last_activity, excluded.last_activity)
                WHERE conversations.peer_account_id = excluded.peer_account_id
                  AND conversations.group_id_hex = excluded.group_id_hex;
                """;
            cmd.Parameters.AddWithValue("$cid", conv.ChatId);
            cmd.Parameters.AddWithValue("$peer", conv.PeerAccountId);
            cmd.Parameters.AddWithValue("$gid", Convert.ToHexString(conv.GroupId));
            cmd.Parameters.AddWithValue("$pin", conv.IsPinned ? 1 : 0);
            cmd.Parameters.AddWithValue("$mute", conv.IsMuted ? 1 : 0);
            cmd.Parameters.AddWithValue("$arch", conv.IsArchived ? 1 : 0);
            cmd.Parameters.AddWithValue("$ts", conv.LastActivityUnixSeconds);
            if (cmd.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("Conversation belongs to a different peer or group.");
        });
    }

    internal void CommitSealedSend(
        StoredChatEvent chatEvent,
        IReadOnlyList<StoredOutboxAttempt> attempts,
        MlsGroupSession updatedSession,
        long nowUnixSeconds)
    {
        string gidHex = Convert.ToHexString(updatedSession.GroupContext.GroupId);
        byte[] blob = updatedSession.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn, tx) =>
            {
                if (!InsertEventInternal(conn, tx, chatEvent))
                    throw new InvalidOperationException("Outgoing event ID already exists.");

                using var clear = conn.CreateCommand();
                clear.Transaction = tx;
                clear.CommandText = "DELETE FROM drafts WHERE chat_id = $chat AND draft_text = $text;";
                clear.Parameters.AddWithValue("$chat", chatEvent.ChatId);
                clear.Parameters.AddWithValue("$text", chatEvent.BodyText);
                clear.ExecuteNonQuery();

                foreach (var outbox in attempts)
                    InsertAttempt(conn, tx, outbox);

                UpdateMlsStateInternal(conn, tx, gidHex, (long)updatedSession.GroupContext.Epoch, blob, sentDelta: 1, nowUnixSeconds);
                TouchConversationInternal(conn, tx, chatEvent.ChatId, nowUnixSeconds);
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
        }
    }

    private static void InsertAttempt(SqliteConnection conn, SqliteTransaction tx, StoredOutboxAttempt outbox)
    {
        using var ob = conn.CreateCommand();
        ob.Transaction = tx;
        ob.CommandText = """
            INSERT INTO outbox_attempts(attempt_id, event_id, group_id, target_device_id, delivery_id, sealed_bytes, payload_digest, attempt_count, next_retry_at, status)
            VALUES($aid, $eid, $gid, $tdev, $did, $bytes, $dig, $cnt, $next, $st);
            """;
        ob.Parameters.AddWithValue("$aid", outbox.AttemptId);
        ob.Parameters.AddWithValue("$eid", outbox.EventId);
        ob.Parameters.AddWithValue("$gid", outbox.GroupId);
        ob.Parameters.AddWithValue("$tdev", outbox.TargetDeviceId);
        ob.Parameters.AddWithValue("$did", outbox.DeliveryId);
        ob.Parameters.AddWithValue("$bytes", outbox.SealedBytes);
        ob.Parameters.AddWithValue("$dig", outbox.PayloadDigest);
        ob.Parameters.AddWithValue("$cnt", outbox.AttemptCount);
        ob.Parameters.AddWithValue("$next", outbox.NextRetryUnixSeconds);
        ob.Parameters.AddWithValue("$st", outbox.Status);
        ob.ExecuteNonQuery();
    }

    internal bool AlreadyReceived(byte[] delivery, byte[] group, byte[] digest) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT digest FROM delivery_dedup WHERE delivery_id_hex=$id AND group_id_hex=$group";
        cmd.Parameters.AddWithValue("$id", Convert.ToHexString(delivery));
        cmd.Parameters.AddWithValue("$group", Convert.ToHexString(group));
        return cmd.ExecuteScalar() is byte[] saved && saved.AsSpan().SequenceEqual(digest);
    });

    internal bool CommitReceivedEvent(
        byte[] deliveryId, byte[] digest, StoredChatEvent receipt, StoredOutboxAttempt attempt,
        StoredChatEvent chatEvent,
        MlsGroupSession updatedSession,
        long nowUnixSeconds)
    {
        string delivHex = Convert.ToHexString(deliveryId);
        string gidHex = Convert.ToHexString(updatedSession.GroupContext.GroupId);
        byte[] blob = updatedSession.ExportSnapshot();
        try
        {
            return RunWriteTransaction((conn, tx) =>
            {
                using var dup = conn.CreateCommand();
                dup.Transaction = tx;
                dup.CommandText = "SELECT COUNT(*) FROM delivery_dedup WHERE delivery_id_hex = $d;";
                dup.Parameters.AddWithValue("$d", delivHex);
                if (Convert.ToInt64(dup.ExecuteScalar()) > 0)
                    return false;

                using var insDup = conn.CreateCommand();
                insDup.Transaction = tx;
                insDup.CommandText = "INSERT INTO delivery_dedup(delivery_id_hex, group_id_hex, received_at, digest) VALUES($d, $g, $t, $digest);";
                insDup.Parameters.AddWithValue("$d", delivHex);
                insDup.Parameters.AddWithValue("$g", gidHex);
                insDup.Parameters.AddWithValue("$t", nowUnixSeconds);
                insDup.Parameters.AddWithValue("$digest", digest);
                insDup.ExecuteNonQuery();

                bool inserted = InsertEventInternal(conn, tx, chatEvent);
                if (!inserted || !InsertEventInternal(conn, tx, receipt))
                    throw new InvalidDataException("Conflicting message identity.");
                InsertAttempt(conn, tx, attempt);
                UpdateMlsStateInternal(conn, tx, gidHex, (long)updatedSession.GroupContext.Epoch, blob, sentDelta: 1, nowUnixSeconds);
                TouchConversationInternal(conn, tx, chatEvent.ChatId, nowUnixSeconds);
                return inserted;
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
        }
    }

    internal bool CommitReceipt(byte[] deliveryId, byte[] digest, string eventId, string chatId, byte[] deviceId,
        MlsGroupSession session, long now)
    {
        var groupId = session.GroupContext.GroupId;
        string groupHex = Convert.ToHexString(groupId);
        byte[] snapshot = session.ExportSnapshot();
        try
        {
            return RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO delivery_dedup(delivery_id_hex, group_id_hex, received_at, digest)
                    SELECT $delivery, $hex, $now, $digest WHERE EXISTS (
                        SELECT 1 FROM outbox_attempts o JOIN events e ON e.event_id = o.event_id
                        WHERE e.event_type <> 'receipt' AND o.event_id = $event AND o.group_id = $group AND e.chat_id = $chat
                          AND o.target_device_id = $device AND o.attempt_count > 0)
                    ON CONFLICT DO NOTHING;
                    """;
                cmd.Parameters.AddWithValue("$digest", digest);
                cmd.Parameters.AddWithValue("$delivery", Convert.ToHexString(deliveryId));
                cmd.Parameters.AddWithValue("$hex", groupHex);
                cmd.Parameters.AddWithValue("$now", now);
                cmd.Parameters.AddWithValue("$event", eventId);
                cmd.Parameters.AddWithValue("$group", groupId);
                cmd.Parameters.AddWithValue("$chat", chatId);
                cmd.Parameters.AddWithValue("$device", deviceId);
                if (cmd.ExecuteNonQuery() != 1) return false;

                cmd.CommandText = """
                    UPDATE outbox_attempts SET status = 'Delivered'
                    WHERE event_id = $event AND group_id = $group AND target_device_id = $device;
                    UPDATE events SET delivery_state = $delivered WHERE event_id = $event AND chat_id = $chat;
                    """;
                cmd.Parameters.AddWithValue("$delivered", (int)MessageDeliveryState.Delivered);
                cmd.ExecuteNonQuery();
                UpdateMlsStateInternal(conn, tx, groupHex, (long)session.GroupContext.Epoch, snapshot, 0, now);
                return true;
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(snapshot);
        }
    }

    internal bool CancelBeforeRelease(string chatId, string eventId)
    {
        return RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE events SET delivery_state = $cancelled
                WHERE chat_id = $chat AND event_id = $event AND delivery_state = $queued
                  AND EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $event)
                  AND NOT EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $event
                                  AND (status != 'Sealed' OR attempt_count != 0));
                """;
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$event", eventId);
            cmd.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
            cmd.Parameters.AddWithValue("$cancelled", (int)MessageDeliveryState.Cancelled);
            if (cmd.ExecuteNonQuery() != 1) return false;
            // The MLS generation stays consumed even though no ciphertext left the vault.
            cmd.CommandText = "DELETE FROM outbox_attempts WHERE event_id = $event;";
            cmd.ExecuteNonQuery();
            return true;
        });
    }

    internal void UpdateOutboxAndDeliveryState(string attemptId, string eventId, string status, MessageDeliveryState deliveryState, int attemptCount, long nextRetryUnixSeconds)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var ob = conn.CreateCommand();
            ob.Transaction = tx;
            ob.CommandText = "UPDATE outbox_attempts SET status = $st, attempt_count = $cnt, next_retry_at = $next WHERE attempt_id = $aid AND event_id = $eid AND status != 'Delivered';";
            ob.Parameters.AddWithValue("$st", status);
            ob.Parameters.AddWithValue("$cnt", attemptCount);
            ob.Parameters.AddWithValue("$next", nextRetryUnixSeconds);
            ob.Parameters.AddWithValue("$aid", attemptId);
            ob.Parameters.AddWithValue("$eid", eventId);
            if (ob.ExecuteNonQuery() != 1) return;

            using var ev = conn.CreateCommand();
            ev.Transaction = tx;
            ev.CommandText = """
                UPDATE events SET delivery_state = CASE
                    WHEN EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND status IN ('Uncertain','ExpiredUncertain'))
                    THEN $uncertain
                    WHEN EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND status = 'Conflict')
                    THEN $failed
                    WHEN EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND status = 'Expired')
                    THEN $expired
                    WHEN EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND status = 'Accepted')
                     AND EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND status != 'Accepted')
                    THEN $partial ELSE $ds END
                WHERE event_id = $eid AND delivery_state != $delivered;
                """;
            ev.Parameters.AddWithValue("$uncertain", (int)MessageDeliveryState.Uncertain);
            ev.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
            ev.Parameters.AddWithValue("$expired", (int)MessageDeliveryState.Expired);
            ev.Parameters.AddWithValue("$partial", (int)MessageDeliveryState.Sending);
            ev.Parameters.AddWithValue("$delivered", (int)MessageDeliveryState.Delivered);
            ev.Parameters.AddWithValue("$ds", (int)deliveryState);
            ev.Parameters.AddWithValue("$eid", eventId);
            ev.ExecuteNonQuery();
        });
    }

    public IReadOnlyList<StoredOutboxAttempt> GetPendingOutboxAttempts(byte[]? peerAccountId = null, long dueBy = long.MaxValue)
    {
        return RunRead(conn =>
        {
            var list = new List<StoredOutboxAttempt>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT o.*, e.created_at FROM outbox_attempts o
                JOIN events e ON e.event_id = o.event_id
                JOIN conversations c ON c.chat_id = e.chat_id AND c.group_id_hex = hex(o.group_id)
                WHERE o.status IN ('Queued', 'WaitingProof', 'Sealed', 'Uncertain')
                  AND o.next_retry_at <= $due AND ($peer IS NULL OR c.peer_account_id = $peer)
                ORDER BY o.next_retry_at, o.attempt_id LIMIT 64;
                """;
            cmd.Parameters.AddWithValue("$peer", (object?)peerAccountId ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$due", dueBy);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                list.Add(new StoredOutboxAttempt(
                    (string)r["attempt_id"],
                    (string)r["event_id"],
                    (byte[])r["group_id"],
                    (byte[])r["target_device_id"],
                    (byte[])r["delivery_id"],
                    (byte[])r["sealed_bytes"],
                    (byte[])r["payload_digest"],
                    Convert.ToInt32(r["attempt_count"]),
                    Convert.ToInt64(r["next_retry_at"]),
                    (string)r["status"],
                    Convert.ToInt64(r["created_at"])));
            }
            return list;
        });
    }

    public bool TryUpdateConversation(ConversationEntry expected, ConversationEntry next)
    {
        if (expected.Id != next.Id || expected.ContactId != next.ContactId || expected.PeerAccountId is null)
            throw new ArgumentException("Conversation identity changed.", nameof(next));

        return RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE conversations SET is_pinned = $pin, is_muted = $mute, is_archived = $archive
                WHERE chat_id = $id AND peer_account_id = $peer AND is_pinned = $oldPin
                    AND is_muted = $oldMute AND is_archived = $oldArchive;
                """;
            cmd.Parameters.AddWithValue("$id", expected.Id);
            cmd.Parameters.AddWithValue("$peer", Convert.FromHexString(expected.PeerAccountId));
            cmd.Parameters.AddWithValue("$oldPin", expected.IsPinned);
            cmd.Parameters.AddWithValue("$oldMute", expected.IsMuted);
            cmd.Parameters.AddWithValue("$oldArchive", expected.IsArchived);
            cmd.Parameters.AddWithValue("$pin", next.IsPinned);
            cmd.Parameters.AddWithValue("$mute", next.IsMuted);
            cmd.Parameters.AddWithValue("$archive", next.IsArchived);
            return cmd.ExecuteNonQuery() == 1;
        });
    }

    public void SaveDraft(string chatId, string draftText, long nowUnixSeconds) =>
        WriteDraft(chatId, draftText, nowUnixSeconds, null);

    internal bool WriteDraft(string chatId, string draftText, long nowUnixSeconds, string? expected)
    {
        return RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            if (expected is not null)
            {
                cmd.CommandText = """
                    SELECT COALESCE(d.draft_text, '') FROM conversations c
                    LEFT JOIN drafts d ON d.chat_id = c.chat_id WHERE c.chat_id = $chat;
                    """;
                cmd.Parameters.AddWithValue("$chat", chatId);
                if (cmd.ExecuteScalar() is not string current || current != expected) return false;
                cmd.Parameters.Clear();
            }
            if (string.IsNullOrEmpty(draftText))
            {
                cmd.CommandText = "DELETE FROM drafts WHERE chat_id = $cid;";
                cmd.Parameters.AddWithValue("$cid", chatId);
            }
            else
            {
                cmd.CommandText = """
                    INSERT INTO drafts(chat_id, draft_text, updated_at) VALUES($cid, $txt, $ts)
                    ON CONFLICT(chat_id) DO UPDATE SET draft_text = excluded.draft_text, updated_at = excluded.updated_at;
                    """;
                cmd.Parameters.AddWithValue("$cid", chatId);
                cmd.Parameters.AddWithValue("$txt", draftText);
                cmd.Parameters.AddWithValue("$ts", nowUnixSeconds);
            }
            cmd.ExecuteNonQuery();
            return true;
        });
    }

    public WorkspaceSnapshot BuildWorkspaceSnapshot(bool isOnline, bool hasMissingProof)
    {
        return RunRead(conn =>
        {
            string acctHandle = "";
            string acctDisplay = "";
            byte[]? ownDevId = null;
            byte[]? ownAccountId = null;

            using (var acc = conn.CreateCommand())
            {
                acc.CommandText = "SELECT account_id, handle, display_name, own_device_id FROM account_meta WHERE id = 1;";
                using var r = acc.ExecuteReader();
                if (r.Read())
                {
                    acctHandle = (string)r["handle"];
                    acctDisplay = (string)r["display_name"];
                    ownAccountId = (byte[])r["account_id"];
                    ownDevId = (byte[])r["own_device_id"];
                }
            }

            var contactsById = new Dictionary<string, StoredContact>(StringComparer.Ordinal);
            var friends = new List<FriendEntry>();
            using (var cc = conn.CreateCommand())
            {
                cc.CommandText = "SELECT * FROM contacts ORDER BY display_name ASC;";
                using var r = cc.ExecuteReader();
                while (r.Read())
                {
                    var c = ReadContact(r);
                    string key = Convert.ToHexString(c.AccountId);
                    contactsById[key] = c;
                    if (Convert.ToInt32(r["is_friend"]) != 0)
                    {
                        friends.Add(new FriendEntry(
                            key,
                            c.DisplayName,
                            c.Handle,
                            InitialOf(c.DisplayName),
                            c.Trust,
                            c.VerificationFingerprint,
                            c.AddedNote,
                            HasExistingChat: false));
                    }
                }
            }

            var conversations = new List<ConversationEntry>();
            using (var convCmd = conn.CreateCommand())
            {
                convCmd.CommandText = "SELECT c.*, d.draft_text FROM conversations c LEFT JOIN drafts d ON d.chat_id = c.chat_id ORDER BY c.is_pinned DESC, c.last_activity DESC, c.chat_id;";
                using var cr = convCmd.ExecuteReader();
                while (cr.Read())
                {
                    string chatId = (string)cr["chat_id"];
                    string peerKey = Convert.ToHexString((byte[])cr["peer_account_id"]);
                    contactsById.TryGetValue(peerKey, out var peer);

                    var messages = LoadMessagesForChat(conn, chatId, acctDisplay, peer?.DisplayName ?? "Contact", ownAccountId);
                    int unread = messages.Count(m => m.IsUnread);
                    var last = messages.Count > 0 ? messages[^1] : null;

                    conversations.Add(new ConversationEntry(
                        chatId,
                        peer?.DisplayName ?? peerKey[..8],
                        peer?.Handle ?? "",
                        InitialOf(peer?.DisplayName ?? "?"),
                        last?.Body ?? "",
                        last?.Timestamp ?? "",
                        unread,
                        Convert.ToInt32(cr["is_pinned"]) != 0,
                        Convert.ToInt32(cr["is_muted"]) != 0,
                        Convert.ToInt32(cr["is_archived"]) != 0,
                        peer?.Trust ?? FriendTrustState.PendingVerification,
                        null,
                        messages,
                        peerKey,
                        cr["draft_text"] as string ?? ""));
                }
            }

            var peers = conversations.Select(c => c.ContactId).ToHashSet(StringComparer.Ordinal);
            for (int i = 0; i < friends.Count; i++)
                friends[i] = friends[i] with { HasExistingChat = peers.Contains(friends[i].Id) };

            var devices = new List<DeviceEntry>();
            using (var devCmd = conn.CreateCommand())
            {
                devCmd.CommandText = "SELECT * FROM devices ORDER BY added_at ASC;";
                using var dr = devCmd.ExecuteReader();
                while (dr.Read())
                {
                    byte[] devId = (byte[])dr["device_id"];
                    bool isCurrent = ownDevId is not null && devId.AsSpan().SequenceEqual(ownDevId);
                    long added = Convert.ToInt64(dr["added_at"]);
                    devices.Add(new DeviceEntry(
                        Convert.ToHexString(devId),
                        (string)dr["label"],
                        isCurrent,
                        Convert.ToInt32(dr["is_approving"]) != 0,
                        DateTimeOffset.FromUnixTimeSeconds(added).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        "Not checked",
                        Convert.ToInt32(dr["pending_removal"]) != 0));
                }
            }

            return new WorkspaceSnapshot(
                acctHandle,
                acctDisplay,
                isOnline,
                hasMissingProof,
                conversations,
                friends,
                [],
                devices);
        });
    }

    private static List<MessageEntry> LoadMessagesForChat(
        SqliteConnection conn,
        string chatId,
        string ownName,
        string peerName,
        byte[]? ownAccountId)
    {
        var list = new List<MessageEntry>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT * FROM events WHERE chat_id = $cid AND is_deleted_local = 0 AND event_type <> 'receipt' ORDER BY created_at ASC, logical_seq ASC, event_id ASC;";
        cmd.Parameters.AddWithValue("$cid", chatId);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            byte[] author = (byte[])r["author_account_id"];
            bool isOwn = ownAccountId is not null && author.AsSpan().SequenceEqual(ownAccountId);
            long ts = Convert.ToInt64(r["created_at"]);
            var local = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime();
            string timeText = local.ToString("HH:mm", CultureInfo.InvariantCulture);

            list.Add(new MessageEntry(
                (string)r["event_id"],
                isOwn ? ownName : peerName,
                (string)r["body_text"],
                timeText,
                isOwn,
                Convert.ToInt32(r["is_unread"]) != 0,
                (MessageDeliveryState)Convert.ToInt32(r["delivery_state"]),
                local.Date == DateTime.Today ? "Today" : local.ToString("d", CultureInfo.CurrentCulture)));
        }
        return list;
    }

    private static StoredContact ReadContact(SqliteDataReader r) => new(
        (byte[])r["account_id"],
        (byte[])r["recovery_pub"],
        (string)r["handle"],
        (string)r["display_name"],
        (FriendTrustState)Convert.ToInt32(r["trust_state"]),
        r["inbox_write_cap"] == DBNull.Value ? null : (byte[])r["inbox_write_cap"],
        r["inbox_read_cap"] == DBNull.Value ? null : (byte[])r["inbox_read_cap"],
        (string)r["fingerprint"],
        r["added_note"] == DBNull.Value ? null : (string)r["added_note"],
        Convert.ToInt64(r["updated_at"]));

    private static bool InsertEventInternal(SqliteConnection conn, SqliteTransaction tx, StoredChatEvent e)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO events(event_id, chat_id, author_account_id, author_device_id, logical_seq, event_type, body_text, reply_to_id, delivery_state, created_at, expires_at, is_unread, is_deleted_local)
            VALUES($eid, $cid, $aaid, $adev, $seq, $etype, $body, $reply, $ds, $ts, $exp, $unr, $del)
            ON CONFLICT(event_id) DO NOTHING;
            """;
        cmd.Parameters.AddWithValue("$eid", e.EventId);
        cmd.Parameters.AddWithValue("$cid", e.ChatId);
        cmd.Parameters.AddWithValue("$aaid", e.AuthorAccountId);
        cmd.Parameters.AddWithValue("$adev", e.AuthorDeviceId);
        cmd.Parameters.AddWithValue("$seq", e.LogicalSequence);
        cmd.Parameters.AddWithValue("$etype", e.EventType);
        cmd.Parameters.AddWithValue("$body", e.BodyText);
        cmd.Parameters.AddWithValue("$reply", (object?)e.ReplyToEventId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ds", (int)e.DeliveryState);
        cmd.Parameters.AddWithValue("$ts", e.CreatedAtUnixSeconds);
        cmd.Parameters.AddWithValue("$exp", (object?)e.ExpiresAtUnixSeconds ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$unr", e.IsUnread ? 1 : 0);
        cmd.Parameters.AddWithValue("$del", e.IsDeletedLocal ? 1 : 0);
        return cmd.ExecuteNonQuery() == 1;
    }

    private static void UpdateMlsStateInternal(
        SqliteConnection conn,
        SqliteTransaction tx,
        string gidHex,
        long epoch,
        byte[] stateBlob,
        int sentDelta,
        long nowUnixSeconds)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO mls_groups(group_id_hex, epoch, state_blob, sent_since_update, last_update_at, updated_at)
            VALUES($gid, $ep, $blob, $sent, $now, $now)
            ON CONFLICT(group_id_hex) DO UPDATE SET
                epoch = excluded.epoch,
                state_blob = excluded.state_blob,
                sent_since_update = mls_groups.sent_since_update + $sent,
                updated_at = excluded.updated_at;
            """;
        cmd.Parameters.AddWithValue("$gid", gidHex);
        cmd.Parameters.AddWithValue("$ep", epoch);
        cmd.Parameters.AddWithValue("$blob", stateBlob);
        cmd.Parameters.AddWithValue("$sent", sentDelta);
        cmd.Parameters.AddWithValue("$now", nowUnixSeconds);
        cmd.ExecuteNonQuery();
    }

    private static void TouchConversationInternal(SqliteConnection conn, SqliteTransaction tx, string chatId, long nowUnixSeconds)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE conversations SET last_activity = MAX(last_activity, $ts) WHERE chat_id = $cid;";
        cmd.Parameters.AddWithValue("$ts", nowUnixSeconds);
        cmd.Parameters.AddWithValue("$cid", chatId);
        cmd.ExecuteNonQuery();
    }

    private static string InitialOf(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "?";
        foreach (var rune in name.Trim().EnumerateRunes())
            return rune.ToString().ToUpperInvariant();
        return "?";
    }
}
