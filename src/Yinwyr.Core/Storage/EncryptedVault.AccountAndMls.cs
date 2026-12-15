using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    public const int MaxSavedKeysGlobal = 4096;

    public void SaveInitialAccount(StoredAccountState account, IReadOnlyList<byte[]> initialControlLog, ControlChainState chain)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM account_meta;";
            del.ExecuteNonQuery();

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
        });
    }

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

    public void AdvanceHighWaterFloors(ulong recoveryGen, ulong seq, ulong deletionFloor, long witnessTimestamp, byte[] headDigest)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT hw_recovery_gen, hw_sequence, hw_deletion_floor, hw_witness_ts FROM account_meta WHERE id = 1;";
            using var r = check.ExecuteReader();
            if (!r.Read()) throw new InvalidOperationException("Account not initialized.");
            ulong curGen = (ulong)Convert.ToInt64(r[0]);
            ulong curSeq = (ulong)Convert.ToInt64(r[1]);
            ulong curFloor = (ulong)Convert.ToInt64(r[2]);
            long curTs = Convert.ToInt64(r[3]);
            r.Close();

            if (recoveryGen < curGen || (recoveryGen == curGen && seq < curSeq))
                throw new InvalidDataException("Control high-water mark regression rejected.");
            if (deletionFloor < curFloor)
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
        string gidHex = Convert.ToHexString(session.GroupContext.GroupId);
        byte[] blob = session.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO mls_groups(group_id_hex, epoch, state_blob, sent_since_update, last_update_at, updated_at)
                    VALUES($gid, $ep, $blob, $sent, $upd, $now)
                    ON CONFLICT(group_id_hex) DO UPDATE SET
                        epoch = excluded.epoch,
                        state_blob = excluded.state_blob,
                        sent_since_update = CASE WHEN $reset = 1 THEN 0 ELSE mls_groups.sent_since_update + $sent END,
                        last_update_at = CASE WHEN $reset = 1 THEN $now ELSE mls_groups.last_update_at END,
                        updated_at = excluded.updated_at;
                    """;
                cmd.Parameters.AddWithValue("$gid", gidHex);
                cmd.Parameters.AddWithValue("$ep", (long)session.GroupContext.Epoch);
                cmd.Parameters.AddWithValue("$blob", blob);
                cmd.Parameters.AddWithValue("$sent", sentDelta);
                cmd.Parameters.AddWithValue("$upd", nowUnixSeconds);
                cmd.Parameters.AddWithValue("$now", nowUnixSeconds);
                cmd.Parameters.AddWithValue("$reset", resetUpdateCounter ? 1 : 0);
                cmd.ExecuteNonQuery();
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(blob);
        }
    }

    public MlsGroupSession? LoadMlsGroupSession(ReadOnlySpan<byte> groupId)
    {
        string gidHex = Convert.ToHexString(groupId);
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT state_blob FROM mls_groups WHERE group_id_hex = $gid;";
            cmd.Parameters.AddWithValue("$gid", gidHex);
            object? obj = cmd.ExecuteScalar();
            if (obj is not byte[] blob) return null;
            try { return MlsGroupSession.ImportSnapshot(blob); }
            finally { CryptographicOperations.ZeroMemory(blob); }
        });
    }

    public void EraseEntireLocalVaultData()
    {
        Dispose();
        if (File.Exists(dbPath))
            File.Delete(dbPath);
        if (File.Exists(dbPath + "-journal"))
            File.Delete(dbPath + "-journal");
    }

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
                VALUES($id, $lbl, $sp, $mp, $ap, $at, 0, 0);
                """;
            ins.Parameters.AddWithValue("$id", d.DeviceId);
            ins.Parameters.AddWithValue("$lbl", d.Label);
            ins.Parameters.AddWithValue("$sp", d.ServiceP256PublicKey);
            ins.Parameters.AddWithValue("$mp", d.MlsSigningMlDsa44PublicKey);
            ins.Parameters.AddWithValue("$ap", d.ArchiveWriterMlDsa44PublicKey);
            ins.Parameters.AddWithValue("$at", d.AddedAtUnixSeconds);
            ins.ExecuteNonQuery();
        }
    }
}
