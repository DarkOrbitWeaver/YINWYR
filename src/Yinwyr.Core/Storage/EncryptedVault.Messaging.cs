using System.Globalization;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Storage;

internal enum DeliveryDedupStatus
{
    New = 0,
    AlreadyProcessedSameDigest = 1,
    DigestOrGroupConflict = 2
}

internal enum ReceivedCommitResult
{
    Committed = 0,
    DuplicateDelivery = 1,
    DuplicateEventId = 2,
    SuppressedDeleted = 3,
    Conflict = 4
}

public sealed partial class EncryptedVault
{
    internal SemaphoreSlim MessagingGate { get; } = new(1, 1);

    public void UpsertContact(StoredContact contact, bool isFriend = true)
    {
        RunWriteTransaction((conn, tx) =>
        {
            bool rootChanged = false;
            using (var prev = conn.CreateCommand())
            {
                prev.Transaction = tx;
                prev.CommandText = "SELECT recovery_pub FROM contacts WHERE account_id = $aid;";
                prev.Parameters.AddWithValue("$aid", contact.AccountId);
                if (prev.ExecuteScalar() is byte[] oldRoot && !oldRoot.AsSpan().SequenceEqual(contact.RecoveryPublicKey))
                    rootChanged = true;
            }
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
            if (rootChanged || !isFriend)
            {
                using var removeAlias = conn.CreateCommand();
                removeAlias.Transaction = tx;
                removeAlias.CommandText = "DELETE FROM contact_aliases WHERE account_id=$aid;";
                removeAlias.Parameters.AddWithValue("$aid", contact.AccountId);
                removeAlias.ExecuteNonQuery();
            }
            if (rootChanged || contact.Trust != FriendTrustState.Verified)
                DeletePreviousReceiveForPeerInternal(conn, tx, contact.AccountId, Math.Max(0, contact.UpdatedAtUnixSeconds));
        });
    }

    public bool SetContactTrust(ReadOnlySpan<byte> accountId, FriendTrustState trust, long nowUnixSeconds)
    {
        byte[] aid = accountId.ToArray();
        return RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = trust == FriendTrustState.Verified
                ? "UPDATE contacts SET trust_state = $trust, updated_at = $ts, is_new_person = 0 WHERE account_id = $aid;"
                : "UPDATE contacts SET trust_state = $trust, updated_at = $ts WHERE account_id = $aid;";
            cmd.Parameters.AddWithValue("$trust", (int)trust);
            cmd.Parameters.AddWithValue("$ts", nowUnixSeconds);
            cmd.Parameters.AddWithValue("$aid", aid);
            bool updated = cmd.ExecuteNonQuery() == 1;
            if (updated && trust != FriendTrustState.Verified)
                DeletePreviousReceiveForPeerInternal(conn, tx, aid, Math.Max(0, nowUnixSeconds));
            return updated;
        });
    }

    public bool SetContactFriend(ReadOnlySpan<byte> accountId, bool isFriend, long nowUnixSeconds)
    {
        byte[] aid = accountId.ToArray();
        return RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            // Adding someone is a local choice about the Friends list. It never changes how far their identity was checked.
            cmd.CommandText = """
                UPDATE contacts SET is_friend = $friend, updated_at = $ts,
                    is_new_person = CASE WHEN $friend = 1 THEN 0 ELSE is_new_person END
                WHERE account_id = $aid;
                """;
            cmd.Parameters.AddWithValue("$friend", isFriend ? 1 : 0);
            cmd.Parameters.AddWithValue("$ts", nowUnixSeconds);
            cmd.Parameters.AddWithValue("$aid", aid);
            return cmd.ExecuteNonQuery() == 1;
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

    public void EnsureConversation(StoredConversation conv) =>
        RunWriteTransaction((conn, tx) => EnsureConversationInternal(conn, tx, conv));

    private static void EnsureConversationInternal(SqliteConnection conn, SqliteTransaction tx, StoredConversation conv)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO conversations(chat_id, peer_account_id, group_id_hex, is_pinned, is_muted, is_archived, last_activity, conversation_kind)
            VALUES($cid, $peer, $gid, $pin, $mute, $arch, $ts, $kind)
            ON CONFLICT(chat_id) DO UPDATE SET
                last_activity = MAX(conversations.last_activity, excluded.last_activity)
            WHERE conversations.peer_account_id = excluded.peer_account_id
              AND conversations.group_id_hex = excluded.group_id_hex
              AND conversations.conversation_kind = excluded.conversation_kind;
            """;
        cmd.Parameters.AddWithValue("$cid", conv.ChatId);
        cmd.Parameters.AddWithValue("$peer", conv.PeerAccountId);
        cmd.Parameters.AddWithValue("$gid", Convert.ToHexString(conv.GroupId));
        cmd.Parameters.AddWithValue("$pin", conv.IsPinned ? 1 : 0);
        cmd.Parameters.AddWithValue("$mute", conv.IsMuted ? 1 : 0);
        cmd.Parameters.AddWithValue("$arch", conv.IsArchived ? 1 : 0);
        cmd.Parameters.AddWithValue("$ts", conv.LastActivityUnixSeconds);
        cmd.Parameters.AddWithValue("$kind", (int)conv.Kind);
        if (cmd.ExecuteNonQuery() != 1)
            throw new InvalidOperationException("Conversation belongs to a different peer or group.");
    }

    public void AdvanceInboxCursor(ReadOnlySpan<byte> deviceId, long sequence)
    {
        if (sequence <= 0) return;
        byte[] dev = deviceId.ToArray();
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO inbox_state(device_id, last_acked_seq) VALUES($dev, $seq)
                ON CONFLICT(device_id) DO UPDATE SET last_acked_seq = MAX(inbox_state.last_acked_seq, excluded.last_acked_seq);
                """;
            cmd.Parameters.AddWithValue("$dev", dev);
            cmd.Parameters.AddWithValue("$seq", sequence);
            cmd.ExecuteNonQuery();
        });
    }

    public int MarkConversationRead(string chatId)
    {
        return RunWriteTransaction((conn, tx) =>
        {
            byte[]? owner = ReadConversationSyncOwner(conn, tx, chatId);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE events SET is_unread = 0 WHERE chat_id = $cid AND is_unread != 0;";
            cmd.Parameters.AddWithValue("$cid", chatId);
            return MarkReadAndQueue(conn, tx, cmd, chatId, owner);
        });
    }

    public int MarkVisibleMessagesRead(string chatId, IReadOnlyList<string> eventIds)
    {
        if (eventIds.Count is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(eventIds));
        return RunWriteTransaction((conn, tx) =>
        {
            byte[]? owner = ReadConversationSyncOwner(conn, tx, chatId);
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$chat", chatId);
            var parameters = new string[eventIds.Count];
            for (int i = 0; i < eventIds.Count; i++)
            {
                parameters[i] = $"$event{i}";
                cmd.Parameters.AddWithValue(parameters[i], eventIds[i]);
            }
            cmd.CommandText = "UPDATE events SET is_unread=0 WHERE chat_id=$chat AND is_unread=1 " +
                $"AND is_deleted_local=0 AND event_type NOT IN ('receipt','control') AND event_id IN ({string.Join(',', parameters)});";
            MarkReadAndQueue(conn, tx, cmd, chatId, owner);
            return CountUnreadMessages(conn, chatId, tx);
        });
    }

    public bool DeleteLocalMessage(string chatId, string eventId, long nowUnixSeconds) =>
        DeleteLocalMessages(chatId, [eventId], nowUnixSeconds);

    internal static void RequireForwardSourceInTx(SqliteConnection conn, SqliteTransaction tx, string chatId, string eventId, string body)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT 1 FROM events e JOIN conversations c ON c.chat_id=e.chat_id
            WHERE e.chat_id=$chat AND e.event_id=$event AND e.event_type='text' AND e.is_deleted_local=0
                AND e.is_withdrawn=0 AND e.expires_at IS NULL AND c.is_hidden_local=0 AND e.body_text=$body COLLATE BINARY;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$event", eventId);
        cmd.Parameters.AddWithValue("$body", body);
        if (cmd.ExecuteScalar() is null) throw new InvalidOperationException("The source message changed or is no longer available.");
    }

    public bool DeleteLocalMessages(string chatId, IReadOnlyList<string> eventIds, long nowUnixSeconds)
    {
        if (eventIds.Count is < 1 or > 100 || eventIds.Any(id => string.IsNullOrEmpty(id) || id.Length > 128) ||
            eventIds.Distinct(StringComparer.Ordinal).Count() != eventIds.Count) return false;
        return RunWriteTransaction((conn, tx) =>
        {
            // Validate the whole selection before changing any message.
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT 1 FROM events WHERE chat_id=$cid AND event_id=$eid AND event_type<>'receipt' AND is_deleted_local=0;";
            cmd.Parameters.AddWithValue("$cid", chatId);
            var id = cmd.Parameters.AddWithValue("$eid", "");
            foreach (string eventId in eventIds)
            {
                id.Value = eventId;
                if (cmd.ExecuteScalar() is null) return false;
            }
            foreach (string eventId in eventIds)
                DeleteLocalMessageInTx(conn, tx, chatId, eventId, nowUnixSeconds);
            return true;
        });
    }

    private static void DeleteLocalMessageInTx(SqliteConnection conn, SqliteTransaction tx, string chatId, string eventId, long nowUnixSeconds)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE events SET is_deleted_local=1,is_unread=0,body_text=''
                WHERE chat_id=$cid AND event_id=$eid AND event_type<>'receipt';
            INSERT INTO deleted_suppression(event_id,chat_id,suppressed_at) VALUES($eid,$cid,$ts)
                ON CONFLICT(event_id) DO NOTHING;
            DELETE FROM event_reactions WHERE event_id=$eid;
            """;
        cmd.Parameters.AddWithValue("$cid", chatId);
        cmd.Parameters.AddWithValue("$eid", eventId);
        cmd.Parameters.AddWithValue("$ts", nowUnixSeconds);
        if (cmd.ExecuteNonQuery() < 1) throw new InvalidOperationException("Selected message disappeared.");
        cmd.CommandText = """
            UPDATE pending_text_sends SET delivery_state=$failed, reason=$reason
            WHERE chat_id=$cid AND reply_to_id=$eid AND delivery_state<>$failed;
            """;
        cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
        cmd.Parameters.AddWithValue("$reason", ReplyTargetUnavailableMessage);
        cmd.ExecuteNonQuery();
        PurgeDeletedEventIfSettledInTx(conn, tx, eventId);
    }

    internal DeliveryDedupStatus ClassifyDelivery(byte[] deliveryId, byte[]? groupId, byte[] digest)
    {
        string delivHex = Convert.ToHexString(deliveryId);
        string expectedGroupHex = groupId is { Length: > 0 } ? Convert.ToHexString(groupId) : "";
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT group_id_hex, digest FROM delivery_dedup WHERE delivery_id_hex = $id;";
            cmd.Parameters.AddWithValue("$id", delivHex);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return DeliveryDedupStatus.New;

            string savedGroup = (string)r["group_id_hex"];
            byte[]? savedDigest = r["digest"] == DBNull.Value ? null : (byte[])r["digest"];
            if (savedDigest is null || !savedDigest.AsSpan().SequenceEqual(digest))
                return DeliveryDedupStatus.DigestOrGroupConflict;

            if (savedGroup.Length > 0 && expectedGroupHex.Length > 0 && !string.Equals(savedGroup, expectedGroupHex, StringComparison.Ordinal))
                return DeliveryDedupStatus.DigestOrGroupConflict;

            return DeliveryDedupStatus.AlreadyProcessedSameDigest;
        });
    }

    internal bool RecordQuarantinedEnvelope(
        byte[] deliveryId,
        byte[]? groupId,
        byte[] digest,
        long sequence,
        string status,
        long nowUnixSeconds)
    {
        string delivHex = Convert.ToHexString(deliveryId);
        string gidHex = groupId is { Length: > 0 } ? Convert.ToHexString(groupId) : "";
        return RunWriteTransaction((conn, tx) =>
            TryInsertDedupInternal(conn, tx, delivHex, gidHex, digest, sequence, status, nowUnixSeconds));
    }

    internal void CommitSealedSend(
        StoredConversation conversation,
        StoredChatEvent chatEvent,
        IReadOnlyList<StoredOutboxAttempt> attempts,
        MlsGroupSession updatedSession,
        long nowUnixSeconds,
        DirectAuthorityGuard authority,
        MlsSessionToken token,
        bool clearMatchingDraft = true,
        Action<SqliteConnection, SqliteTransaction>? localMutation = null,
        long draftRevision = 0)
    {
        byte[] blob = updatedSession.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn, tx) =>
            {
                VerifyDirectAuthorityInTx(conn, tx, authority);
                EnsureConversationInternal(conn, tx, conversation);
                if (chatEvent.ReplyToEventId is not null && chatEvent.EventType is "text" or "attachment" &&
                    !ReplyTargetExistsInTx(conn, tx, chatEvent.ChatId, chatEvent.ReplyToEventId))
                    throw new InvalidOperationException(ReplyTargetUnavailableMessage);
                if (!InsertEventInternal(conn, tx, chatEvent))
                    throw new InvalidOperationException("Outgoing event ID already exists.");
                using (var pending = conn.CreateCommand())
                {
                    pending.Transaction = tx;
                    pending.CommandText = """
                        DELETE FROM pending_text_sends WHERE event_id = $eid;
                        DELETE FROM pending_attachment_sends WHERE event_id = $eid;
                        """;
                    pending.Parameters.AddWithValue("$eid", chatEvent.EventId);
                    pending.ExecuteNonQuery();
                }
                // A control deferred while this event was still a pending send
                // (for example our own reaction to it) resolves on seal, as on receive.
                ResolvePendingControlsInTx(conn, tx, chatEvent.ChatId, chatEvent.EventId);
                RevealConversationInTx(conn, tx, chatEvent.ChatId);
                localMutation?.Invoke(conn, tx);

                if (clearMatchingDraft)
                    ClearMatchingDraftInTx(conn, tx, chatEvent.ChatId, chatEvent.BodyText, draftRevision);

                foreach (var outbox in attempts)
                    InsertAttempt(conn, tx, outbox);

                PersistMlsSessionInTx(conn, tx, updatedSession, blob, null, sentDelta: 1, nowUnixSeconds,
                    Math.Max(authority.OwnWitnessTimestamp, authority.PeerWitnessTimestamp),
                    token, requireNoPendingAdvance: true);
                TouchConversationInternal(conn, tx, chatEvent.ChatId, nowUnixSeconds);
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
        }
    }

    internal void CommitControlOutbox(
        StoredConversation conversation,
        StoredChatEvent hiddenControl,
        IReadOnlyList<StoredOutboxAttempt> attempts,
        MlsGroupSession updatedSession,
        long nowUnixSeconds,
        DirectAuthorityGuard authority,
        MlsSessionToken token,
        Action<SqliteConnection, SqliteTransaction>? localMutation = null)
    {
        byte[] blob = updatedSession.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn, tx) =>
            {
                VerifyDirectAuthorityInTx(conn, tx, authority);
                EnsureConversationInternal(conn, tx, conversation);
                localMutation?.Invoke(conn, tx);
                if (!InsertEventInternal(conn, tx, hiddenControl))
                    throw new InvalidOperationException("Control event ID already exists.");
                foreach (var outbox in attempts)
                    InsertAttempt(conn, tx, outbox);
                PersistMlsSessionInTx(conn, tx, updatedSession, blob, null, sentDelta: 1, nowUnixSeconds,
                    Math.Max(authority.OwnWitnessTimestamp, authority.PeerWitnessTimestamp),
                    token, requireNoPendingAdvance: true);
                TouchConversationInternal(conn, tx, conversation.ChatId, nowUnixSeconds);
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
        }
    }

    internal IReadOnlyList<(string EventId, string TargetEventId)> ReadReceiptsWithoutAttempts(string groupIdHex) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT e.event_id, e.reply_to_id FROM events e JOIN conversations c ON c.chat_id = e.chat_id
            WHERE c.group_id_hex = $gid AND e.event_type = 'receipt'
              AND NOT EXISTS (SELECT 1 FROM outbox_attempts o WHERE o.event_id = e.event_id)
            LIMIT 64;
            """;
        cmd.Parameters.AddWithValue("$gid", groupIdHex);
        using var r = cmd.ExecuteReader();
        var receipts = new List<(string, string)>();
        while (r.Read()) receipts.Add((r.GetString(0), r.GetString(1)));
        return receipts;
    });

    internal void CommitReceiptAttempts(IReadOnlyList<StoredOutboxAttempt> attempts, int receipts, MlsGroupSession updatedSession,
        long nowUnixSeconds, DirectAuthorityGuard authority, MlsSessionToken token)
    {
        byte[] blob = updatedSession.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn, tx) =>
            {
                VerifyDirectAuthorityInTx(conn, tx, authority);
                foreach (var attempt in attempts) InsertAttempt(conn, tx, attempt);
                PersistMlsSessionInTx(conn, tx, updatedSession, blob, null, receipts, nowUnixSeconds,
                    Math.Max(authority.OwnWitnessTimestamp, authority.PeerWitnessTimestamp), token, requireNoPendingAdvance: true);
            });
        }
        finally { CryptographicOperations.ZeroMemory(blob); }
    }

    internal ReceivedCommitResult CommitReceivedEvent(
        byte[] deliveryId,
        byte[] digest,
        long sequence,
        StoredConversation conversation,
        StoredChatEvent chatEvent,
        Func<MlsGroupSession, (StoredChatEvent Receipt, List<StoredOutboxAttempt> Attempts)>? sealReceipt,
        MlsGroupSession updatedSession,
        MlsReceiveMetadata metadata,
        long nowUnixSeconds,
        DirectAuthorityGuard authority,
        MlsSessionToken token,
        byte[]? attachmentManifest = null)
    {
        string delivHex = Convert.ToHexString(deliveryId);
        string gidHex = Convert.ToHexString(updatedSession.GroupContext.GroupId);
        long witnessFloor = Math.Max(authority.OwnWitnessTimestamp, authority.PeerWitnessTimestamp);
        byte[]? prevBlob = updatedSession.PreviousReceiveChanged ? updatedSession.ExportPreviousReceiveState() : null;
        byte[]? activeBlob = null;
        try
        {
            var result = RunWriteTransaction((conn, tx) =>
            {
                VerifyDirectAuthorityInTx(conn, tx, authority);
                var existing = CheckDedupInTx(conn, tx, delivHex, gidHex, digest);
                if (existing == DeliveryDedupStatus.AlreadyProcessedSameDigest)
                    return ReceivedCommitResult.DuplicateDelivery;
                if (existing == DeliveryDedupStatus.DigestOrGroupConflict)
                    return ReceivedCommitResult.Conflict;

                using (var sup = conn.CreateCommand())
                {
                    sup.Transaction = tx;
                    sup.CommandText = "SELECT COUNT(*) FROM deleted_suppression WHERE event_id = $eid;";
                    sup.Parameters.AddWithValue("$eid", chatEvent.EventId);
                    if (Convert.ToInt64(sup.ExecuteScalar()) > 0)
                    {
                        TryInsertDedupInternal(conn, tx, delivHex, gidHex, digest, sequence, "suppressed", nowUnixSeconds);
                        activeBlob = updatedSession.ActiveStateChanged ? updatedSession.ExportSnapshot() : null;
                        PersistMlsSessionInTx(conn, tx, updatedSession, activeBlob, prevBlob, sentDelta: 0,
                            nowUnixSeconds, witnessFloor, token, requireNoPendingAdvance: true);
                        ApplyReceiveMetadataGapsInTx(conn, tx, gidHex, metadata, nowUnixSeconds);
                        return ReceivedCommitResult.SuppressedDeleted;
                    }
                }

                using (var ev = conn.CreateCommand())
                {
                    ev.Transaction = tx;
                    ev.CommandText = "SELECT chat_id, author_account_id FROM events WHERE event_id = $eid;";
                    ev.Parameters.AddWithValue("$eid", chatEvent.EventId);
                    using var r = ev.ExecuteReader();
                    if (r.Read())
                    {
                        string existingChat = (string)r["chat_id"];
                        byte[] existingAuthor = (byte[])r["author_account_id"];
                        r.Close();
                        bool sameOrigin = existingChat == chatEvent.ChatId &&
                                          existingAuthor.AsSpan().SequenceEqual(chatEvent.AuthorAccountId);
                        TryInsertDedupInternal(conn, tx, delivHex, gidHex, digest, sequence,
                            sameOrigin ? "duplicate_event" : "conflict", nowUnixSeconds);
                        activeBlob = updatedSession.ActiveStateChanged ? updatedSession.ExportSnapshot() : null;
                        PersistMlsSessionInTx(conn, tx, updatedSession, activeBlob, prevBlob, sentDelta: 0,
                            nowUnixSeconds, witnessFloor, token, requireNoPendingAdvance: true);
                        ApplyReceiveMetadataGapsInTx(conn, tx, gidHex, metadata, nowUnixSeconds);
                        return sameOrigin ? ReceivedCommitResult.DuplicateEventId : ReceivedCommitResult.Conflict;
                    }
                }

                EnsureConversationInternal(conn, tx, conversation);
                if (!TryInsertDedupInternal(conn, tx, delivHex, gidHex, digest, sequence, "processed", nowUnixSeconds))
                    throw new InvalidOperationException("Delivery deduplication conflicted.");
                if (!InsertEventInternal(conn, tx, chatEvent))
                    throw new InvalidDataException("Conflicting message identity.");
                if (attachmentManifest is not null)
                    InsertMessageAttachmentInTx(conn, tx, chatEvent.EventId, updatedSession.GroupContext.GroupId, attachmentManifest);
                ResolvePendingControlsInTx(conn, tx, chatEvent.ChatId, chatEvent.EventId);
                if (chatEvent.EventType is "text" or "attachment")
                {
                    using var reveal = conn.CreateCommand();
                    reveal.Transaction = tx;
                    reveal.CommandText = """
                        UPDATE conversations SET is_hidden_local=0 WHERE chat_id=$chat AND EXISTS
                            (SELECT 1 FROM events WHERE event_id=$event AND is_withdrawn=0 AND is_deleted_local=0);
                        """;
                    reveal.Parameters.AddWithValue("$chat", chatEvent.ChatId);
                    reveal.Parameters.AddWithValue("$event", chatEvent.EventId);
                    reveal.ExecuteNonQuery();
                }

                // Seal the receipt only after confirming the event is new so suppressed or
                // duplicate events do not burn a current-epoch sender generation.
                int sentDelta = 0;
                if (sealReceipt is not null)
                {
                    var (receipt, attempts) = sealReceipt(updatedSession);
                    if (!InsertEventInternal(conn, tx, receipt))
                        throw new InvalidDataException("Conflicting receipt identity.");
                    foreach (var attempt in attempts) InsertAttempt(conn, tx, attempt);
                    if (attempts.Count > 0) sentDelta = 1;
                }

                activeBlob = updatedSession.ActiveStateChanged ? updatedSession.ExportSnapshot() : null;
                PersistMlsSessionInTx(conn, tx, updatedSession, activeBlob, prevBlob, sentDelta,
                    nowUnixSeconds, witnessFloor, token, requireNoPendingAdvance: true);
                ApplyReceiveMetadataGapsInTx(conn, tx, gidHex, metadata, nowUnixSeconds);
                TouchConversationInternal(conn, tx, chatEvent.ChatId, nowUnixSeconds);
                return ReceivedCommitResult.Committed;
            });
            if (result == ReceivedCommitResult.Committed && chatEvent is { IsUnread: true, EventType: "text" or "attachment" })
                NoteNewMessage(chatEvent.ChatId);
            return result;
        }
        finally
        {
            if (activeBlob is not null) CryptographicOperations.ZeroMemory(activeBlob);
            if (prevBlob is not null) CryptographicOperations.ZeroMemory(prevBlob);
        }
    }

    // An edit, withdrawal or reaction. Returns false when it changes nothing here.
    internal bool CommitMessageChange(
        byte[] deliveryId,
        byte[] digest,
        long sequence,
        string chatId,
        byte[] authorAccountId,
        ApplicationEventKind kind,
        string targetEventId,
        string text,
        long order,
        string mutationId,
        long changedAtUnixSeconds,
        MlsGroupSession updatedSession,
        MlsReceiveMetadata metadata,
        long nowUnixSeconds,
        DirectAuthorityGuard authority,
        MlsSessionToken token)
    {
        string delivHex = Convert.ToHexString(deliveryId);
        string gidHex = Convert.ToHexString(updatedSession.GroupContext.GroupId);
        string status = kind switch
        {
            ApplicationEventKind.EditMessage => "edit",
            ApplicationEventKind.WithdrawMessage => "withdraw",
            ApplicationEventKind.Reaction => "reaction",
            _ => throw new ArgumentOutOfRangeException(nameof(kind))
        };
        byte[]? activeBlob = updatedSession.ActiveStateChanged ? updatedSession.ExportSnapshot() : null;
        byte[]? prevBlob = updatedSession.PreviousReceiveChanged ? updatedSession.ExportPreviousReceiveState() : null;
        try
        {
            return RunWriteTransaction((conn, tx) =>
            {
                VerifyDirectAuthorityInTx(conn, tx, authority);
                if (CheckDedupInTx(conn, tx, delivHex, gidHex, digest) != DeliveryDedupStatus.New)
                    return false;

                bool applied = ApplyMessageControlInTx(conn, tx, chatId, targetEventId, authorAccountId,
                    kind, text, order, mutationId, changedAtUnixSeconds, deferMissing: true);
                TryInsertDedupInternal(conn, tx, delivHex, gidHex, digest, sequence, applied ? status : "ignored_" + status, nowUnixSeconds);
                PersistMlsSessionInTx(conn, tx, updatedSession, activeBlob, prevBlob, sentDelta: 0,
                    nowUnixSeconds, Math.Max(authority.OwnWitnessTimestamp, authority.PeerWitnessTimestamp),
                    token, requireNoPendingAdvance: true);
                ApplyReceiveMetadataGapsInTx(conn, tx, gidHex, metadata, nowUnixSeconds);
                return applied;
            });
        }
        finally
        {
            if (activeBlob is not null) CryptographicOperations.ZeroMemory(activeBlob);
            if (prevBlob is not null) CryptographicOperations.ZeroMemory(prevBlob);
        }
    }

    internal long? ReadReactionOrder(string chatId, string targetEventId, byte[] authorAccountId) =>
        RunRead<long?>(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COALESCE(er.updated_at, -1) FROM events e
                LEFT JOIN event_reactions er ON er.event_id = e.event_id AND er.author_account_id = $author
                WHERE e.event_id = $target AND e.chat_id = $chat AND e.event_type IN ('text','attachment')
                    AND e.is_withdrawn = 0 AND e.is_deleted_local = 0;
                """;
            cmd.Parameters.AddWithValue("$target", targetEventId);
            cmd.Parameters.AddWithValue("$chat", chatId);
            cmd.Parameters.AddWithValue("$author", authorAccountId);
            return cmd.ExecuteScalar() is long order ? order : null;
        });

    // Keep removals as empty reactions so delayed adds cannot make them visible again.
    internal static bool ApplyReactionInTx(SqliteConnection conn, SqliteTransaction tx, string chatId,
        string targetEventId, byte[] authorAccountId, string reactionText, long order, string mutationId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO event_reactions(event_id, author_account_id, reaction_text, updated_at, mutation_id)
            SELECT event_id, $author, $reaction, $order, $mutation FROM events
            WHERE event_id = $target AND chat_id = $chat AND event_type IN ('text','attachment')
                AND is_withdrawn = 0 AND is_deleted_local = 0
            ON CONFLICT(event_id, author_account_id) DO UPDATE SET
                reaction_text = excluded.reaction_text,
                updated_at = excluded.updated_at,
                mutation_id = excluded.mutation_id
            WHERE excluded.updated_at > event_reactions.updated_at OR
                (excluded.updated_at = event_reactions.updated_at AND excluded.mutation_id > event_reactions.mutation_id);
            """;
        cmd.Parameters.AddWithValue("$target", targetEventId);
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$author", authorAccountId);
        cmd.Parameters.AddWithValue("$reaction", reactionText);
        cmd.Parameters.AddWithValue("$order", order);
        cmd.Parameters.AddWithValue("$mutation", mutationId);
        return cmd.ExecuteNonQuery() == 1;
    }

    internal bool CommitReceipt(
        byte[] deliveryId,
        byte[] digest,
        long sequence,
        string eventId,
        string chatId,
        byte[] deviceId,
        MlsGroupSession session,
        MlsReceiveMetadata metadata,
        long now,
        DirectAuthorityGuard authority,
        MlsSessionToken token,
        bool isSibling = false)
    {
        byte[] groupId = session.GroupContext.GroupId;
        string groupHex = Convert.ToHexString(groupId);
        string delivHex = Convert.ToHexString(deliveryId);
        long witnessFloor = Math.Max(authority.OwnWitnessTimestamp, authority.PeerWitnessTimestamp);
        byte[]? activeBlob = session.ActiveStateChanged ? session.ExportSnapshot() : null;
        byte[]? prevBlob = session.PreviousReceiveChanged ? session.ExportPreviousReceiveState() : null;
        try
        {
            return RunWriteTransaction((conn, tx) =>
            {
                VerifyDirectAuthorityInTx(conn, tx, authority);
                if (CheckDedupInTx(conn, tx, delivHex, groupHex, digest) != DeliveryDedupStatus.New)
                    return false;

                using var check = conn.CreateCommand();
                check.Transaction = tx;
                check.CommandText = """
                    SELECT o.status FROM outbox_attempts o
                    JOIN events e ON e.event_id = o.event_id
                    WHERE e.event_type NOT IN ('receipt', 'control') AND o.event_id = $event AND o.group_id = $group
                      AND e.chat_id = $chat AND o.target_device_id = $device AND o.is_sibling=$sibling AND o.attempt_count > 0;
                    """;
                check.Parameters.AddWithValue("$event", eventId);
                check.Parameters.AddWithValue("$group", groupId);
                check.Parameters.AddWithValue("$chat", chatId);
                check.Parameters.AddWithValue("$device", deviceId);
                check.Parameters.AddWithValue("$sibling", isSibling ? 1 : 0);
                object? currentStatus = check.ExecuteScalar();
                if (currentStatus is null or DBNull)
                {
                    TryInsertDedupInternal(conn, tx, delivHex, groupHex, digest, sequence, "unknown_receipt", now);
                    PersistMlsSessionInTx(conn, tx, session, activeBlob, prevBlob, 0, now, witnessFloor, token, requireNoPendingAdvance: true);
                    ApplyReceiveMetadataGapsInTx(conn, tx, groupHex, metadata, now);
                    return false;
                }

                string statusText = (string)currentStatus;
                if (statusText == "Delivered")
                {
                    TryInsertDedupInternal(conn, tx, delivHex, groupHex, digest, sequence, "duplicate_receipt", now);
                    PersistMlsSessionInTx(conn, tx, session, activeBlob, prevBlob, 0, now, witnessFloor, token, requireNoPendingAdvance: true);
                    ApplyReceiveMetadataGapsInTx(conn, tx, groupHex, metadata, now);
                    return true;
                }

                TryInsertDedupInternal(conn, tx, delivHex, groupHex, digest, sequence, "receipt", now);

                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE outbox_attempts SET status = 'Delivered', sealed_bytes = X''
                    WHERE event_id = $event AND group_id = $group AND target_device_id = $device AND is_sibling=$sibling AND status NOT IN ('Delivered','RevokedTarget');
                    """;
                upd.Parameters.AddWithValue("$event", eventId);
                upd.Parameters.AddWithValue("$group", groupId);
                upd.Parameters.AddWithValue("$device", deviceId);
                upd.Parameters.AddWithValue("$sibling", isSibling ? 1 : 0);
                upd.ExecuteNonQuery();

                RecomputeEventDeliveryStateInternal(conn, tx, eventId);
                PersistMlsSessionInTx(conn, tx, session, activeBlob, prevBlob, 0, now, witnessFloor, token, requireNoPendingAdvance: true);
                ApplyReceiveMetadataGapsInTx(conn, tx, groupHex, metadata, now);
                return true;
            });
        }
        finally
        {
            if (activeBlob is not null) CryptographicOperations.ZeroMemory(activeBlob);
            if (prevBlob is not null) CryptographicOperations.ZeroMemory(prevBlob);
        }
    }

    internal bool CommitEphemeralEvent(
        byte[] deliveryId,
        byte[] digest,
        long sequence,
        string kindLabel,
        MlsGroupSession session,
        MlsReceiveMetadata metadata,
        long now,
        DirectAuthorityGuard authority,
        MlsSessionToken token,
        Action<SqliteConnection, SqliteTransaction>? onCommit = null)
    {
        byte[] groupId = session.GroupContext.GroupId;
        string groupHex = Convert.ToHexString(groupId);
        string delivHex = Convert.ToHexString(deliveryId);
        long witnessFloor = Math.Max(authority.OwnWitnessTimestamp, authority.PeerWitnessTimestamp);
        byte[]? activeBlob = session.ActiveStateChanged ? session.ExportSnapshot() : null;
        byte[]? prevBlob = session.PreviousReceiveChanged ? session.ExportPreviousReceiveState() : null;
        try
        {
            return RunWriteTransaction((conn, tx) =>
            {
                VerifyDirectAuthorityInTx(conn, tx, authority);
                if (CheckDedupInTx(conn, tx, delivHex, groupHex, digest) != DeliveryDedupStatus.New)
                    return false;
                TryInsertDedupInternal(conn, tx, delivHex, groupHex, digest, sequence, kindLabel, now);
                onCommit?.Invoke(conn, tx);
                PersistMlsSessionInTx(conn, tx, session, activeBlob, prevBlob, 0, now, witnessFloor, token, requireNoPendingAdvance: true);
                ApplyReceiveMetadataGapsInTx(conn, tx, groupHex, metadata, now);
                return true;
            });
        }
        finally
        {
            if (activeBlob is not null) CryptographicOperations.ZeroMemory(activeBlob);
            if (prevBlob is not null) CryptographicOperations.ZeroMemory(prevBlob);
        }
    }

    internal bool SaveEphemeralMlsSession(MlsGroupSession session, long nowUnixSeconds, long witnessFloor, MlsSessionToken token,
        Func<SqliteConnection, SqliteTransaction, bool>? authorize = null)
    {
        byte[] blob = session.ExportSnapshot();
        try
        {
            return RunWriteTransaction((conn, tx) =>
            {
                if (authorize is not null && !authorize(conn, tx)) return false;
                PersistMlsSessionInTx(conn, tx, session, blob, null, 0, nowUnixSeconds, witnessFloor, token, requireNoPendingAdvance: true);
                return true;
            });
        }
        finally { CryptographicOperations.ZeroMemory(blob); }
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

    internal bool TryMarkAttemptDispatching(string attemptId, string eventId, int nextAttemptCount, long nextRetryUnixSeconds)
    {
        return RunWriteTransaction((conn, tx) =>
        {
            using var ob = conn.CreateCommand();
            ob.Transaction = tx;
            ob.CommandText = """
                UPDATE outbox_attempts
                SET status = 'Uncertain', attempt_count = $cnt, next_retry_at = $next
                WHERE attempt_id = $aid AND event_id = $eid
                  AND status IN ('Sealed', 'Queued', 'WaitingProof', 'Uncertain');
                """;
            ob.Parameters.AddWithValue("$cnt", nextAttemptCount);
            ob.Parameters.AddWithValue("$next", nextRetryUnixSeconds);
            ob.Parameters.AddWithValue("$aid", attemptId);
            ob.Parameters.AddWithValue("$eid", eventId);
            if (ob.ExecuteNonQuery() != 1) return false;

            RecomputeEventDeliveryStateInternal(conn, tx, eventId);
            return true;
        });
    }

    internal void UpdateOutboxAndDeliveryState(
        string attemptId,
        string eventId,
        string status,
        MessageDeliveryState deliveryState,
        int attemptCount,
        long nextRetryUnixSeconds)
    {
        RunWriteTransaction((conn, tx) =>
        {
            string? eventType;
            using (var et = conn.CreateCommand())
            {
                et.Transaction = tx;
                et.CommandText = "SELECT event_type FROM events WHERE event_id = $eid;";
                et.Parameters.AddWithValue("$eid", eventId);
                eventType = et.ExecuteScalar() as string;
            }

            if (eventType is "receipt" or "control" && status is "Accepted" or "Conflict" or "Expired" or "ExpiredUncertain")
            {
                using var delOb = conn.CreateCommand();
                delOb.Transaction = tx;
                delOb.CommandText = "DELETE FROM outbox_attempts WHERE attempt_id = $aid AND event_id = $eid;";
                delOb.Parameters.AddWithValue("$aid", attemptId);
                delOb.Parameters.AddWithValue("$eid", eventId);
                delOb.ExecuteNonQuery();

                using var delEv = conn.CreateCommand();
                delEv.Transaction = tx;
                delEv.CommandText = """
                    DELETE FROM events WHERE event_id = $eid AND event_type IN ('receipt', 'control')
                      AND NOT EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid);
                    """;
                delEv.Parameters.AddWithValue("$eid", eventId);
                delEv.ExecuteNonQuery();
                return;
            }

            using var ob = conn.CreateCommand();
            ob.Transaction = tx;
            ob.CommandText = """
                UPDATE outbox_attempts
                SET status = $st, attempt_count = $cnt, next_retry_at = $next
                WHERE attempt_id = $aid AND event_id = $eid
                  AND status NOT IN ('Delivered', 'RevokedTarget')
                  AND (status NOT IN ('Expired', 'ExpiredUncertain') OR $st IN ('Accepted', 'Conflict', 'ExpiredUncertain'));
                """;
            ob.Parameters.AddWithValue("$st", status);
            ob.Parameters.AddWithValue("$cnt", attemptCount);
            ob.Parameters.AddWithValue("$next", nextRetryUnixSeconds);
            ob.Parameters.AddWithValue("$aid", attemptId);
            ob.Parameters.AddWithValue("$eid", eventId);
            if (ob.ExecuteNonQuery() != 1) return;

            if (eventType is not null)
                RecomputeEventDeliveryStateInternal(conn, tx, eventId);
            PurgeDeletedEventIfSettledInTx(conn, tx, eventId);
        });
    }

    public int ReconcileRevokedTargets(byte[] peerAccountId, ControlChainState peerChain,ControlChainState? ownChain=null)
    {
        var activeHex = peerChain.ActiveDevices
            .Select(d => Convert.ToHexString(d.DeviceId))
            .ToHashSet(StringComparer.Ordinal);

        return RunWriteTransaction((conn, tx) =>
        {
            var siblingHex=ownChain?.ActiveDevices.Select(d=>Convert.ToHexString(d.DeviceId)).ToHashSet(StringComparer.Ordinal);
            var toRevoke = new List<(string AttemptId, string EventId, byte[] TargetDev,bool IsSibling)>();
            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = """
                    SELECT o.attempt_id, o.event_id, o.target_device_id,o.is_sibling
                    FROM outbox_attempts o
                    JOIN events e ON e.event_id = o.event_id
                    JOIN conversations c ON c.chat_id = e.chat_id AND c.group_id_hex = hex(o.group_id)
                    WHERE c.peer_account_id = $peer AND o.status NOT IN ('Delivered', 'RevokedTarget');
                    """;
                sel.Parameters.AddWithValue("$peer", peerAccountId);
                using var r = sel.ExecuteReader();
                while (r.Read())
                    toRevoke.Add(((string)r[0], (string)r[1], (byte[])r[2],r.GetInt64(3)==1));
            }

            int updated = 0;
            var affectedEvents = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (aid, eid, dev,sibling) in toRevoke)
            {
                if(sibling?siblingHex is null||siblingHex.Contains(Convert.ToHexString(dev)):activeHex.Contains(Convert.ToHexString(dev))) continue;
                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = "UPDATE outbox_attempts SET status=CASE WHEN status IN ('Uncertain','ExpiredUncertain') THEN 'ExpiredUncertain' ELSE 'RevokedTarget' END WHERE attempt_id = $aid;";
                upd.Parameters.AddWithValue("$aid", aid);
                updated += upd.ExecuteNonQuery();
                affectedEvents.Add(eid);
            }

            foreach (string eid in affectedEvents)
                RecomputeEventDeliveryStateInternal(conn, tx, eid);

            return updated;
        });
    }

    public IReadOnlyList<StoredOutboxAttempt> GetPendingOutboxAttempts(byte[]? peerAccountId = null, long dueBy = long.MaxValue)
    {
        // In the order they were sealed: a receiver can only read a limited number of steps ahead.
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
                ORDER BY o.next_retry_at, o.rowid LIMIT 64;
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
                    Convert.ToInt64(r["created_at"]),r.GetInt64(r.GetOrdinal("is_sibling"))==1));
            }
            return list;
        });
    }

    public bool TryUpdateConversation(ConversationEntry expected, ConversationEntry next)
    {
        if (expected.Id != next.Id || expected.ContactId != next.ContactId || expected.PeerAccountId is null ||
            expected.Kind != next.Kind)
            throw new ArgumentException("Conversation identity changed.", nameof(next));
        if (next.IsSelfConversation) return false;

        return RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE conversations SET is_pinned = $pin, is_muted = $mute, is_archived = $archive
                WHERE chat_id = $id AND peer_account_id = $peer AND is_pinned = $oldPin
                    AND is_muted = $oldMute AND is_archived = $oldArchive AND conversation_kind = $kind
                    AND is_hidden_local=0;
                """;
            cmd.Parameters.AddWithValue("$id", expected.Id);
            cmd.Parameters.AddWithValue("$peer", Convert.FromHexString(expected.PeerAccountId));
            cmd.Parameters.AddWithValue("$oldPin", expected.IsPinned);
            cmd.Parameters.AddWithValue("$oldMute", expected.IsMuted);
            cmd.Parameters.AddWithValue("$oldArchive", expected.IsArchived);
            cmd.Parameters.AddWithValue("$pin", next.IsPinned && !next.IsArchived);
            cmd.Parameters.AddWithValue("$mute", next.IsMuted);
            cmd.Parameters.AddWithValue("$archive", next.IsArchived);
            cmd.Parameters.AddWithValue("$kind", (int)expected.Kind);
            if (cmd.ExecuteNonQuery() != 1) return false;
            QueueConversationPreferences(conn, tx, expected, next);
            return true;
        });
    }

    public void SaveDraft(string chatId, string draftText, long nowUnixSeconds) =>
        SaveDraftRevision(chatId, draftText, nowUnixSeconds);

    public long SaveDraftRevision(string chatId, string draftText, long nowUnixSeconds) =>
        RunWriteTransaction((conn, tx) => WriteDraftInTx(conn, tx, chatId, draftText, nowUnixSeconds,
            explicitRevision: null, expectedText: null, expectedRevision: null));

    internal bool WriteDraft(string chatId, string draftText, long nowUnixSeconds, string? expected) =>
        RunWriteTransaction((conn, tx) => WriteDraftInTx(conn, tx, chatId, draftText, nowUnixSeconds,
            explicitRevision: null, expectedText: expected, expectedRevision: null) > 0);

    internal bool WriteDraftRevision(string chatId, string draftText, long nowUnixSeconds, long revision) =>
        RunWriteTransaction((conn, tx) => WriteDraftInTx(conn, tx, chatId, draftText, nowUnixSeconds,
            explicitRevision: revision, expectedText: null, expectedRevision: null) > 0);

    private static long WriteDraftInTx(SqliteConnection conn, SqliteTransaction tx, string chatId,
        string draftText, long nowUnixSeconds, long? explicitRevision, string? expectedText, long? expectedRevision)
    {
        draftText = MessageText.Normalize(draftText);
        if (expectedText is not null) expectedText = MessageText.Normalize(expectedText);
        using (var exists = conn.CreateCommand())
        {
            exists.Transaction = tx;
            exists.CommandText = "SELECT 1 FROM conversations WHERE chat_id=$chat AND is_hidden_local=0;";
            exists.Parameters.AddWithValue("$chat", chatId);
            if (exists.ExecuteScalar() is null) return 0;
        }
        string currentText = "";
        long currentRevision = 0;
        using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT draft_text,revision FROM drafts WHERE chat_id=$chat;";
            read.Parameters.AddWithValue("$chat", chatId);
            using var rows = read.ExecuteReader();
            if (rows.Read())
            {
                currentText = rows.IsDBNull(0) ? "" : rows.GetString(0);
                currentRevision = rows.GetInt64(1);
            }
        }
        if (expectedText is not null && !string.Equals(MessageText.Normalize(currentText), expectedText, StringComparison.Ordinal)) return 0;
        if (expectedRevision.HasValue && currentRevision != expectedRevision.Value) return 0;
        long revision;
        if (explicitRevision.HasValue)
        {
            if (explicitRevision.Value <= currentRevision) return 0;
            revision = explicitRevision.Value;
        }
        else
        {
            using var next = conn.CreateCommand();
            next.Transaction = tx;
            next.CommandText = "SELECT COALESCE(MAX(revision),0)+1 FROM drafts;";
            revision = Convert.ToInt64(next.ExecuteScalar());
        }
        using var write = conn.CreateCommand();
        write.Transaction = tx;
        write.CommandText = """
            INSERT INTO drafts(chat_id,draft_text,updated_at,revision) VALUES($cid,$txt,$ts,$rev)
            ON CONFLICT(chat_id) DO UPDATE SET draft_text=excluded.draft_text,updated_at=excluded.updated_at,revision=excluded.revision;
            """;
        write.Parameters.AddWithValue("$cid", chatId);
        write.Parameters.AddWithValue("$txt", draftText);
        write.Parameters.AddWithValue("$ts", nowUnixSeconds);
        write.Parameters.AddWithValue("$rev", revision);
        write.ExecuteNonQuery();
        return revision;
    }
    public WorkspaceSnapshot BuildWorkspaceSnapshot(bool isOnline, bool hasMissingProof, bool summariesOnly = false, string? activeChatId = null)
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

            var aliases = ReadContactAliases(conn);
            var peerRevisions = new Dictionary<string, long>(StringComparer.Ordinal);
            using (var preRevCmd = conn.CreateCommand())
            {
                preRevCmd.CommandText = "SELECT account_id, revision FROM peer_profiles WHERE avatar_bytes IS NOT NULL;";
                using var prr = preRevCmd.ExecuteReader();
                while (prr.Read())
                    peerRevisions[Convert.ToHexString(prr.GetFieldValue<byte[]>(0))] = prr.GetInt64(1);
            }

            var contactsById = new Dictionary<string, StoredContact>(StringComparer.Ordinal);
            var friends = new List<FriendEntry>();
            var blocked = new List<FriendEntry>();
            using (var cc = conn.CreateCommand())
            {
                cc.CommandText = "SELECT * FROM contacts ORDER BY display_name ASC;";
                using var r = cc.ExecuteReader();
                while (r.Read())
                {
                    var c = ReadContact(r);
                    string key = Convert.ToHexString(c.AccountId);
                    contactsById[key] = c;
                    bool isFriend = Convert.ToInt32(r["is_friend"]) != 0;
                    if (isFriend || c.Trust == FriendTrustState.Blocked)
                    {
                        string? alias = aliases.GetValueOrDefault(key);
                        string name = alias ?? c.DisplayName;
                        var entry = new FriendEntry(
                            key,
                            name,
                            c.Handle,
                            InitialOf(name),
                            c.Trust,
                            c.VerificationFingerprint,
                            c.AddedNote,
                            HasExistingChat: false, LocalAlias: alias, ProfileName: c.DisplayName, IsNewPerson: c.IsNewPerson,
                            AvatarRevision: peerRevisions.GetValueOrDefault(key));
                        if (isFriend) friends.Add(entry);
                        if (c.Trust == FriendTrustState.Blocked) blocked.Add(entry);
                    }
                }
            }

            var groupTitles = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var gtCmd = conn.CreateCommand())
            {
                gtCmd.CommandText = "SELECT chat_id, title FROM group_meta;";
                using var gtr = gtCmd.ExecuteReader();
                while (gtr.Read()) groupTitles[gtr.GetString(0)] = gtr.GetString(1);
            }

            var groupMembersByChat = new Dictionary<string, List<GroupMemberEntry>>(StringComparer.Ordinal);
            using (var gmCmd = conn.CreateCommand())
            {
                gmCmd.CommandText = "SELECT chat_id, account_id, display_name, handle, role FROM group_members ORDER BY role DESC, display_name COLLATE NOCASE;";
                using var gmr = gmCmd.ExecuteReader();
                while (gmr.Read())
                {
                    string gChatId = gmr.GetString(0);
                    string mId = Convert.ToHexString(gmr.GetFieldValue<byte[]>(1));
                    if (!groupMembersByChat.TryGetValue(gChatId, out var mList))
                        groupMembersByChat[gChatId] = mList = [];
                    mList.Add(new GroupMemberEntry(mId, gmr.GetString(2), gmr.GetString(3), gmr.GetInt32(4) != 0, peerRevisions.GetValueOrDefault(mId)));
                }
            }

            string ConversationName(string chatId, string peerKey, ConversationKind kind) =>
                kind == ConversationKind.SavedMessages ? "Saved messages"
                : kind == ConversationKind.Group ? groupTitles.GetValueOrDefault(chatId) ?? "Group"
                : aliases.GetValueOrDefault(peerKey) ?? contactsById.GetValueOrDefault(peerKey)?.DisplayName ?? peerKey[..8];

            var contexts = new Dictionary<string, (string Name, bool IsSaved)>(StringComparer.Ordinal);
            Dictionary<string, MessageWindow>? summaries = null;
            HashSet<string> pendingChats = new(StringComparer.Ordinal);
            var unreadCounts = new Dictionary<string, int>(StringComparer.Ordinal);
            var gapGroups = new HashSet<string>(StringComparer.Ordinal);
            if (summariesOnly)
            {
                using (var context = conn.CreateCommand())
                {
                    context.CommandText = "SELECT chat_id,peer_account_id,conversation_kind FROM conversations WHERE is_hidden_local=0;";
                    using var reader = context.ExecuteReader();
                    while (reader.Read())
                    {
                        string chat = reader.GetString(0);
                        string peer = Convert.ToHexString((byte[])reader[1]);
                        var kind = (ConversationKind)reader.GetInt32(2);
                        contexts.Add(chat, (ConversationName(chat, peer, kind), kind == ConversationKind.SavedMessages));
                    }
                }
                summaries = LoadLatestSummaryWindows(conn, acctDisplay, ownAccountId, activeChatId, contexts, out pendingChats);
                using (var unread = conn.CreateCommand())
                {
                    unread.CommandText = """
                        SELECT chat_id,COUNT(*) FROM events
                        WHERE is_unread=1 AND is_deleted_local=0 AND event_type NOT IN ('receipt','control')
                        GROUP BY chat_id;
                        """;
                    using var reader = unread.ExecuteReader();
                    while (reader.Read()) unreadCounts.Add(reader.GetString(0), reader.GetInt32(1));
                }
                using (var gaps = conn.CreateCommand())
                {
                    gaps.CommandText = """
                        SELECT group_id_hex FROM receive_gaps WHERE is_resolved=0 AND is_authenticated=1
                        UNION SELECT group_id_hex FROM unsupported_events;
                        """;
                    using var reader = gaps.ExecuteReader();
                    while (reader.Read()) gapGroups.Add(reader.GetString(0));
                }
            }

            var conversations = new List<ConversationEntry>();
            var attachmentDrafts = ReadAttachmentDraftRows(conn).ToLookup(row => row.ChatId, row => row.Draft);
            var awaitingContact = ReadChatsAwaitingContact(conn);
            using (var convCmd = conn.CreateCommand())
            {
                convCmd.CommandText = """
                    SELECT c.*,d.draft_text,COALESCE(d.revision,0) AS draft_revision
                    FROM conversations c LEFT JOIN drafts d ON d.chat_id=c.chat_id
                    WHERE c.is_hidden_local=0
                    ORDER BY c.is_pinned DESC,c.last_activity DESC,c.chat_id;
                    """;
                using var cr = convCmd.ExecuteReader();
                while (cr.Read())
                {
                    string chatId = (string)cr["chat_id"];
                    string peerKey = Convert.ToHexString((byte[])cr["peer_account_id"]);
                    contactsById.TryGetValue(peerKey, out var peer);
                    var kind = (ConversationKind)Convert.ToInt32(cr["conversation_kind"]);
                    bool isSaved = kind == ConversationKind.SavedMessages;
                    bool isGroup = kind == ConversationKind.Group;
                    IReadOnlyList<GroupMemberEntry>? members = isGroup && groupMembersByChat.TryGetValue(chatId, out var gmList) ? gmList : null;
                    string name = ConversationName(chatId, peerKey, kind);

                    int limit = summariesOnly && chatId != activeChatId ? 1 : MessageWindowSize;
                    MessageWindow window;
                    if (summariesOnly && chatId != activeChatId)
                    {
                        window = summaries!.GetValueOrDefault(chatId) ?? new MessageWindow([], false, false);
                        if (pendingChats.Contains(chatId))
                        {
                            var withPending = window.Messages.ToList();
                            AddPendingMessages(conn, withPending, chatId, acctDisplay, name, ownAccountId);
                            window = window with { Messages = withPending };
                        }
                    }
                    else
                    {
                        window = LoadMessageWindow(conn, chatId, acctDisplay, name, ownAccountId, isSaved, limit: limit);
                    }
                    var messages = window.Messages;
                    if (isGroup && messages.Count > 0)
                    {
                        var memberNames = new Dictionary<string, string>(StringComparer.Ordinal);
                        if (members is not null)
                            foreach (var m in members) memberNames[m.AccountId] = m.DisplayName;
                        var enriched = new List<MessageEntry>(messages.Count);
                        foreach (var m in messages)
                        {
                            if (!m.IsOwn && !string.IsNullOrEmpty(m.SenderAccountId))
                            {
                                string sName = memberNames.GetValueOrDefault(m.SenderAccountId)
                                    ?? (contactsById.TryGetValue(m.SenderAccountId, out var sc) ? sc.DisplayName : m.SenderAccountId[..Math.Min(8, m.SenderAccountId.Length)]);
                                enriched.Add(m with { Author = sName, SenderAvatarRevision = peerRevisions.GetValueOrDefault(m.SenderAccountId) });
                            }
                            else
                            {
                                enriched.Add(m);
                            }
                        }
                        messages = enriched;
                    }
                    else if (!isSaved && !isGroup && messages.Count > 0)
                    {
                        long pRev = peerRevisions.GetValueOrDefault(peerKey);
                        if (pRev > 0)
                            messages = messages.Select(m => m.IsOwn ? m : m with { SenderAvatarRevision = pRev }).ToList();
                    }
                    int unread = summariesOnly ? unreadCounts.GetValueOrDefault(chatId)
                        : window.HasOlder ? CountUnreadMessages(conn, chatId) : messages.Count(m => m.IsUnread);
                    var last = messages.Count > 0 ? messages[^1] : null;
                    string preview = last is null ? "" : (last.IsWithdrawn ? "Message deleted" : (isGroup && !last.IsOwn ? $"{last.Author}: {last.Body}" : last.Body));
                    // Saved conversations carry no contact verification; remote consumers must check the conversation kind.
                    conversations.Add(new ConversationEntry(
                        chatId,
                        name,
                        isGroup ? $"{members?.Count ?? 0} members" : (peer?.Handle ?? ""),
                        InitialOf(name),
                        preview,
                        last?.Cursor is { } at
                            ? MessageTime.ListTime(DateTimeOffset.FromUnixTimeSeconds(at.CreatedAt).LocalDateTime, DateTime.Today)
                            : last?.Timestamp ?? "",
                        unread,
                        Convert.ToInt32(cr["is_pinned"]) != 0,
                        Convert.ToInt32(cr["is_muted"]) != 0,
                        Convert.ToInt32(cr["is_archived"]) != 0,
                        isSaved || isGroup ? FriendTrustState.Verified : peer?.Trust ?? FriendTrustState.PendingVerification,
                        (!summariesOnly || gapGroups.Contains((string)cr["group_id_hex"])
                            ? BuildGapStatusNote(conn, (string)cr["group_id_hex"]) : null)
                            ?? messages.LastOrDefault(m => m.IsPendingSend && m.Delivery == MessageDeliveryState.Queued)?.DeliveryNote,
                        messages,
                        peerKey,
                        MessageText.Normalize(cr["draft_text"] as string), attachmentDrafts[chatId].ToArray(), peer?.DisplayName,
                        window.HasOlder, window.HasNewer,
                        kind,
                        Convert.ToInt64(cr["draft_revision"]),
                        !isGroup && (peer?.IsNewPerson ?? false),
                        !isGroup && awaitingContact.Contains(chatId),
                        members?.Count ?? 0,
                        members,
                        isGroup ? 0 : peerRevisions.GetValueOrDefault(peerKey)));
                }
            }

            var peers = conversations.Select(c => c.ContactId).ToHashSet(StringComparer.Ordinal);
            for (int i = 0; i < friends.Count; i++)
                friends[i] = friends[i] with { HasExistingChat = peers.Contains(friends[i].Id) };

            var devices = ReadDeviceEntries(conn, ownDevId);

            bool syncEnabled = devices.Count > 1;
            if (!syncEnabled && ownAccountId is not null)
            {
                using var syncCmd = conn.CreateCommand();
                syncCmd.CommandText = "SELECT enabled FROM sync_state WHERE account_id = $aid;";
                syncCmd.Parameters.AddWithValue("$aid", ownAccountId);
                object? enabledVal = syncCmd.ExecuteScalar();
                syncEnabled = enabledVal is not null && enabledVal != DBNull.Value && Convert.ToInt32(enabledVal) != 0;
            }

#if YINWYR_PERFORMANCE_TRACE
            PerformanceTrace.Record("workspace-rows", conversations.Count, friends.Count);
#endif
            return new WorkspaceSnapshot(
                acctHandle,
                acctDisplay,
                isOnline,
                hasMissingProof,
                conversations,
                friends,
                devices,
                ownAccountId is null ? null : Convert.ToHexString(ownAccountId),
                blocked,
                syncEnabled,
                ReadWorkspaceRevisionInConnection(conn));
        });
    }

    private static List<DeviceEntry> ReadDeviceEntries(SqliteConnection conn, byte[]? ownDevId)
    {
        var devices = new List<DeviceEntry>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT d.*, EXISTS(SELECT 1 FROM linked_enrollment l JOIN account_enrollment e ON e.id=l.id
                WHERE l.id=1 AND e.is_confirmed=1) AS awaiting_owner_admission
            FROM devices d ORDER BY d.added_at ASC;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            byte[] id = (byte[])reader["device_id"];
            long added = Convert.ToInt64(reader["added_at"]);
            bool current = ownDevId is not null && id.AsSpan().SequenceEqual(ownDevId);
            devices.Add(new DeviceEntry(
                Convert.ToHexString(id), (string)reader["label"],
                current,
                Convert.ToInt32(reader["is_approving"]) != 0,
                added > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(added).ToLocalTime().ToString("d MMMM yyyy, HH:mm zzz", CultureInfo.CurrentCulture)
                    : "Time unavailable",
                "Not checked", Convert.ToInt32(reader["pending_removal"]) != 0,
                current && Convert.ToInt32(reader["awaiting_owner_admission"]) != 0));
        }
        return devices;
    }

    // Chats with something to send to a person whose device hasn't answered us yet.
    private static HashSet<string> ReadChatsAwaitingContact(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT chat_id FROM (
                SELECT chat_id,peer_account_id FROM pending_text_sends WHERE delivery_state<>$failed
                UNION SELECT chat_id,peer_account_id FROM pending_attachment_sends WHERE delivery_state<>$failed
            ) WHERE peer_account_id NOT IN (SELECT peer_account_id FROM received_mailbox_capabilities);
            """;
        cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
        var chats = new HashSet<string>(StringComparer.Ordinal);
        using var r = cmd.ExecuteReader();
        while (r.Read()) chats.Add(r.GetString(0));
        return chats;
    }

    private static List<MessageEntry> LoadMessagesForChat(
        SqliteConnection conn,
        string chatId,
        string ownName,
        string peerName,
        byte[]? ownAccountId, MessageSelection selection, bool isSavedConversation,
        Func<string, (string Name, bool IsSaved)>? resolveEvent = null)
    {
        var reactionsByEvent = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var ownReactions = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var reactCmd = conn.CreateCommand())
        {
            reactCmd.CommandText = selection.Sql + """
                SELECT er.event_id, er.reaction_text, er.author_account_id
                FROM event_reactions er
                JOIN selected s ON s.event_id=er.event_id
                JOIN events e ON e.event_id=er.event_id
                WHERE e.is_withdrawn = 0 AND er.reaction_text <> ''
                ORDER BY er.updated_at ASC;
                """;
            selection.Bind(reactCmd);
            using var rr = reactCmd.ExecuteReader();
            while (rr.Read())
            {
                string eid = (string)rr["event_id"];
                if (!reactionsByEvent.TryGetValue(eid, out var list))
                {
                    list = [];
                    reactionsByEvent[eid] = list;
                }
                string glyph = rr.GetString(1);
                list.Add(glyph);
                if (ownAccountId is not null && ((byte[])rr[2]).AsSpan().SequenceEqual(ownAccountId))
                    ownReactions[eid] = glyph;
            }
        }

        var listOut = new List<MessageEntry>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = selection.Sql + """
            SELECT e.*,
                   p.author_account_id AS reply_author,
                   p.body_text AS reply_body,
                   p.is_withdrawn AS reply_withdrawn,
                   p.is_deleted_local AS reply_deleted,
                   a.file_name AS attachment_name,a.file_kind AS attachment_kind,a.byte_count AS attachment_size,a.caption AS attachment_caption,
                   a.album_id,a.album_index,a.album_count,
                   d.body_text AS edit_draft,d.revision_order AS draft_order,d.revision_id AS draft_revision
            FROM selected s JOIN events e ON e.event_id=s.event_id
            LEFT JOIN events p ON p.event_id = e.reply_to_id AND p.chat_id = e.chat_id
            LEFT JOIN message_attachments a ON a.event_id=e.event_id
            LEFT JOIN message_edit_drafts d ON d.event_id=e.event_id AND d.chat_id=e.chat_id
            ORDER BY e.created_at ASC, e.logical_seq ASC, e.event_id ASC;
            """;
        selection.Bind(cmd);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            string eventId = (string)r["event_id"];
            var context = resolveEvent?.Invoke(eventId) ?? (peerName, isSavedConversation);
            string messagePeerName = context.Item1;
            bool messageIsSaved = context.Item2;
            byte[] author = (byte[])r["author_account_id"];
            bool isOwn = ownAccountId is not null && author.AsSpan().SequenceEqual(ownAccountId);
            long ts = Convert.ToInt64(r["created_at"]);
            var local = DateTimeOffset.FromUnixTimeSeconds(ts).ToLocalTime();
            string timeText = local.ToString("HH:mm", CultureInfo.InvariantCulture);
            bool isWithdrawn = Convert.ToInt32(r["is_withdrawn"]) != 0;
            bool isEdited = r["edited_at"] != DBNull.Value && !isWithdrawn;

            string? replyAuthor = null;
            string? replyPreview = null;
            if (r["reply_to_id"] != DBNull.Value && r["reply_author"] == DBNull.Value)
            {
                replyAuthor = "Unavailable";
                replyPreview = "Message deleted";
            }
            else if (r["reply_to_id"] != DBNull.Value && r["reply_author"] != DBNull.Value)
            {
                byte[] rAuth = (byte[])r["reply_author"];
                replyAuthor = ownAccountId is not null && rAuth.AsSpan().SequenceEqual(ownAccountId) ? ownName : messagePeerName;
                bool rWithdrawn = Convert.ToInt32(r["reply_withdrawn"]) != 0;
                bool rDeleted = Convert.ToInt32(r["reply_deleted"]) != 0;
                string rawReply = rWithdrawn || rDeleted ? "Message deleted" : ((string)r["reply_body"]);
                replyPreview = rawReply.Length > 120 ? rawReply[..120] + "…" : rawReply;
            }

            reactionsByEvent.TryGetValue(eventId, out var reactList);
            AttachmentInfo? attachment = r["attachment_name"] is string name
                ? new AttachmentInfo(name, (AttachmentKind)Convert.ToInt32(r["attachment_kind"]), Convert.ToInt32(r["attachment_size"]), r["attachment_caption"] as string)
                : null;
            bool canEdit = isOwn && !isWithdrawn && (string)r["event_type"] == "text";
            MessageRevision? revision = canEdit ? new MessageRevision(
                r["edit_order"] is long order ? order : Convert.ToInt64(r["logical_seq"]), (string)r["edit_mutation_id"]) : null;
            string? editDraft = canEdit ? r["edit_draft"] as string : null;
            MessageRevision? draftRevision = editDraft is not null
                ? new MessageRevision(Convert.ToInt64(r["draft_order"]), (string)r["draft_revision"]) : null;

            listOut.Add(new MessageEntry(
                eventId,
                isOwn ? ownName : messagePeerName,
                isWithdrawn ? "Message deleted" : (string)r["body_text"],
                timeText,
                isOwn,
                Convert.ToInt32(r["is_unread"]) != 0,
                (MessageDeliveryState)Convert.ToInt32(r["delivery_state"]),
                MessageTime.Day(local.DateTime, DateTime.Today),
                replyAuthor,
                replyPreview,
                isEdited,
                isWithdrawn,
                reactList,
                ownReactions.GetValueOrDefault(eventId), attachment, revision, editDraft, draftRevision,
                CanForward: !isWithdrawn && ((string)r["event_type"] == "text" ||
                    (string)r["event_type"] == "attachment" && attachment is not null) && r["expires_at"] == DBNull.Value,
                CanSave: !messageIsSaved && !isWithdrawn && (string)r["event_type"] is "text" or "attachment" && r["expires_at"] == DBNull.Value,
                Cursor: new MessageCursor(ts, Convert.ToInt64(r["logical_seq"]), eventId),
                Album: !isWithdrawn && attachment is not null ? ReadAlbumItem(r, r.GetOrdinal("album_id")) : null,
                SenderAccountId: Convert.ToHexString(author)));
        }
        return listOut;
    }

    private static DeliveryDedupStatus CheckDedupInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        string delivHex,
        string expectedGroupHex,
        byte[] digest)
    {
        using var dup = conn.CreateCommand();
        dup.Transaction = tx;
        dup.CommandText = "SELECT group_id_hex, digest FROM delivery_dedup WHERE delivery_id_hex = $d;";
        dup.Parameters.AddWithValue("$d", delivHex);
        using var r = dup.ExecuteReader();
        if (!r.Read()) return DeliveryDedupStatus.New;

        string savedGroup = (string)r["group_id_hex"];
        byte[]? savedDigest = r["digest"] == DBNull.Value ? null : (byte[])r["digest"];
        if (savedDigest is null || !savedDigest.AsSpan().SequenceEqual(digest))
            return DeliveryDedupStatus.DigestOrGroupConflict;
        if (savedGroup.Length > 0 && expectedGroupHex.Length > 0 && !string.Equals(savedGroup, expectedGroupHex, StringComparison.Ordinal))
            return DeliveryDedupStatus.DigestOrGroupConflict;
        return DeliveryDedupStatus.AlreadyProcessedSameDigest;
    }

    private static bool TryInsertDedupInternal(
        SqliteConnection conn,
        SqliteTransaction tx,
        string delivHex,
        string gidHex,
        byte[] digest,
        long sequence,
        string status,
        long nowUnixSeconds)
    {
        using var insDup = conn.CreateCommand();
        insDup.Transaction = tx;
        insDup.CommandText = """
            INSERT INTO delivery_dedup(delivery_id_hex, group_id_hex, received_at, digest, status, sequence)
            VALUES($d, $g, $t, $digest, $st, $seq)
            ON CONFLICT(delivery_id_hex) DO NOTHING;
            """;
        insDup.Parameters.AddWithValue("$d", delivHex);
        insDup.Parameters.AddWithValue("$g", gidHex);
        insDup.Parameters.AddWithValue("$t", nowUnixSeconds);
        insDup.Parameters.AddWithValue("$digest", digest);
        insDup.Parameters.AddWithValue("$st", status);
        insDup.Parameters.AddWithValue("$seq", sequence);
        if (insDup.ExecuteNonQuery() != 1) return false;
        PruneDeliveryDedupInTx(conn, tx);
        return true;
    }

    // Delivery IDs are relay metadata. MLS ratchets and authenticated event IDs
    // still reject replays after transport dedup entries age out of this cache.
    internal const int MaxDeliveryDedupEntries = 16_384;

    private static void PruneDeliveryDedupInTx(SqliteConnection conn, SqliteTransaction tx)
    {
        using var prune = conn.CreateCommand();
        prune.Transaction = tx;
        prune.CommandText = """
            DELETE FROM delivery_dedup
            WHERE rowid <= (SELECT MAX(rowid) - $capacity FROM delivery_dedup);
            """;
        prune.Parameters.AddWithValue("$capacity", MaxDeliveryDedupEntries);
        prune.ExecuteNonQuery();
    }

    private static void RecomputeEventDeliveryStateInternal(SqliteConnection conn, SqliteTransaction tx, string eventId)
    {
        using var ev = conn.CreateCommand();
        ev.Transaction = tx;
        ev.CommandText = """
            UPDATE events
            SET delivery_state = CASE
                WHEN NOT EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND is_sibling=0)
                THEN delivery_state
                WHEN EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND is_sibling=0 AND status IN ('Uncertain', 'ExpiredUncertain'))
                THEN $uncertain
                WHEN EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND is_sibling=0 AND status = 'Conflict')
                THEN $failed
                WHEN EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND is_sibling=0 AND status = 'Expired')
                 AND NOT EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND is_sibling=0 AND status IN ('Accepted', 'Delivered'))
                THEN $expired
                WHEN EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND is_sibling=0 AND status = 'Delivered')
                 AND NOT EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND is_sibling=0 AND status NOT IN ('Delivered', 'RevokedTarget'))
                THEN $delivered
                WHEN EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND is_sibling=0 AND status IN ('Accepted', 'Delivered'))
                 AND EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND is_sibling=0 AND status IN ('Sealed', 'Queued', 'WaitingProof'))
                THEN $sending
                WHEN EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND is_sibling=0 AND status IN ('Accepted', 'Delivered'))
                THEN $sent
                WHEN EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND is_sibling=0 AND status = 'RevokedTarget')
                 AND NOT EXISTS (SELECT 1 FROM outbox_attempts WHERE event_id = $eid AND is_sibling=0 AND status <> 'RevokedTarget')
                THEN $failed
                ELSE $queued
            END
            WHERE event_id = $eid AND delivery_state <> $cancelled;
            """;
        ev.Parameters.AddWithValue("$uncertain", (int)MessageDeliveryState.Uncertain);
        ev.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
        ev.Parameters.AddWithValue("$expired", (int)MessageDeliveryState.Expired);
        ev.Parameters.AddWithValue("$delivered", (int)MessageDeliveryState.Delivered);
        ev.Parameters.AddWithValue("$sending", (int)MessageDeliveryState.Sending);
        ev.Parameters.AddWithValue("$sent", (int)MessageDeliveryState.Sent);
        ev.Parameters.AddWithValue("$queued", (int)MessageDeliveryState.Queued);
        ev.Parameters.AddWithValue("$cancelled", (int)MessageDeliveryState.Cancelled);
        ev.Parameters.AddWithValue("$eid", eventId);
        ev.ExecuteNonQuery();
    }

    private static void InsertAttempt(SqliteConnection conn, SqliteTransaction tx, StoredOutboxAttempt outbox)
    {
        using var ob = conn.CreateCommand();
        ob.Transaction = tx;
        ob.CommandText = """
            INSERT INTO outbox_attempts(attempt_id, event_id, group_id, target_device_id, delivery_id, sealed_bytes, payload_digest, attempt_count, next_retry_at, status,is_sibling)
            VALUES($aid, $eid, $gid, $tdev, $did, $bytes, $dig, $cnt, $next, $st,$sibling);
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
        ob.Parameters.AddWithValue("$sibling",outbox.IsSibling?1:0);
        ob.ExecuteNonQuery();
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
        Convert.ToInt64(r["updated_at"]),
        Convert.ToInt32(r["is_new_person"]) != 0);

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
