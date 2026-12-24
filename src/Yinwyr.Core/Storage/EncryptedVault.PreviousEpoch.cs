using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Storage;

internal enum PreviousReceiveLoadStatus
{
    Attached = 0,
    Missing = 1,
    Expired = 2,
    ClockRollback = 3,
    Invalid = 4
}

internal sealed record DirectAuthorityGuard(
    byte[] OwnAccountId,
    byte[] OwnHeadDigest,
    byte[] PeerAccountId,
    byte[] PeerHeadDigest,
    byte[] PeerRecoveryPublicKey,
    long OwnWitnessTimestamp,
    long PeerWitnessTimestamp);

internal sealed record MlsSessionToken(byte[] ActiveDigest, byte[]? PreviousDigest = null);

internal sealed class LoadedMlsSession(MlsGroupSession session, byte[] activeDigest) : IDisposable
{
    public MlsGroupSession Session { get; } = session;
    public byte[] ActiveDigest { get; } = activeDigest;
    public byte[]? PreviousDigest { get; set; }
    public MlsSessionToken Token => new(ActiveDigest, PreviousDigest);
    public void Dispose() => Session.Dispose();
}

public sealed partial class EncryptedVault
{
    public const int MaxReceiveGapsPerGroup = 64;
    public const int MaxUnsupportedEventsPerGroup = 128;

    public int GetTotalSavedReceiveKeyCount() => RunRead(conn =>
    {
        ValidateDurableSavedKeyRows(conn, null);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                COALESCE((SELECT SUM(saved_key_count) FROM mls_groups), 0) +
                COALESCE((SELECT SUM(saved_key_count) FROM mls_previous_epochs), 0);
            """;
        long total = Convert.ToInt64(cmd.ExecuteScalar());
        if (total < 0 || total > MaxSavedKeysGlobal)
            throw new InvalidDataException("Persisted aggregate MLS saved-key count exceeds bounds.");
        return (int)total;
    });

    public int GetGroupSavedReceiveKeyCount(ReadOnlySpan<byte> groupId)
    {
        string gidHex = Convert.ToHexString(groupId);
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT
                    COALESCE((SELECT saved_key_count FROM mls_groups WHERE group_id_hex = $gid), 0),
                    COALESCE((SELECT saved_key_count FROM mls_previous_epochs WHERE group_id_hex = $gid), 0);
                """;
            cmd.Parameters.AddWithValue("$gid", gidHex);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return 0;
            long active = r.GetInt64(0);
            long previous = r.GetInt64(1);
            if (active < 0 || previous < 0 || active + previous > LeafRatchetChain.MaxSkippedKeys)
                throw new InvalidDataException("Persisted group MLS saved-key count exceeds bounds.");
            return (int)(active + previous);
        });
    }

    // Deletes expired retained previous-epoch rows inside SQLCipher (with secure_delete = ON).
    // Logical SQLite deletion is not guaranteed physical erasure on underlying storage or memory.
    public int PurgeExpiredPreviousReceiveStates(long nowUnixSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(nowUnixSeconds);
        return RunWriteTransaction((conn, tx) =>
            PurgeExpiredPreviousReceiveStatesInternal(conn, tx, nowUnixSeconds, observeLocalNow: nowUnixSeconds));
    }

    internal HashSet<(string GroupIdHex, ulong Epoch)> PurgeExpiredPreviousReceiveStates(
        long expiryNowUnixSeconds,
        long? observeLocalNowUnixSeconds)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(expiryNowUnixSeconds);
        if (observeLocalNowUnixSeconds is long local && local < 0)
            throw new ArgumentOutOfRangeException(nameof(observeLocalNowUnixSeconds));
        return RunWriteTransaction((conn, tx) =>
        {
            var purged = new HashSet<(string, ulong)>();
            PurgeExpiredPreviousReceiveStatesInternal(conn, tx, expiryNowUnixSeconds, observeLocalNowUnixSeconds, purged);
            return purged;
        });
    }

    public IReadOnlyList<StoredReceiveGap> GetReceiveGaps(ReadOnlySpan<byte> groupId, bool includeResolved = false)
    {
        string gidHex = Convert.ToHexString(groupId);
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = includeResolved
                ? "SELECT gap_id, group_id_hex, epoch, sender_leaf, kind, from_generation, to_generation, missing_count, requires_rejoin, is_authenticated, is_resolved, first_seen_at, last_seen_at FROM receive_gaps WHERE group_id_hex = $gid ORDER BY gap_id ASC;"
                : "SELECT gap_id, group_id_hex, epoch, sender_leaf, kind, from_generation, to_generation, missing_count, requires_rejoin, is_authenticated, is_resolved, first_seen_at, last_seen_at FROM receive_gaps WHERE group_id_hex = $gid AND is_resolved = 0 ORDER BY gap_id ASC;";
            cmd.Parameters.AddWithValue("$gid", gidHex);
            using var r = cmd.ExecuteReader();
            var list = new List<StoredReceiveGap>();
            while (r.Read())
            {
                long leaf = r.GetInt64(3);
                list.Add(new StoredReceiveGap(
                    r.GetInt64(0),
                    Convert.FromHexString(r.GetString(1)),
                    checked((ulong)r.GetInt64(2)),
                    leaf < 0 ? null : checked((uint)leaf),
                    ParseGapKind(r.GetString(4)),
                    r.IsDBNull(5) ? null : checked((uint)r.GetInt64(5)),
                    r.IsDBNull(6) ? null : checked((uint)r.GetInt64(6)),
                    r.GetInt64(7),
                    r.GetInt64(8) != 0,
                    r.GetInt64(9) != 0,
                    r.GetInt64(10) != 0,
                    r.GetInt64(11),
                    r.GetInt64(12)));
            }
            return list;
        });
    }

    public bool RequiresGroupRejoin(ReadOnlySpan<byte> groupId)
    {
        string gidHex = Convert.ToHexString(groupId);
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM receive_gaps WHERE group_id_hex = $gid AND is_resolved = 0 AND requires_rejoin = 1 AND is_authenticated = 1);";
            cmd.Parameters.AddWithValue("$gid", gidHex);
            return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
        });
    }

    public IReadOnlyList<StoredUnsupportedEvent> GetUnsupportedEvents(ReadOnlySpan<byte> groupId)
    {
        string gidHex = Convert.ToHexString(groupId);
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT delivery_id_hex, group_id_hex, chat_id, epoch, sender_device_id, event_id, event_kind, reason, received_at
                FROM unsupported_events WHERE group_id_hex = $gid
                ORDER BY received_at ASC, delivery_id_hex ASC;
                """;
            cmd.Parameters.AddWithValue("$gid", gidHex);
            using var r = cmd.ExecuteReader();
            var list = new List<StoredUnsupportedEvent>();
            while (r.Read())
            {
                list.Add(new StoredUnsupportedEvent(
                    Convert.FromHexString(r.GetString(0)),
                    Convert.FromHexString(r.GetString(1)),
                    r.GetString(2),
                    checked((ulong)r.GetInt64(3)),
                    (byte[])r[4],
                    r.IsDBNull(5) ? null : r.GetString(5),
                    r.IsDBNull(6) ? null : checked((int)r.GetInt64(6)),
                    r.GetString(7),
                    r.GetInt64(8)));
            }
            return list;
        });
    }

    internal bool HasMlsGroupSession(ReadOnlySpan<byte> groupId)
    {
        string gidHex = Convert.ToHexString(groupId);
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM mls_groups WHERE group_id_hex = $gid);";
            cmd.Parameters.AddWithValue("$gid", gidHex);
            return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
        });
    }

    internal bool HasPreviousReceiveState(ReadOnlySpan<byte> groupId)
    {
        string gidHex = Convert.ToHexString(groupId);
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM mls_previous_epochs WHERE group_id_hex = $gid);";
            cmd.Parameters.AddWithValue("$gid", gidHex);
            return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
        });
    }

    internal bool HasBlockingHandshakeGap(ReadOnlySpan<byte> groupId, ulong epoch)
    {
        string gidHex = Convert.ToHexString(groupId);
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT EXISTS(
                    SELECT 1 FROM receive_gaps
                    WHERE group_id_hex = $gid AND epoch = $ep AND kind = 'handshake_gap'
                      AND is_resolved = 0 AND requires_rejoin = 1 AND is_authenticated = 1
                );
                """;
            cmd.Parameters.AddWithValue("$gid", gidHex);
            cmd.Parameters.AddWithValue("$ep", checked((long)epoch));
            return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
        });
    }

    internal LoadedMlsSession? LoadMlsGroupSessionWithDigest(ReadOnlySpan<byte> groupId)
    {
        string gidHex = Convert.ToHexString(groupId);
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT epoch, saved_key_count, state_blob FROM mls_groups WHERE group_id_hex = $gid;";
            cmd.Parameters.AddWithValue("$gid", gidHex);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            long storedEpoch = r.GetInt64(0);
            long storedSaved = r.GetInt64(1);
            byte[] blob = (byte[])r[2];
            r.Close();
            try
            {
                if (storedEpoch < 0 || storedSaved < 0 || storedSaved > LeafRatchetChain.MaxSkippedKeys)
                    throw new InvalidDataException("Persisted MLS group metadata is out of bounds.");
                byte[] digest = SHA256.HashData(blob);
                var session = MlsGroupSession.ImportSnapshot(blob);
                try
                {
                    if (session.GroupContext.Epoch != (ulong)storedEpoch ||
                        !string.Equals(Convert.ToHexString(session.GroupContext.GroupId), gidHex, StringComparison.Ordinal) ||
                        session.ActiveSavedReceiveKeyCount != storedSaved)
                        throw new InvalidDataException("Persisted MLS group snapshot does not match its durable metadata.");
                    return new LoadedMlsSession(session, digest);
                }
                catch
                {
                    session.Dispose();
                    throw;
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(blob);
            }
        });
    }

    // Counts durable saved keys without loading retained previous-epoch secrets into memory.
    internal int GetRemainingSavedKeyBudget(ReadOnlySpan<byte> groupId, MlsGroupSession session)
    {
        string gidHex = Convert.ToHexString(groupId);
        return RunRead(conn =>
        {
            ValidateDurableSavedKeyRows(conn, null);
            long prevSaved = session.HasPreviousReceiveState
                ? session.PreviousSavedReceiveKeyCount
                : ReadPreviousSavedKeyCount(conn, null, gidHex);
            long groupTotal = session.ActiveSavedReceiveKeyCount + prevSaved;
            long otherTotal = SumOtherGroupsSavedKeys(conn, null, gidHex);
            long groupRemaining = LeafRatchetChain.MaxSkippedKeys - groupTotal;
            long globalRemaining = MaxSavedKeysGlobal - (otherTotal + groupTotal);
            long remaining = Math.Min(groupRemaining, globalRemaining);
            return remaining <= 0 ? 0 : (int)remaining;
        });
    }

    internal PreviousReceiveLoadStatus TryAttachPreviousReceiveState(
        MlsGroupSession session,
        long nowUnixSeconds,
        long witnessFloorUnixSeconds,
        out byte[]? previousBlobDigest)
    {
        string gidHex = Convert.ToHexString(session.GroupContext.GroupId);
        byte[]? digestOut = null;
        var status = RunWriteTransaction((conn, tx) =>
        {
            if (IsAccountUnavailable(conn, tx, out long hwWitnessTs))
            {
                DeleteAllPreviousReceiveInternal(conn, tx, Math.Max(0, Math.Max(nowUnixSeconds, hwWitnessTs)));
                return PreviousReceiveLoadStatus.Missing;
            }

            if (session.GroupContext.Epoch == 0)
                return PreviousReceiveLoadStatus.Missing;

            long peerWitnessTs = ReadPeerWitnessTimestampForGroup(conn, tx, gidHex);
            long effectiveWitnessFloor = Math.Max(witnessFloorUnixSeconds, Math.Max(hwWitnessTs, peerWitnessTs));

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT epoch, cipher_suite, parent_digest, successor_digest, retained_at, expires_at,
                       last_seen_at, saved_key_count, state_blob
                FROM mls_previous_epochs WHERE group_id_hex = $gid;
                """;
            cmd.Parameters.AddWithValue("$gid", gidHex);
            using var r = cmd.ExecuteReader();
            if (!r.Read())
                return PreviousReceiveLoadStatus.Missing;

            long storedEpoch = r.GetInt64(0);
            long storedSuite = r.GetInt64(1);
            byte[] parentDigest = (byte[])r[2];
            byte[] successorDigest = (byte[])r[3];
            long retainedAt = r.GetInt64(4);
            long expiresAt = r.GetInt64(5);
            long lastSeenAt = r.GetInt64(6);
            long savedCount = r.GetInt64(7);
            byte[] blob = (byte[])r[8];
            r.Close();

            try
            {
                long gapTime = Math.Max(0, Math.Max(nowUnixSeconds, Math.Max(lastSeenAt, effectiveWitnessFloor)));
                bool metadataValid =
                    storedEpoch >= 0 &&
                    (ulong)storedEpoch == session.GroupContext.Epoch - 1 &&
                    storedSuite == (ushort)session.Suite.Id &&
                    parentDigest.Length == 48 &&
                    successorDigest.Length == 48 &&
                    retainedAt >= 0 &&
                    retainedAt <= long.MaxValue - MlsGroupSession.PreviousReceiveLifetimeSeconds &&
                    expiresAt > retainedAt &&
                    expiresAt - retainedAt <= MlsGroupSession.PreviousReceiveLifetimeSeconds &&
                    lastSeenAt >= retainedAt &&
                    savedCount is >= 0 and <= LeafRatchetChain.MaxSkippedKeys &&
                    blob.Length is >= 1 and <= MlsGroupSession.MaxPreviousReceiveStateBytes &&
                    CryptographicOperations.FixedTimeEquals(successorDigest, SHA384.HashData(session.GroupContext.Encode())) &&
                    HasMatchingOrderCheckpoint(conn, tx, gidHex, storedEpoch, parentDigest);

                if (!metadataValid)
                {
                    PurgeCorruptPreviousReceiveRow(conn, tx, gidHex, Math.Max(0, storedEpoch), Math.Max(0, savedCount), gapTime);
                    return PreviousReceiveLoadStatus.Invalid;
                }

                long effectiveExpiryNow = Math.Max(nowUnixSeconds, Math.Max(lastSeenAt, effectiveWitnessFloor));
                if (effectiveExpiryNow >= expiresAt)
                {
                    DeletePreviousReceiveForGroupInternal(conn, tx, gidHex, effectiveExpiryNow, recordGap: true);
                    return PreviousReceiveLoadStatus.Expired;
                }

                if (nowUnixSeconds < retainedAt || nowUnixSeconds < lastSeenAt ||
                    (effectiveWitnessFloor > FreshnessEvaluator.ChallengeWindowSeconds &&
                     nowUnixSeconds < effectiveWitnessFloor - FreshnessEvaluator.ChallengeWindowSeconds))
                {
                    return PreviousReceiveLoadStatus.ClockRollback;
                }

                long otherTotal = SumOtherGroupsSavedKeys(conn, tx, gidHex);
                long maxPrevGroup = LeafRatchetChain.MaxSkippedKeys - session.ActiveSavedReceiveKeyCount;
                long maxPrevGlobal = MaxSavedKeysGlobal - otherTotal - session.ActiveSavedReceiveKeyCount;
                long maxPrev = Math.Min(maxPrevGroup, maxPrevGlobal);
                if (maxPrev < 0 || savedCount > maxPrev)
                {
                    PurgeCorruptPreviousReceiveRow(conn, tx, gidHex, storedEpoch, savedCount, gapTime);
                    return PreviousReceiveLoadStatus.Invalid;
                }

                try
                {
                    session.AttachPreviousReceiveState(
                        blob, retainedAt, nowUnixSeconds, lastSeenAt, parentDigest, (int)maxPrev);
                    if (session.PreviousSavedReceiveKeyCount != savedCount)
                    {
                        session.DetachPreviousReceiveState();
                        PurgeCorruptPreviousReceiveRow(conn, tx, gidHex, storedEpoch, savedCount, gapTime);
                        return PreviousReceiveLoadStatus.Invalid;
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
                {
                    session.DetachPreviousReceiveState();
                    PurgeCorruptPreviousReceiveRow(conn, tx, gidHex, storedEpoch, savedCount, gapTime);
                    return PreviousReceiveLoadStatus.Invalid;
                }

                if (nowUnixSeconds > lastSeenAt)
                {
                    using var touch = conn.CreateCommand();
                    touch.Transaction = tx;
                    touch.CommandText = "UPDATE mls_previous_epochs SET last_seen_at = $now WHERE group_id_hex = $gid AND last_seen_at < $now;";
                    touch.Parameters.AddWithValue("$now", nowUnixSeconds);
                    touch.Parameters.AddWithValue("$gid", gidHex);
                    touch.ExecuteNonQuery();
                }

                digestOut = SHA256.HashData(blob);
                return PreviousReceiveLoadStatus.Attached;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(blob);
            }
        });

        previousBlobDigest = digestOut;
        return status;
    }

    internal void InvalidatePreviousReceiveState(ReadOnlySpan<byte> groupId, long nowUnixSeconds)
    {
        string gidHex = Convert.ToHexString(groupId);
        RunWriteTransaction((conn, tx) =>
            DeletePreviousReceiveForGroupInternal(conn, tx, gidHex, Math.Max(0, nowUnixSeconds), recordGap: true));
    }

    internal void RecordReceiveGap(
        ReadOnlySpan<byte> groupId,
        ulong epoch,
        uint? senderLeaf,
        ReceiveGapKind kind,
        uint? fromGeneration,
        uint? toGeneration,
        long missingCount,
        bool requiresRejoin,
        bool isAuthenticated,
        long nowUnixSeconds,
        bool accumulateCount = false)
    {
        string gidHex = Convert.ToHexString(groupId);
        RunWriteTransaction((conn, tx) =>
            UpsertReceiveGapInTx(conn, tx, gidHex, checked((long)epoch), senderLeaf, kind,
                fromGeneration, toGeneration, missingCount, requiresRejoin, isAuthenticated,
                Math.Max(0, nowUnixSeconds), accumulateCount));
    }

    internal bool RecordQuarantinedEnvelopeWithGap(
        byte[] deliveryId,
        byte[] groupId,
        byte[] digest,
        long sequence,
        string status,
        ulong epoch,
        uint? senderLeaf,
        ReceiveGapKind gapKind,
        uint? fromGeneration,
        uint? toGeneration,
        long missingCount,
        bool requiresRejoin,
        bool isAuthenticated,
        long nowUnixSeconds,
        bool accumulateCount = false)
    {
        string delivHex = Convert.ToHexString(deliveryId);
        string gidHex = Convert.ToHexString(groupId);
        return RunWriteTransaction((conn, tx) =>
        {
            if (!TryInsertDedupInternal(conn, tx, delivHex, gidHex, digest, sequence, status, nowUnixSeconds))
                return false;
            UpsertReceiveGapInTx(conn, tx, gidHex, checked((long)epoch), senderLeaf, gapKind,
                fromGeneration, toGeneration, missingCount, requiresRejoin, isAuthenticated,
                Math.Max(0, nowUnixSeconds), accumulateCount);
            return true;
        });
    }

    internal bool CommitUnsupportedEvent(
        byte[] deliveryId,
        byte[] digest,
        long sequence,
        string chatId,
        byte[] senderDeviceId,
        string? eventId,
        int? eventKind,
        string reason,
        MlsGroupSession updatedSession,
        MlsReceiveMetadata metadata,
        long nowUnixSeconds,
        DirectAuthorityGuard authority,
        MlsSessionToken token)
    {
        string delivHex = Convert.ToHexString(deliveryId);
        string gidHex = Convert.ToHexString(updatedSession.GroupContext.GroupId);
        byte[]? activeBlob = updatedSession.ActiveStateChanged ? updatedSession.ExportSnapshot() : null;
        byte[]? prevBlob = updatedSession.PreviousReceiveChanged ? updatedSession.ExportPreviousReceiveState() : null;
        try
        {
            return RunWriteTransaction((conn, tx) =>
            {
                VerifyDirectAuthorityInTx(conn, tx, authority);
                if (CheckDedupInTx(conn, tx, delivHex, gidHex, digest) != DeliveryDedupStatus.New)
                    return false;

                if (!TryInsertDedupInternal(conn, tx, delivHex, gidHex, digest, sequence, "unsupported_event", nowUnixSeconds))
                    return false;

                InsertBoundedUnsupportedEventInTx(conn, tx, delivHex, gidHex, chatId,
                    checked((long)metadata.Epoch), senderDeviceId, eventId, eventKind, reason, nowUnixSeconds);
                PersistMlsSessionInTx(conn, tx, updatedSession, activeBlob, prevBlob, sentDelta: 0,
                    nowUnixSeconds, Math.Max(authority.OwnWitnessTimestamp, authority.PeerWitnessTimestamp),
                    token, requireNoPendingAdvance: true);
                ApplyReceiveMetadataGapsInTx(conn, tx, gidHex, metadata, nowUnixSeconds);
                return true;
            });
        }
        finally
        {
            if (activeBlob is not null) CryptographicOperations.ZeroMemory(activeBlob);
            if (prevBlob is not null) CryptographicOperations.ZeroMemory(prevBlob);
        }
    }

    internal bool CommitOwnerUnsupportedEvent(
        ControlChainState chain,
        FreshnessDecision proof,
        byte[] localDeviceId,
        byte[] senderDeviceId,
        byte[] deliveryId,
        byte[] digest,
        long sequence,
        string? eventId,
        int? eventKind,
        string reason,
        MlsGroupSession updatedSession,
        MlsReceiveMetadata metadata,
        long nowUnixSeconds,
        MlsSessionToken token)
    {
        if (!proof.IsCurrentFor(chain, nowUnixSeconds))
            throw new CryptographicException("Current owner authority required.");
        string delivHex = Convert.ToHexString(deliveryId);
        string gidHex = Convert.ToHexString(updatedSession.GroupContext.GroupId);
        byte[]? activeBlob = updatedSession.ActiveStateChanged ? updatedSession.ExportSnapshot() : null;
        try
        {
            return RunWriteTransaction((conn, tx) =>
            {
                CheckOwnerGrantEpoch(conn, tx, chain, localDeviceId, senderDeviceId, updatedSession);
                if (CheckDedupInTx(conn, tx, delivHex, gidHex, digest) != DeliveryDedupStatus.New)
                    return false;
                if (!TryInsertDedupInternal(conn, tx, delivHex, gidHex, digest, sequence, "unsupported_event", nowUnixSeconds))
                    return false;

                InsertBoundedUnsupportedEventInTx(conn, tx, delivHex, gidHex, gidHex,
                    checked((long)metadata.Epoch), senderDeviceId, eventId, eventKind, reason, nowUnixSeconds);
                PersistMlsSessionInTx(conn, tx, updatedSession, activeBlob, null, sentDelta: 0,
                    nowUnixSeconds, proof.WitnessTimestamp, token, requireNoPendingAdvance: true);
                ApplyReceiveMetadataGapsInTx(conn, tx, gidHex, metadata, nowUnixSeconds);
                return true;
            });
        }
        finally
        {
            if (activeBlob is not null) CryptographicOperations.ZeroMemory(activeBlob);
        }
    }

    private static void InsertBoundedUnsupportedEventInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        string delivHex,
        string gidHex,
        string chatId,
        long epoch,
        byte[] senderDeviceId,
        string? eventId,
        int? eventKind,
        string reason,
        long nowUnixSeconds)
    {
        string boundedReason = reason.Length <= 64 ? reason : reason[..64];
        string? boundedEventId = eventId is null ? null : (eventId.Length <= 128 ? eventId : eventId[..128]);
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO unsupported_events(delivery_id_hex, group_id_hex, chat_id, epoch, sender_device_id, event_id, event_kind, reason, received_at)
            VALUES($did, $gid, $cid, $ep, $sender, $eid, $kind, $reason, $now)
            ON CONFLICT(delivery_id_hex) DO NOTHING;
            """;
        ins.Parameters.AddWithValue("$did", delivHex);
        ins.Parameters.AddWithValue("$gid", gidHex);
        ins.Parameters.AddWithValue("$cid", chatId);
        ins.Parameters.AddWithValue("$ep", epoch);
        ins.Parameters.AddWithValue("$sender", senderDeviceId);
        ins.Parameters.AddWithValue("$eid", (object?)boundedEventId ?? DBNull.Value);
        ins.Parameters.AddWithValue("$kind", eventKind.HasValue ? eventKind.Value : DBNull.Value);
        ins.Parameters.AddWithValue("$reason", boundedReason);
        ins.Parameters.AddWithValue("$now", nowUnixSeconds);
        ins.ExecuteNonQuery();

        using var trim = conn.CreateCommand();
        trim.Transaction = tx;
        trim.CommandText = """
            DELETE FROM unsupported_events
            WHERE group_id_hex = $gid AND delivery_id_hex NOT IN (
                SELECT delivery_id_hex FROM unsupported_events
                WHERE group_id_hex = $gid
                ORDER BY received_at DESC, delivery_id_hex DESC
                LIMIT $max
            );
            """;
        trim.Parameters.AddWithValue("$gid", gidHex);
        trim.Parameters.AddWithValue("$max", MaxUnsupportedEventsPerGroup);
        trim.ExecuteNonQuery();
    }

    private static void BackfillMlsSavedKeyCounts(SqliteConnection conn, SqliteTransaction tx)
    {
        var rows = new List<(string Gid, long Epoch, byte[] Blob)>();
        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT group_id_hex, epoch, state_blob FROM mls_groups;";
            using var r = sel.ExecuteReader();
            while (r.Read())
                rows.Add((r.GetString(0), r.GetInt64(1), (byte[])r[2]));
        }

        try
        {
            long total = 0;
            foreach (var (gid, epoch, blob) in rows)
            {
                using var session = MlsGroupSession.ImportSnapshot(blob, out bool prunedNodeKeys);
                if (epoch < 0 || session.GroupContext.Epoch != (ulong)epoch ||
                    !string.Equals(Convert.ToHexString(session.GroupContext.GroupId), gid, StringComparison.Ordinal))
                    throw new InvalidDataException("Persisted MLS group snapshot failed migration validation.");
                int count = session.ActiveSavedReceiveKeyCount;
                if (count < 0 || count > LeafRatchetChain.MaxSkippedKeys)
                    throw new InvalidDataException("Persisted MLS group exceeds saved-key limit.");
                total += count;
                if (total > MaxSavedKeysGlobal)
                    throw new InvalidDataException("Persisted MLS groups exceed global saved-key limit.");

                using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE mls_groups
                    SET saved_key_count = $cnt, state_blob = COALESCE($snapshot, state_blob)
                    WHERE group_id_hex = $gid;
                    """;
                upd.Parameters.AddWithValue("$cnt", count);
                upd.Parameters.AddWithValue("$gid", gid);
                byte[]? normalized = prunedNodeKeys ? session.ExportSnapshot() : null;
                try
                {
                    upd.Parameters.AddWithValue("$snapshot", (object?)normalized ?? DBNull.Value);
                    upd.ExecuteNonQuery();
                }
                finally
                {
                    if (normalized is not null) CryptographicOperations.ZeroMemory(normalized);
                }
            }
        }
        finally
        {
            foreach (var (_, _, blob) in rows)
                CryptographicOperations.ZeroMemory(blob);
        }
    }

    // Uses only durable timestamps stored in the vault, never the host wall clock,
    // so reopening a vault does not discard state on an unverified clock or synthetic test time.
    private static void SanitizePreviousReceiveStatesOnOpen(SqliteConnection conn, SqliteTransaction tx)
    {
        if (IsAccountUnavailable(conn, tx, out long hwWitnessTs))
        {
            DeleteAllPreviousReceiveInternal(conn, tx, Math.Max(0, hwWitnessTs));
            return;
        }

        var invalid = new List<(string Gid, long Epoch, long Saved, long Time, bool Corrupt)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT p.group_id_hex, p.epoch, p.retained_at, p.expires_at, p.last_seen_at, p.saved_key_count,
                       length(p.parent_digest), length(p.successor_digest), length(p.state_blob),
                       g.epoch, g.saved_key_count,
                       COALESCE((
                           SELECT MAX(pa.witness_timestamp)
                           FROM conversations c JOIN peer_authority pa ON pa.account_id = c.peer_account_id
                           WHERE c.group_id_hex = p.group_id_hex
                       ), 0),
                       EXISTS(
                           SELECT 1 FROM group_order_checkpoints cp
                           WHERE cp.group_id_hex = p.group_id_hex AND cp.parent_epoch = p.epoch AND cp.parent_digest = p.parent_digest
                       )
                FROM mls_previous_epochs p
                LEFT JOIN mls_groups g ON g.group_id_hex = p.group_id_hex;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string gid = r.GetString(0);
                long ep = r.GetInt64(1);
                long retained = r.GetInt64(2);
                long expires = r.GetInt64(3);
                long lastSeen = r.GetInt64(4);
                long saved = r.GetInt64(5);
                long pdLen = r.GetInt64(6);
                long sdLen = r.GetInt64(7);
                long blobLen = r.GetInt64(8);
                bool hasGroup = !r.IsDBNull(9);
                long groupEpoch = hasGroup ? r.GetInt64(9) : -1;
                long groupSaved = hasGroup ? r.GetInt64(10) : 0;
                long peerTs = r.GetInt64(11);
                bool hasCheckpoint = r.GetInt64(12) == 1;

                long floor = Math.Max(0, Math.Max(lastSeen, Math.Max(hwWitnessTs, peerTs)));
                bool corrupt = !hasGroup || ep < 0 || groupEpoch <= 0 || ep != groupEpoch - 1 ||
                    retained < 0 || expires <= retained || expires - retained > MlsGroupSession.PreviousReceiveLifetimeSeconds ||
                    lastSeen < retained || saved < 0 || saved > LeafRatchetChain.MaxSkippedKeys ||
                    groupSaved + saved > LeafRatchetChain.MaxSkippedKeys ||
                    pdLen != 48 || sdLen != 48 ||
                    blobLen is < 1 or > MlsGroupSession.MaxPreviousReceiveStateBytes ||
                    !hasCheckpoint;
                if (corrupt)
                    invalid.Add((gid, Math.Max(0, ep), Math.Max(0, saved), floor, true));
                else if (floor >= expires)
                    invalid.Add((gid, ep, saved, floor, false));
            }
        }

        foreach (var (gid, ep, saved, time, corrupt) in invalid)
        {
            if (corrupt)
                PurgeCorruptPreviousReceiveRow(conn, tx, gid, ep, saved, time);
            else
                DeletePreviousReceiveForGroupInternal(conn, tx, gid, time, recordGap: true);
        }
    }

    private static int PurgeExpiredPreviousReceiveStatesInternal(
        SqliteConnection conn,
        SqliteTransaction tx,
        long expiryNowUnixSeconds,
        long? observeLocalNow,
        HashSet<(string GroupIdHex, ulong Epoch)>? expiredOut = null)
    {
        if (IsAccountUnavailable(conn, tx, out long hwWitnessTs))
            return DeleteAllPreviousReceiveInternal(conn, tx, Math.Max(0, Math.Max(expiryNowUnixSeconds, hwWitnessTs)));

        var expired = new List<(string Gid, long Epoch, long Time, bool ByExpiry)>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT p.group_id_hex, p.expires_at, p.last_seen_at, p.epoch, g.epoch,
                       COALESCE((
                           SELECT MAX(pa.witness_timestamp)
                           FROM conversations c JOIN peer_authority pa ON pa.account_id = c.peer_account_id
                           WHERE c.group_id_hex = p.group_id_hex
                       ), 0)
                FROM mls_previous_epochs p
                LEFT JOIN mls_groups g ON g.group_id_hex = p.group_id_hex;
                """;
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string gid = r.GetString(0);
                long expires = r.GetInt64(1);
                long lastSeen = r.GetInt64(2);
                long prevEpoch = r.GetInt64(3);
                bool hasGroup = !r.IsDBNull(4);
                long groupEpoch = hasGroup ? r.GetInt64(4) : -1;
                long peerTs = r.GetInt64(5);
                long effective = Math.Max(expiryNowUnixSeconds, Math.Max(lastSeen, Math.Max(hwWitnessTs, peerTs)));
                bool staleEpoch = !hasGroup || prevEpoch != groupEpoch - 1;
                if (staleEpoch || effective >= expires)
                    expired.Add((gid, prevEpoch, Math.Max(0, effective), !staleEpoch && effective >= expires));
            }
        }

        int removed = 0;
        foreach (var (gid, prevEpoch, time, byExpiry) in expired)
        {
            if (DeletePreviousReceiveForGroupInternal(conn, tx, gid, time, recordGap: true))
            {
                removed++;
                if (byExpiry && prevEpoch >= 0)
                    expiredOut?.Add((gid, (ulong)prevEpoch));
            }
        }

        if (observeLocalNow is long localNow && localNow >= 0)
        {
            using var touch = conn.CreateCommand();
            touch.Transaction = tx;
            touch.CommandText = "UPDATE mls_previous_epochs SET last_seen_at = $now WHERE last_seen_at < $now;";
            touch.Parameters.AddWithValue("$now", localNow);
            touch.ExecuteNonQuery();
        }

        return removed;
    }

    private static void PurgeCorruptPreviousReceiveRow(
        SqliteConnection conn,
        SqliteTransaction tx,
        string gidHex,
        long epoch,
        long savedCount,
        long nowUnixSeconds)
    {
        using var del = conn.CreateCommand();
        del.Transaction = tx;
        del.CommandText = "DELETE FROM mls_previous_epochs WHERE group_id_hex = $gid;";
        del.Parameters.AddWithValue("$gid", gidHex);
        if (del.ExecuteNonQuery() > 0)
        {
            ResolveMissingGenerationsForEpochInTx(conn, tx, gidHex, epoch, nowUnixSeconds);
            UpsertReceiveGapInTx(conn, tx, gidHex, epoch, null, ReceiveGapKind.CorruptPreviousEpoch,
                null, null, Math.Max(1, savedCount), requiresRejoin: false, isAuthenticated: true,
                nowUnixSeconds, accumulateCount: false);
        }
    }

    private static bool DeletePreviousReceiveForGroupInternal(
        SqliteConnection conn,
        SqliteTransaction tx,
        string gidHex,
        long nowUnixSeconds,
        bool recordGap)
    {
        long epoch;
        long saved;
        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT epoch, saved_key_count FROM mls_previous_epochs WHERE group_id_hex = $gid;";
            sel.Parameters.AddWithValue("$gid", gidHex);
            using var r = sel.ExecuteReader();
            if (!r.Read()) return false;
            epoch = r.GetInt64(0);
            saved = r.GetInt64(1);
        }

        using var del = conn.CreateCommand();
        del.Transaction = tx;
        del.CommandText = "DELETE FROM mls_previous_epochs WHERE group_id_hex = $gid;";
        del.Parameters.AddWithValue("$gid", gidHex);
        if (del.ExecuteNonQuery() == 0) return false;

        if (recordGap && epoch >= 0 && saved > 0)
            RecordDroppedSkippedKeysInTx(conn, tx, gidHex, epoch, saved, Math.Max(0, nowUnixSeconds));
        return true;
    }

    private static int DeleteAllPreviousReceiveInternal(SqliteConnection conn, SqliteTransaction tx, long nowUnixSeconds)
    {
        var gids = new List<string>();
        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT group_id_hex FROM mls_previous_epochs;";
            using var r = sel.ExecuteReader();
            while (r.Read()) gids.Add(r.GetString(0));
        }

        int removed = 0;
        foreach (string gid in gids)
        {
            if (DeletePreviousReceiveForGroupInternal(conn, tx, gid, nowUnixSeconds, recordGap: true))
                removed++;
        }
        return removed;
    }

    private static void DeletePreviousReceiveForPeerInternal(
        SqliteConnection conn,
        SqliteTransaction tx,
        byte[] peerAccountId,
        long nowUnixSeconds,
        ulong? explicitPeerGeneration = null)
    {
        var gids = new HashSet<string>(StringComparer.Ordinal);
        using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT group_id_hex FROM conversations WHERE peer_account_id = $peer;";
            sel.Parameters.AddWithValue("$peer", peerAccountId);
            using var r = sel.ExecuteReader();
            while (r.Read()) gids.Add(r.GetString(0));
        }

        byte[]? ownId = null;
        ulong ownGen = 1;
        using (var own = conn.CreateCommand())
        {
            own.Transaction = tx;
            own.CommandText = "SELECT account_id, hw_recovery_gen FROM account_meta WHERE id = 1;";
            using var r = own.ExecuteReader();
            if (r.Read())
            {
                ownId = (byte[])r[0];
                ownGen = checked((ulong)r.GetInt64(1));
            }
        }

        if (ownId is { Length: 32 } && peerAccountId.Length == 32 && !ownId.AsSpan().SequenceEqual(peerAccountId))
        {
            if (explicitPeerGeneration is ulong gen)
                gids.Add(Convert.ToHexString(PairingCeremony.DeriveCanonicalDirectGroupId(ownId, peerAccountId, ownGen, gen)));

            using var pa = conn.CreateCommand();
            pa.Transaction = tx;
            pa.CommandText = "SELECT recovery_generation FROM peer_authority WHERE account_id = $peer;";
            pa.Parameters.AddWithValue("$peer", peerAccountId);
            object? storedGen = pa.ExecuteScalar();
            if (storedGen is long pg && pg >= 1)
                gids.Add(Convert.ToHexString(PairingCeremony.DeriveCanonicalDirectGroupId(ownId, peerAccountId, ownGen, (ulong)pg)));
            else
                gids.Add(Convert.ToHexString(PairingCeremony.DeriveCanonicalDirectGroupId(ownId, peerAccountId, ownGen, 1)));
        }

        foreach (string gid in gids)
            DeletePreviousReceiveForGroupInternal(conn, tx, gid, nowUnixSeconds, recordGap: true);
    }

    private static void RecordDroppedSkippedKeysInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        string gidHex,
        long epoch,
        long droppedCount,
        long nowUnixSeconds)
    {
        if (droppedCount <= 0) return;
        ResolveMissingGenerationsForEpochInTx(conn, tx, gidHex, epoch, nowUnixSeconds);
        UpsertReceiveGapInTx(conn, tx, gidHex, epoch, null, ReceiveGapKind.UnrecoverableSkippedKeys,
            null, null, droppedCount, requiresRejoin: false, isAuthenticated: true,
            nowUnixSeconds, accumulateCount: true);
    }

    private static void ResolveMissingGenerationsForEpochInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        string gidHex,
        long epoch,
        long nowUnixSeconds)
    {
        using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = """
            UPDATE receive_gaps
            SET is_resolved = 1, last_seen_at = MAX(last_seen_at, $now)
            WHERE group_id_hex = $gid AND epoch = $ep AND kind = 'missing_generations' AND is_resolved = 0;
            """;
        upd.Parameters.AddWithValue("$gid", gidHex);
        upd.Parameters.AddWithValue("$ep", epoch);
        upd.Parameters.AddWithValue("$now", nowUnixSeconds);
        upd.ExecuteNonQuery();
    }

    private static void ClearRejoinRequirementThroughEpochInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        string gidHex,
        long throughEpoch,
        long nowUnixSeconds)
    {
        using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = """
            UPDATE receive_gaps
            SET requires_rejoin = 0, last_seen_at = MAX(last_seen_at, $now)
            WHERE group_id_hex = $gid AND epoch <= $ep AND requires_rejoin = 1;
            """;
        upd.Parameters.AddWithValue("$gid", gidHex);
        upd.Parameters.AddWithValue("$ep", throughEpoch);
        upd.Parameters.AddWithValue("$now", nowUnixSeconds);
        upd.ExecuteNonQuery();
    }

    private static void ApplyReceiveMetadataGapsInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        string gidHex,
        MlsReceiveMetadata meta,
        long nowUnixSeconds)
    {
        long epoch = checked((long)meta.Epoch);
        long now = Math.Max(0, nowUnixSeconds);
        if (meta.SkippedCount > 0)
        {
            uint toGen = checked(meta.SkippedFromGeneration + meta.SkippedCount - 1);
            UpsertReceiveGapInTx(conn, tx, gidHex, epoch, meta.SenderLeaf, ReceiveGapKind.MissingGenerations,
                meta.SkippedFromGeneration, toGen, meta.RemainingChainSkippedCount,
                requiresRejoin: false, isAuthenticated: true, now, accumulateCount: false);
        }
        else if (meta.ConsumedSavedKey)
        {
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE receive_gaps
                SET missing_count = $cnt,
                    is_resolved = CASE WHEN $cnt = 0 THEN 1 ELSE 0 END,
                    last_seen_at = MAX(last_seen_at, $now)
                WHERE group_id_hex = $gid AND epoch = $ep AND sender_leaf = $leaf
                  AND kind = 'missing_generations' AND is_resolved = 0;
                """;
            upd.Parameters.AddWithValue("$cnt", meta.RemainingChainSkippedCount);
            upd.Parameters.AddWithValue("$now", now);
            upd.Parameters.AddWithValue("$gid", gidHex);
            upd.Parameters.AddWithValue("$ep", epoch);
            upd.Parameters.AddWithValue("$leaf", (long)meta.SenderLeaf);
            upd.ExecuteNonQuery();
        }

        if (meta.NextGeneration > 0)
        {
            using var resolve = conn.CreateCommand();
            resolve.Transaction = tx;
            resolve.CommandText = """
                UPDATE receive_gaps
                SET is_resolved = 1, requires_rejoin = 0, last_seen_at = MAX(last_seen_at, $now)
                WHERE group_id_hex = $gid AND epoch = $ep AND sender_leaf = $leaf
                  AND kind IN ('forward_skip_exceeded', 'skipped_key_budget_exhausted')
                  AND is_resolved = 0 AND to_generation IS NOT NULL AND to_generation < $next;
                """;
            resolve.Parameters.AddWithValue("$now", now);
            resolve.Parameters.AddWithValue("$gid", gidHex);
            resolve.Parameters.AddWithValue("$ep", epoch);
            resolve.Parameters.AddWithValue("$leaf", (long)meta.SenderLeaf);
            resolve.Parameters.AddWithValue("$next", (long)meta.NextGeneration);
            resolve.ExecuteNonQuery();
        }
    }

    private static void UpsertReceiveGapInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        string gidHex,
        long epoch,
        uint? senderLeaf,
        ReceiveGapKind kind,
        uint? fromGeneration,
        uint? toGeneration,
        long missingCount,
        bool requiresRejoin,
        bool isAuthenticated,
        long nowUnixSeconds,
        bool accumulateCount)
    {
        string kindText = FormatGapKind(kind);
        long leafVal = senderLeaf.HasValue ? senderLeaf.Value : -1L;
        long boundedCount = Math.Max(0, missingCount);

        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO receive_gaps(
                group_id_hex, epoch, sender_leaf, kind, from_generation, to_generation,
                missing_count, requires_rejoin, is_authenticated, is_resolved, first_seen_at, last_seen_at)
            VALUES($gid, $ep, $leaf, $kind, $from, $to, $cnt, $rejoin, $auth, 0, $now, $now)
            ON CONFLICT(group_id_hex, epoch, sender_leaf, kind) DO UPDATE SET
                from_generation = CASE
                    WHEN receive_gaps.is_resolved = 1 OR receive_gaps.from_generation IS NULL THEN excluded.from_generation
                    WHEN excluded.from_generation IS NULL THEN receive_gaps.from_generation
                    ELSE MIN(receive_gaps.from_generation, excluded.from_generation)
                END,
                to_generation = CASE
                    WHEN receive_gaps.is_resolved = 1 OR receive_gaps.to_generation IS NULL THEN excluded.to_generation
                    WHEN excluded.to_generation IS NULL THEN receive_gaps.to_generation
                    ELSE MAX(receive_gaps.to_generation, excluded.to_generation)
                END,
                missing_count = CASE
                    WHEN receive_gaps.is_resolved = 1 THEN excluded.missing_count
                    WHEN $acc = 1 THEN MIN(1000000000, receive_gaps.missing_count + excluded.missing_count)
                    ELSE excluded.missing_count
                END,
                requires_rejoin = CASE
                    WHEN receive_gaps.is_resolved = 1 THEN excluded.requires_rejoin
                    ELSE MAX(receive_gaps.requires_rejoin, excluded.requires_rejoin)
                END,
                is_authenticated = MAX(receive_gaps.is_authenticated, excluded.is_authenticated),
                is_resolved = 0,
                last_seen_at = MAX(receive_gaps.last_seen_at, excluded.last_seen_at);
            """;
        cmd.Parameters.AddWithValue("$gid", gidHex);
        cmd.Parameters.AddWithValue("$ep", epoch);
        cmd.Parameters.AddWithValue("$leaf", leafVal);
        cmd.Parameters.AddWithValue("$kind", kindText);
        cmd.Parameters.AddWithValue("$from", fromGeneration.HasValue ? (long)fromGeneration.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$to", toGeneration.HasValue ? (long)toGeneration.Value : DBNull.Value);
        cmd.Parameters.AddWithValue("$cnt", boundedCount);
        cmd.Parameters.AddWithValue("$rejoin", requiresRejoin ? 1 : 0);
        cmd.Parameters.AddWithValue("$auth", isAuthenticated ? 1 : 0);
        cmd.Parameters.AddWithValue("$now", nowUnixSeconds);
        cmd.Parameters.AddWithValue("$acc", accumulateCount ? 1 : 0);
        cmd.ExecuteNonQuery();

        // Keep authenticated and rejoin-required gaps ahead of unauthenticated or resolved rows
        // so unauthenticated old-epoch envelopes cannot evict verified loss records.
        using var trim = conn.CreateCommand();
        trim.Transaction = tx;
        trim.CommandText = """
            DELETE FROM receive_gaps
            WHERE group_id_hex = $gid AND gap_id NOT IN (
                SELECT gap_id FROM receive_gaps
                WHERE group_id_hex = $gid
                ORDER BY is_resolved ASC, is_authenticated DESC, requires_rejoin DESC, last_seen_at DESC, gap_id DESC
                LIMIT $max
            );
            """;
        trim.Parameters.AddWithValue("$gid", gidHex);
        trim.Parameters.AddWithValue("$max", MaxReceiveGapsPerGroup);
        trim.ExecuteNonQuery();
    }

    private static string? BuildGapStatusNote(SqliteConnection conn, string gidHex)
    {
        bool requiresRejoin = false;
        bool hasUnrecoverableGap = false;
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT
                    MAX(CASE WHEN requires_rejoin = 1 THEN 1 ELSE 0 END),
                    MAX(CASE WHEN kind IN ('unrecoverable_skipped_keys', 'corrupt_previous_epoch', 'generation_exhausted') THEN 1 ELSE 0 END)
                FROM receive_gaps
                WHERE group_id_hex = $gid AND is_resolved = 0 AND is_authenticated = 1;
                """;
            cmd.Parameters.AddWithValue("$gid", gidHex);
            using var r = cmd.ExecuteReader();
            if (r.Read())
            {
                requiresRejoin = !r.IsDBNull(0) && r.GetInt64(0) == 1;
                hasUnrecoverableGap = !r.IsDBNull(1) && r.GetInt64(1) == 1;
            }
        }
        bool hasUnsupported = false;
        try
        {
            using var uCmd = conn.CreateCommand();
            uCmd.CommandText = "SELECT EXISTS(SELECT 1 FROM unsupported_events WHERE group_id_hex = $gid);";
            uCmd.Parameters.AddWithValue("$gid", gidHex);
            hasUnsupported = Convert.ToInt64(uCmd.ExecuteScalar()) == 1;
        }
        catch (SqliteException ex) when (ex.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase))
        {
            hasUnsupported = false;
        }
        if (requiresRejoin)
            return MessagingEngine.ReconnectNeeded;
        if (hasUnrecoverableGap && hasUnsupported)
            return "Some earlier messages couldn't be recovered, and an unsupported message was received. Update YINWYR to view it.";
        if (hasUnrecoverableGap)
            return "Some earlier messages could not be recovered.";
        if (hasUnsupported)
            return "An unsupported message was received. Update YINWYR to view it.";
        return null;
    }

    private static void VerifyDirectAuthorityInTx(SqliteConnection conn, SqliteTransaction tx, DirectAuthorityGuard guard)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT EXISTS(
                SELECT 1
                FROM account_meta a
                JOIN contacts c ON c.account_id = $peer
                JOIN peer_authority p ON p.account_id = c.account_id
                WHERE a.id = 1
                  AND a.account_id = $own
                  AND a.head_digest = $ownHead
                  AND a.is_retired = 0
                  AND a.is_frozen = 0
                  AND a.hw_witness_ts <= $ownTs
                  AND c.recovery_pub = $peerRoot
                  AND c.trust_state IN ($verified, $pinned)
                  AND p.head_digest = $peerHead
                  AND p.witness_timestamp <= $peerTs
            );
            """;
        cmd.Parameters.AddWithValue("$own", guard.OwnAccountId);
        cmd.Parameters.AddWithValue("$ownHead", guard.OwnHeadDigest);
        cmd.Parameters.AddWithValue("$ownTs", guard.OwnWitnessTimestamp);
        cmd.Parameters.AddWithValue("$peer", guard.PeerAccountId);
        cmd.Parameters.AddWithValue("$peerHead", guard.PeerHeadDigest);
        cmd.Parameters.AddWithValue("$peerRoot", guard.PeerRecoveryPublicKey);
        cmd.Parameters.AddWithValue("$peerTs", guard.PeerWitnessTimestamp);
        cmd.Parameters.AddWithValue("$verified", (int)FriendTrustState.Verified);
        cmd.Parameters.AddWithValue("$pinned", (int)FriendTrustState.Pinned);
        if (Convert.ToInt64(cmd.ExecuteScalar()) != 1)
            throw new CryptographicException("Conversation authority changed before commit.");
    }

    private static void ValidateDurableSavedKeyRows(SqliteConnection conn, SqliteTransaction? tx)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM mls_groups WHERE saved_key_count < 0 OR saved_key_count > $perGroup
                UNION ALL
                SELECT 1 FROM mls_previous_epochs WHERE saved_key_count < 0 OR saved_key_count > $perGroup
                UNION ALL
                SELECT 1 FROM mls_groups g
                JOIN mls_previous_epochs p ON p.group_id_hex = g.group_id_hex
                WHERE g.saved_key_count + p.saved_key_count > $perGroup
            );
            """;
        cmd.Parameters.AddWithValue("$perGroup", LeafRatchetChain.MaxSkippedKeys);
        if (Convert.ToInt64(cmd.ExecuteScalar()) == 1)
            throw new InvalidDataException("Persisted MLS saved-key counts violate per-group bounds.");
    }

    private static long ReadPreviousSavedKeyCount(SqliteConnection conn, SqliteTransaction? tx, string gidHex)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT COALESCE((SELECT saved_key_count FROM mls_previous_epochs WHERE group_id_hex = $gid), 0);";
        cmd.Parameters.AddWithValue("$gid", gidHex);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static long SumOtherGroupsSavedKeys(SqliteConnection conn, SqliteTransaction? tx, string gidHex)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT
                COALESCE((SELECT SUM(saved_key_count) FROM mls_groups WHERE group_id_hex <> $gid), 0) +
                COALESCE((SELECT SUM(saved_key_count) FROM mls_previous_epochs WHERE group_id_hex <> $gid), 0);
            """;
        cmd.Parameters.AddWithValue("$gid", gidHex);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static bool FitsSavedKeyBudgetInternal(
        SqliteConnection conn,
        SqliteTransaction tx,
        string gidHex,
        int newActiveSaved,
        int newPrevSaved)
    {
        if (newActiveSaved < 0 || newPrevSaved < 0 ||
            (long)newActiveSaved + newPrevSaved > LeafRatchetChain.MaxSkippedKeys)
            return false;
        ValidateDurableSavedKeyRows(conn, tx);
        long otherTotal = SumOtherGroupsSavedKeys(conn, tx, gidHex);
        return otherTotal >= 0 && otherTotal + newActiveSaved + newPrevSaved <= MaxSavedKeysGlobal;
    }

    private static void EnforceSavedKeyBudgetInternal(
        SqliteConnection conn,
        SqliteTransaction tx,
        string gidHex,
        int newActiveSaved,
        int newPrevSaved)
    {
        if (newActiveSaved < 0 || newPrevSaved < 0 ||
            (long)newActiveSaved + newPrevSaved > LeafRatchetChain.MaxSkippedKeys)
            throw new CryptographicException("MLS group saved-key budget exceeded.");
        ValidateDurableSavedKeyRows(conn, tx);
        long otherTotal = SumOtherGroupsSavedKeys(conn, tx, gidHex);
        if (otherTotal < 0 || otherTotal + newActiveSaved + newPrevSaved > MaxSavedKeysGlobal)
            throw new CryptographicException("Global MLS saved-key budget exceeded.");
    }

    private static void PersistMlsSessionInTx(
        SqliteConnection conn,
        SqliteTransaction tx,
        MlsGroupSession session,
        byte[]? activeBlob,
        byte[]? previousBlob,
        int sentDelta,
        long nowUnixSeconds,
        long witnessFloorUnixSeconds,
        MlsSessionToken? expectedToken,
        bool requireNoPendingAdvance)
    {
        if (nowUnixSeconds < 0)
            throw new ArgumentOutOfRangeException(nameof(nowUnixSeconds));
        if (activeBlob is null && !session.PreviousReceiveChanged)
            throw new InvalidOperationException("No MLS state change to persist.");
        if (session.PreviousReceiveChanged && previousBlob is null)
            throw new InvalidOperationException("Previous receive state changed without a serialized update.");

        string gidHex = Convert.ToHexString(session.GroupContext.GroupId);
        long epoch = checked((long)session.GroupContext.Epoch);

        long existingEpoch;
        int existingActiveSaved;
        byte[] existingActiveBlob;
        using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT epoch, saved_key_count, state_blob FROM mls_groups WHERE group_id_hex = $gid;";
            read.Parameters.AddWithValue("$gid", gidHex);
            using var r = read.ExecuteReader();
            if (!r.Read())
                throw new InvalidOperationException("MLS group state no longer exists.");
            existingEpoch = r.GetInt64(0);
            existingActiveSaved = checked((int)r.GetInt64(1));
            existingActiveBlob = (byte[])r[2];
        }
        try
        {
            if (existingEpoch != epoch)
                throw new InvalidOperationException("MLS group epoch changed before commit.");
            if (expectedToken is not null &&
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(existingActiveBlob), expectedToken.ActiveDigest))
                throw new InvalidOperationException("MLS group state changed concurrently.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(existingActiveBlob);
        }

        if (requireNoPendingAdvance)
        {
            using var pending = conn.CreateCommand();
            pending.Transaction = tx;
            pending.CommandText = "SELECT EXISTS(SELECT 1 FROM pending_group_advances WHERE group_id_hex = $gid);";
            pending.Parameters.AddWithValue("$gid", gidHex);
            if (Convert.ToInt64(pending.ExecuteScalar()) == 1)
                throw new InvalidOperationException("Ordered group transition is pending.");
        }

        long expiryNow = Math.Max(nowUnixSeconds, witnessFloorUnixSeconds);
        PurgeExpiredPreviousReceiveStatesInternal(conn, tx, expiryNow, observeLocalNow: null);

        int newActiveSaved = activeBlob is not null ? session.ActiveSavedReceiveKeyCount : existingActiveSaved;

        if (session.PreviousReceiveChanged)
        {
            _ = IsAccountUnavailable(conn, tx, out long hwWitnessTs);
            long peerWitnessTs = ReadPeerWitnessTimestampForGroup(conn, tx, gidHex);
            long effectiveWitness = Math.Max(witnessFloorUnixSeconds, Math.Max(hwWitnessTs, peerWitnessTs));

            long prevEpoch = checked((long)session.PreviousReceiveEpoch);
            long retainedAt = session.PreviousReceiveRetainedAt;
            byte[] parentDigest = session.PreviousReceiveParentDigest;
            byte[] successorDigest = SHA384.HashData(session.GroupContext.Encode());

            long storedEpoch, storedRetained, storedExpires, storedLastSeen;
            byte[] storedParent, storedSuccessor, storedBlob;
            using (var prevRead = conn.CreateCommand())
            {
                prevRead.Transaction = tx;
                prevRead.CommandText = """
                    SELECT epoch, retained_at, expires_at, last_seen_at, parent_digest, successor_digest, state_blob
                    FROM mls_previous_epochs WHERE group_id_hex = $gid;
                    """;
                prevRead.Parameters.AddWithValue("$gid", gidHex);
                using var r = prevRead.ExecuteReader();
                if (!r.Read())
                    throw new InvalidOperationException("Previous receive state is no longer available.");
                storedEpoch = r.GetInt64(0);
                storedRetained = r.GetInt64(1);
                storedExpires = r.GetInt64(2);
                storedLastSeen = r.GetInt64(3);
                storedParent = (byte[])r[4];
                storedSuccessor = (byte[])r[5];
                storedBlob = (byte[])r[6];
            }
            try
            {
                if (storedEpoch != prevEpoch || storedRetained != retainedAt ||
                    !CryptographicOperations.FixedTimeEquals(storedParent, parentDigest) ||
                    !CryptographicOperations.FixedTimeEquals(storedSuccessor, successorDigest) ||
                    nowUnixSeconds < storedRetained || nowUnixSeconds < storedLastSeen ||
                    Math.Max(nowUnixSeconds, Math.Max(storedLastSeen, effectiveWitness)) >= storedExpires ||
                    (effectiveWitness > FreshnessEvaluator.ChallengeWindowSeconds &&
                     nowUnixSeconds < effectiveWitness - FreshnessEvaluator.ChallengeWindowSeconds))
                    throw new InvalidOperationException("Previous receive state expired or changed before commit.");

                if (expectedToken?.PreviousDigest is { } expectedPrev &&
                    !CryptographicOperations.FixedTimeEquals(SHA256.HashData(storedBlob), expectedPrev))
                    throw new InvalidOperationException("Previous receive state changed concurrently.");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(storedBlob);
            }

            int newPrevSaved = session.PreviousSavedReceiveKeyCount;
            EnforceSavedKeyBudgetInternal(conn, tx, gidHex, newActiveSaved, newPrevSaved);

            using var updPrev = conn.CreateCommand();
            updPrev.Transaction = tx;
            updPrev.CommandText = """
                UPDATE mls_previous_epochs
                SET state_blob = $blob, saved_key_count = $saved, last_seen_at = MAX(last_seen_at, $now)
                WHERE group_id_hex = $gid AND epoch = $ep AND retained_at = $ret AND parent_digest = $pd;
                """;
            updPrev.Parameters.AddWithValue("$blob", previousBlob!);
            updPrev.Parameters.AddWithValue("$saved", newPrevSaved);
            updPrev.Parameters.AddWithValue("$now", nowUnixSeconds);
            updPrev.Parameters.AddWithValue("$gid", gidHex);
            updPrev.Parameters.AddWithValue("$ep", prevEpoch);
            updPrev.Parameters.AddWithValue("$ret", retainedAt);
            updPrev.Parameters.AddWithValue("$pd", parentDigest);
            if (updPrev.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("Previous receive state update conflicted.");
        }
        else
        {
            int existingPrevSaved = checked((int)ReadPreviousSavedKeyCount(conn, tx, gidHex));
            EnforceSavedKeyBudgetInternal(conn, tx, gidHex, newActiveSaved, existingPrevSaved);

            using var touch = conn.CreateCommand();
            touch.Transaction = tx;
            touch.CommandText = "UPDATE mls_previous_epochs SET last_seen_at = $now WHERE group_id_hex = $gid AND last_seen_at < $now;";
            touch.Parameters.AddWithValue("$now", nowUnixSeconds);
            touch.Parameters.AddWithValue("$gid", gidHex);
            touch.ExecuteNonQuery();
        }

        if (activeBlob is not null)
        {
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE mls_groups
                SET state_blob = $blob,
                    saved_key_count = $saved,
                    sent_since_update = sent_since_update + $sent,
                    updated_at = MAX(updated_at, $now)
                WHERE group_id_hex = $gid AND epoch = $ep;
                """;
            upd.Parameters.AddWithValue("$blob", activeBlob);
            upd.Parameters.AddWithValue("$saved", newActiveSaved);
            upd.Parameters.AddWithValue("$sent", sentDelta);
            upd.Parameters.AddWithValue("$now", nowUnixSeconds);
            upd.Parameters.AddWithValue("$gid", gidHex);
            upd.Parameters.AddWithValue("$ep", epoch);
            if (upd.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("MLS group state update conflicted.");
        }
    }

    private static bool IsAccountUnavailable(SqliteConnection conn, SqliteTransaction tx, out long hwWitnessTs)
    {
        hwWitnessTs = 0;
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT is_retired, is_frozen, hw_witness_ts FROM account_meta WHERE id = 1;";
        using var r = cmd.ExecuteReader();
        if (!r.Read()) return false;
        hwWitnessTs = r.GetInt64(2);
        return r.GetInt64(0) != 0 || r.GetInt64(1) != 0;
    }

    private static long ReadPeerWitnessTimestampForGroup(SqliteConnection conn, SqliteTransaction tx, string gidHex)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT COALESCE(MAX(pa.witness_timestamp), 0)
            FROM conversations c
            JOIN peer_authority pa ON pa.account_id = c.peer_account_id
            WHERE c.group_id_hex = $gid;
            """;
        cmd.Parameters.AddWithValue("$gid", gidHex);
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    private static bool HasMatchingOrderCheckpoint(
        SqliteConnection conn,
        SqliteTransaction tx,
        string gidHex,
        long parentEpoch,
        byte[] parentDigest)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT EXISTS(
                SELECT 1 FROM group_order_checkpoints
                WHERE group_id_hex = $gid AND parent_epoch = $ep AND parent_digest = $pd
            );
            """;
        cmd.Parameters.AddWithValue("$gid", gidHex);
        cmd.Parameters.AddWithValue("$ep", parentEpoch);
        cmd.Parameters.AddWithValue("$pd", parentDigest);
        return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
    }

    private static bool AllLeavesAuthorized(MlsGroupSession session, ControlChainState own, ControlChainState? peer) =>
        AllLeaves(session, leaf => own.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ||
            (peer?.IsAuthorizedMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ?? false));

    // Someone catching up passes through steps with devices that were removed since.
    private static bool AllLeavesKnown(MlsGroupSession session, ControlChainState own, ControlChainState? peer) =>
        AllLeaves(session, leaf => own.IsPastOrPresentMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ||
            (peer?.IsPastOrPresentMlsLeaf(leaf.SignatureKey, leaf.Credential.Identity) ?? false));

    private static bool AllLeaves(MlsGroupSession session, Func<MlsLeafNode, bool> belongs)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < session.Tree.LeafCount; i++)
        {
            if (session.Tree.GetLeaf(i) is not { } leaf) continue;
            if (!belongs(leaf) || !seen.Add(Convert.ToHexString(leaf.Credential.Identity)))
                return false;
        }
        return true;
    }

    private static string FormatGapKind(ReceiveGapKind kind) => kind switch
    {
        ReceiveGapKind.MissingGenerations => "missing_generations",
        ReceiveGapKind.UnrecoverableSkippedKeys => "unrecoverable_skipped_keys",
        ReceiveGapKind.ForwardSkipExceeded => "forward_skip_exceeded",
        ReceiveGapKind.SkippedKeyBudgetExhausted => "skipped_key_budget_exhausted",
        ReceiveGapKind.GenerationExhausted => "generation_exhausted",
        ReceiveGapKind.ExpiredPreviousEpoch => "expired_previous_epoch",
        ReceiveGapKind.UnavailableEpoch => "unavailable_epoch",
        ReceiveGapKind.CorruptPreviousEpoch => "corrupt_previous_epoch",
        ReceiveGapKind.HandshakeGap => "handshake_gap",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static ReceiveGapKind ParseGapKind(string value) => value switch
    {
        "missing_generations" => ReceiveGapKind.MissingGenerations,
        "unrecoverable_skipped_keys" => ReceiveGapKind.UnrecoverableSkippedKeys,
        "forward_skip_exceeded" => ReceiveGapKind.ForwardSkipExceeded,
        "skipped_key_budget_exhausted" => ReceiveGapKind.SkippedKeyBudgetExhausted,
        "generation_exhausted" => ReceiveGapKind.GenerationExhausted,
        "expired_previous_epoch" => ReceiveGapKind.ExpiredPreviousEpoch,
        "unavailable_epoch" => ReceiveGapKind.UnavailableEpoch,
        "corrupt_previous_epoch" => ReceiveGapKind.CorruptPreviousEpoch,
        "handshake_gap" => ReceiveGapKind.HandshakeGap,
        _ => throw new InvalidDataException($"Unknown receive gap kind '{value}'.")
    };
}
