using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    public const int MaxSavedKeysGlobal = 4096;

    public void SaveInitialAccount(StoredAccountState account, IReadOnlyList<byte[]> initialControlLog, ControlChainState chain) =>
        SaveInitialAccountCore(account, initialControlLog, chain, null);

    private void SaveInitialAccountCore(StoredAccountState account, IReadOnlyList<byte[]> initialControlLog,
        ControlChainState chain, StoredEnrollment? enrollment,
        PendingDeviceLink? pendingLink = null, byte[]? admissionDigest = null, byte[]? packageBytes = null)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using (var pending = conn.CreateCommand())
            {
                pending.Transaction = tx;
                pending.CommandText = "SELECT request_bytes, approval_return FROM pending_link WHERE id=1;";
                using var reader = pending.ExecuteReader();
                bool exists = reader.Read();
                if (pendingLink is null ? exists : !exists ||
                    !((byte[])reader[0]).AsSpan().SequenceEqual(pendingLink.Request) ||
                    reader.IsDBNull(1) || pendingLink.ApprovalReturn is null ||
                    !((byte[])reader[1]).AsSpan().SequenceEqual(pendingLink.ApprovalReturn))
                    throw new InvalidOperationException("Pending device link conflicts with account creation.");
            }
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO account_meta (
                    id, account_id, handle, display_name, own_device_id, is_approving_device,
                    service_p256_priv, service_p256_pub, mls_sig_priv, mls_sig_pub,
                    archive_writer_priv, archive_writer_pub, wrapped_admin_priv,
                    head_digest, hw_recovery_gen, hw_sequence, hw_deletion_floor, hw_witness_ts,
                    is_retired, is_frozen
                ) VALUES (
                    1, $aid, $handle, $dname, $devId, $isAdmin,
                    $spPriv, $spPub, $mlsPriv, $mlsPub,
                    $archPriv, $archPub, $wrapAdmin,
                    $head, $hwGen, $hwSeq, $hwFloor, $hwTs,
                    $retired, $frozen
                );
                """;
            cmd.Parameters.AddWithValue("$aid", account.AccountId);
            cmd.Parameters.AddWithValue("$handle", account.Handle);
            cmd.Parameters.AddWithValue("$dname", account.DisplayName);
            cmd.Parameters.AddWithValue("$devId", account.OwnDeviceId);
            cmd.Parameters.AddWithValue("$isAdmin", account.IsApprovingDevice ? 1 : 0);
            cmd.Parameters.AddWithValue("$spPriv", account.ServiceP256PrivateKey);
            cmd.Parameters.AddWithValue("$spPub", account.ServiceP256PublicKey);
            cmd.Parameters.AddWithValue("$mlsPriv", account.MlsSigningPrivateSeed);
            cmd.Parameters.AddWithValue("$mlsPub", account.MlsSigningPublicKey);
            cmd.Parameters.AddWithValue("$archPriv", account.ArchiveWriterPrivateSeed);
            cmd.Parameters.AddWithValue("$archPub", account.ArchiveWriterPublicKey);
            cmd.Parameters.AddWithValue("$wrapAdmin", (object?)account.WrappedAdminPrivateSeed ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$head", account.ControlChainHeadDigest);
            cmd.Parameters.AddWithValue("$hwGen", (long)account.HighWaterRecoveryGeneration);
            cmd.Parameters.AddWithValue("$hwSeq", (long)account.HighWaterSequence);
            cmd.Parameters.AddWithValue("$hwFloor", (long)account.HighWaterDeletionFloor);
            cmd.Parameters.AddWithValue("$hwTs", account.HighWaterWitnessTimestamp);
            cmd.Parameters.AddWithValue("$retired", account.IsRetired ? 1 : 0);
            cmd.Parameters.AddWithValue("$frozen", account.IsFrozenEquivocation ? 1 : 0);
            cmd.ExecuteNonQuery();

            foreach (byte[] coseBytes in initialControlLog)
            {
                if (!Encoding.CoseControl.TryExtractUnverifiedPayload(coseBytes, out _, out _, out byte[] raw, out _) ||
                    !ControlRecordCodec.TryDecodePayload(raw, out var p))
                    throw new InvalidDataException("Invalid control record.");
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = "INSERT OR IGNORE INTO control_log(recovery_gen, sequence, digest, cose_bytes) VALUES($g, $s, $d, $b);";
                ins.Parameters.AddWithValue("$g", (long)p.RecoveryGeneration);
                ins.Parameters.AddWithValue("$s", (long)p.Sequence);
                ins.Parameters.AddWithValue("$d", ControlRecordCodec.DigestOfRecord(coseBytes));
                ins.Parameters.AddWithValue("$b", coseBytes);
                ins.ExecuteNonQuery();
            }

            SyncDevicesFromChain(conn, tx, chain);
            if (enrollment is not null)
            {
                using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO account_enrollment
                        (id, service_origin, credential_id, password_salt, password_iterations, inbox_write_capability, is_confirmed, stay_signed_in)
                    VALUES(1, $origin, X'', $salt, $iterations, $cap, 0, 1);
                    """;
                ins.Parameters.AddWithValue("$origin", enrollment.ServiceOrigin);
                ins.Parameters.AddWithValue("$salt", enrollment.PasswordSalt);
                ins.Parameters.AddWithValue("$iterations", enrollment.PasswordIterations);
                ins.Parameters.AddWithValue("$cap", enrollment.InboxWriteCapability);
                ins.ExecuteNonQuery();
            }
            if (pendingLink is not null)
            {
                if (enrollment is null || admissionDigest is not { Length:48 } || packageBytes is null)
                    throw new InvalidDataException("Missing linked enrollment proof.");
                using var link = conn.CreateCommand();
                link.Transaction = tx;
                link.CommandText = """
                    INSERT INTO linked_enrollment VALUES(1,$digest,$package,$init,$leaf);
                    DELETE FROM pending_link WHERE id=1;
                    """;
                link.Parameters.AddWithValue("$digest",admissionDigest);
                link.Parameters.AddWithValue("$package",packageBytes);
                link.Parameters.AddWithValue("$init",pendingLink.PackageInitPrivate);
                link.Parameters.AddWithValue("$leaf",pendingLink.PackageLeafPrivate);
                link.ExecuteNonQuery();
            }
        });
    }

    public string? ReadAccountHandle() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT handle FROM account_meta WHERE id=1;";
        return cmd.ExecuteScalar() as string;
    });

    public (string Handle, string DisplayName, IReadOnlyList<DeviceEntry> Devices) ReadAccountSummary() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT handle,display_name,own_device_id FROM account_meta WHERE id=1;";
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Account unavailable.");
        string handle = reader.GetString(0);
        string name = reader.GetString(1);
        byte[] device = reader.GetFieldValue<byte[]>(2);
        reader.Close();
        return (handle, name, (IReadOnlyList<DeviceEntry>)ReadDeviceEntries(conn, device));
    });

    internal string? ReadAccountDisplayName() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT display_name FROM account_meta WHERE id=1;";
        return cmd.ExecuteScalar() as string;
    });

    public bool HasAccount() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM account_meta WHERE id=1);";
        return Convert.ToInt32(cmd.ExecuteScalar()) == 1;
    });

    public StoredAccountState? LoadAccountState()
    {
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM account_meta WHERE id = 1;";
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;

            return new StoredAccountState(
                (byte[])r["account_id"],
                (string)r["handle"],
                (string)r["display_name"],
                (byte[])r["own_device_id"],
                Convert.ToInt32(r["is_approving_device"]) != 0,
                (byte[])r["service_p256_priv"],
                (byte[])r["service_p256_pub"],
                (byte[])r["mls_sig_priv"],
                (byte[])r["mls_sig_pub"],
                (byte[])r["archive_writer_priv"],
                (byte[])r["archive_writer_pub"],
                r["wrapped_admin_priv"] == DBNull.Value ? null : (byte[])r["wrapped_admin_priv"],
                (byte[])r["head_digest"],
                (ulong)Convert.ToInt64(r["hw_recovery_gen"]),
                (ulong)Convert.ToInt64(r["hw_sequence"]),
                (ulong)Convert.ToInt64(r["hw_deletion_floor"]),
                Convert.ToInt64(r["hw_witness_ts"]),
                Convert.ToInt32(r["is_retired"]) != 0,
                Convert.ToInt32(r["is_frozen"]) != 0);
        });
    }

    internal void AdvanceHighWaterFloors(ulong recoveryGen, ulong seq, ulong deletionFloor, long witnessTimestamp, byte[] headDigest)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT hw_recovery_gen, hw_sequence, hw_deletion_floor, hw_witness_ts, head_digest FROM account_meta WHERE id = 1;";
            using var r = check.ExecuteReader();
            if (!r.Read()) throw new InvalidOperationException("Account not initialized.");
            ulong curGen = (ulong)Convert.ToInt64(r[0]);
            ulong curSeq = (ulong)Convert.ToInt64(r[1]);
            ulong curFloor = (ulong)Convert.ToInt64(r[2]);
            long curTs = Convert.ToInt64(r[3]);
            byte[] curHead = (byte[])r[4];
            r.Close();
            if (headDigest.Length != 48 || !curHead.AsSpan().SequenceEqual(headDigest) ||
                recoveryGen != curGen || seq != curSeq || deletionFloor != curFloor)
                throw new InvalidDataException("A witness checkpoint cannot replace the durable control log.");

            if (recoveryGen < curGen || (recoveryGen == curGen && seq < curSeq))
                throw new InvalidDataException("Control high-water mark regression rejected.");
            using var localFloor = conn.CreateCommand();
            localFloor.Transaction = tx;
            localFloor.CommandText = "SELECT COALESCE(MAX(deletion_floor),0) FROM sync_state WHERE account_id=(SELECT account_id FROM account_meta WHERE id=1);";
            if (deletionFloor < Math.Max(curFloor, checked((ulong)Convert.ToInt64(localFloor.ExecuteScalar()))))
                throw new InvalidDataException("Deletion floor regression rejected.");
            if (witnessTimestamp < curTs)
                throw new InvalidDataException("Witness timestamp regression rejected.");

            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE account_meta
                SET hw_recovery_gen = $g, hw_sequence = $s, hw_deletion_floor = $f, hw_witness_ts = $t, head_digest = $h
                WHERE id = 1;
                """;
            upd.Parameters.AddWithValue("$g", (long)recoveryGen);
            upd.Parameters.AddWithValue("$s", (long)seq);
            upd.Parameters.AddWithValue("$f", (long)deletionFloor);
            upd.Parameters.AddWithValue("$t", witnessTimestamp);
            upd.Parameters.AddWithValue("$h", headDigest);
            upd.ExecuteNonQuery();
            if (witnessTimestamp >= 0)
                PurgeExpiredPreviousReceiveStatesInternal(conn, tx, witnessTimestamp, observeLocalNow: null);
        });
    }

    public bool TryConsumeKeyPackageOnce(byte[] packageReference, long nowUnixSeconds)
    {
        string hex = Convert.ToHexString(packageReference);
        return RunWriteTransaction((conn, tx) =>
        {
            using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT COUNT(*) FROM consumed_key_packages WHERE ref_hex = $r;";
            check.Parameters.AddWithValue("$r", hex);
            if (Convert.ToInt64(check.ExecuteScalar()) > 0)
                return false;

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO consumed_key_packages(ref_hex, consumed_at) VALUES($r, $t);";
            ins.Parameters.AddWithValue("$r", hex);
            ins.Parameters.AddWithValue("$t", nowUnixSeconds);
            ins.ExecuteNonQuery();
            return true;
        });
    }

    public void SaveMlsGroupSession(MlsGroupSession session, long nowUnixSeconds, int sentDelta = 0, bool resetUpdateCounter = false)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentOutOfRangeException.ThrowIfNegative(nowUnixSeconds);
        string gidHex = Convert.ToHexString(session.GroupContext.GroupId);
        long newEpoch = checked((long)session.GroupContext.Epoch);
        int newActiveSaved = session.ActiveSavedReceiveKeyCount;
        byte[] contextDigest = SHA384.HashData(session.GroupContext.Encode());
        byte[] blob = session.ExportSnapshot();
        byte[]? prevBlob = session.PreviousReceiveChanged ? session.ExportPreviousReceiveState() : null;
        try
        {
            RunWriteTransaction((conn, tx) =>
            {
                PurgeExpiredPreviousReceiveStatesInternal(conn, tx, nowUnixSeconds, observeLocalNow: null);

                bool exists;
                long existingEpoch = -1;
                long existingSaved = 0;
                using (var read = conn.CreateCommand())
                {
                    read.Transaction = tx;
                    read.CommandText = "SELECT epoch, saved_key_count FROM mls_groups WHERE group_id_hex = $gid;";
                    read.Parameters.AddWithValue("$gid", gidHex);
                    using var r = read.ExecuteReader();
                    exists = r.Read();
                    if (exists)
                    {
                        existingEpoch = r.GetInt64(0);
                        existingSaved = r.GetInt64(1);
                    }
                }

                if (exists && newEpoch < existingEpoch)
                    throw new InvalidOperationException("MLS group epoch regression rejected.");

                if (exists && newEpoch == existingEpoch && session.PreviousReceiveChanged)
                {
                    PersistMlsSessionInTx(conn, tx, session, blob, prevBlob, sentDelta, nowUnixSeconds,
                        witnessFloorUnixSeconds: 0, expectedToken: null, requireNoPendingAdvance: false);
                    if (resetUpdateCounter)
                    {
                        using var reset = conn.CreateCommand();
                        reset.Transaction = tx;
                        reset.CommandText = "UPDATE mls_groups SET sent_since_update = 0, last_update_at = $now WHERE group_id_hex = $gid;";
                        reset.Parameters.AddWithValue("$now", nowUnixSeconds);
                        reset.Parameters.AddWithValue("$gid", gidHex);
                        reset.ExecuteNonQuery();
                    }
                    return;
                }

                if (session.PreviousReceiveChanged)
                    throw new InvalidOperationException("Previous receive state cannot be saved across a snapshot replacement.");

                int keptPrevSaved = 0;
                if (exists && newEpoch > existingEpoch)
                {
                    // Only CommitOrderedAdvance may capture previous-epoch receive state.
                    DeletePreviousReceiveForGroupInternal(conn, tx, gidHex, nowUnixSeconds, recordGap: true);
                    if (existingSaved > 0)
                        RecordDroppedSkippedKeysInTx(conn, tx, gidHex, existingEpoch, existingSaved, nowUnixSeconds);
                    ClearRejoinRequirementThroughEpochInTx(conn, tx, gidHex, existingEpoch, nowUnixSeconds);
                }
                else if (exists)
                {
                    using var prev = conn.CreateCommand();
                    prev.Transaction = tx;
                    prev.CommandText = "SELECT epoch, successor_digest, saved_key_count FROM mls_previous_epochs WHERE group_id_hex = $gid;";
                    prev.Parameters.AddWithValue("$gid", gidHex);
                    using var pr = prev.ExecuteReader();
                    if (pr.Read())
                    {
                        long pe = pr.GetInt64(0);
                        byte[] sd = (byte[])pr[1];
                        int ps = checked((int)pr.GetInt64(2));
                        pr.Close();
                        if (pe != newEpoch - 1 || !CryptographicOperations.FixedTimeEquals(sd, contextDigest))
                            DeletePreviousReceiveForGroupInternal(conn, tx, gidHex, nowUnixSeconds, recordGap: true);
                        else
                            keptPrevSaved = ps;
                    }
                }
                else if (session.HasPreviousReceiveState)
                {
                    throw new InvalidOperationException("Initial MLS group save cannot attach previous-epoch receive state.");
                }

                EnforceSavedKeyBudgetInternal(conn, tx, gidHex, newActiveSaved, keptPrevSaved);

                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO mls_groups(group_id_hex, epoch, state_blob, sent_since_update, last_update_at, updated_at, saved_key_count)
                    VALUES($gid, $ep, $blob, $sent, $upd, $now, $saved)
                    ON CONFLICT(group_id_hex) DO UPDATE SET
                        epoch = excluded.epoch,
                        state_blob = excluded.state_blob,
                        saved_key_count = excluded.saved_key_count,
                        sent_since_update = CASE WHEN $reset = 1 THEN 0 ELSE mls_groups.sent_since_update + $sent END,
                        last_update_at = CASE WHEN $reset = 1 THEN $now ELSE mls_groups.last_update_at END,
                        updated_at = MAX(mls_groups.updated_at, excluded.updated_at);
                    """;
                cmd.Parameters.AddWithValue("$gid", gidHex);
                cmd.Parameters.AddWithValue("$ep", newEpoch);
                cmd.Parameters.AddWithValue("$blob", blob);
                cmd.Parameters.AddWithValue("$sent", sentDelta);
                cmd.Parameters.AddWithValue("$upd", nowUnixSeconds);
                cmd.Parameters.AddWithValue("$now", nowUnixSeconds);
                cmd.Parameters.AddWithValue("$saved", newActiveSaved);
                cmd.Parameters.AddWithValue("$reset", resetUpdateCounter ? 1 : 0);
                cmd.ExecuteNonQuery();

                if (keptPrevSaved > 0 || (exists && newEpoch == existingEpoch))
                {
                    using var touch = conn.CreateCommand();
                    touch.Transaction = tx;
                    touch.CommandText = "UPDATE mls_previous_epochs SET last_seen_at = $now WHERE group_id_hex = $gid AND last_seen_at < $now;";
                    touch.Parameters.AddWithValue("$now", nowUnixSeconds);
                    touch.Parameters.AddWithValue("$gid", gidHex);
                    touch.ExecuteNonQuery();
                }
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
            if (prevBlob is not null) CryptographicOperations.ZeroMemory(prevBlob);
        }
    }

    public MlsGroupSession? LoadMlsGroupSession(ReadOnlySpan<byte> groupId) =>
        LoadMlsGroupSessionWithDigest(groupId)?.Session;

    private static void SyncDevicesFromChain(SqliteConnection conn, SqliteTransaction tx, ControlChainState chain)
    {
        using var del = conn.CreateCommand();
        del.Transaction = tx;
        del.CommandText = "DELETE FROM devices;";
        del.ExecuteNonQuery();

        foreach (var d in chain.ActiveDevices)
        {
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO devices(device_id, label, service_pub, mls_pub, archive_pub, added_at, is_approving, pending_removal)
                VALUES($id, $lbl, $sp, $mp, $ap, $at,
                    COALESCE((SELECT is_approving_device FROM account_meta WHERE id=1 AND own_device_id=$id),0), 0);
                """;
            ins.Parameters.AddWithValue("$id", d.DeviceId);
            ins.Parameters.AddWithValue("$lbl", d.Label);
            ins.Parameters.AddWithValue("$sp", d.ServiceP256PublicKey);
            ins.Parameters.AddWithValue("$mp", d.MlsSigningMlDsa44PublicKey);
            ins.Parameters.AddWithValue("$ap", d.ArchiveWriterMlDsa44PublicKey);
            ins.Parameters.AddWithValue("$at", d.AddedAtUnixSeconds);
            ins.ExecuteNonQuery();
        }
        PruneSiblingCapabilities(conn,tx);
    }
}
