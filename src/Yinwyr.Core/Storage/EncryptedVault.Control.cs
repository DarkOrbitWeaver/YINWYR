using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Storage;

internal sealed record DirectoryCheckpoint(byte[] AccountId, byte[] DeviceId, byte[] HeadDigest,
    ulong Generation, ulong Sequence, ulong DeletionFloor, long WitnessTimestamp, bool Unavailable);

public sealed partial class EncryptedVault
{
    public const int MaxControlRecords = 2048;
    public const int MaxControlRecordBytes = 131072;
    public const int MaxControlLogBytes = 4 * 1024 * 1024;

    internal DirectoryCheckpoint ReadDirectoryCheckpoint() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT account_id, own_device_id, head_digest, hw_recovery_gen, hw_sequence,
                   MAX(hw_deletion_floor, COALESCE((SELECT MAX(deletion_floor) FROM sync_state WHERE account_id=account_meta.account_id),0)),
                   hw_witness_ts, is_retired, is_frozen FROM account_meta WHERE id=1;
            """;
        using var r = cmd.ExecuteReader();
        if (!r.Read()) throw new InvalidOperationException("Account not initialized.");
        return new DirectoryCheckpoint((byte[])r[0], (byte[])r[1], (byte[])r[2], checked((ulong)r.GetInt64(3)),
            checked((ulong)r.GetInt64(4)), checked((ulong)r.GetInt64(5)), r.GetInt64(6), r.GetInt64(7) != 0 || r.GetInt64(8) != 0);
    });

    internal byte[]? LoadPendingRevocation(byte[] deviceId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT signed_record FROM pending_revocations WHERE device_id=$id;";
        cmd.Parameters.AddWithValue("$id", deviceId);
        return cmd.ExecuteScalar() as byte[];
    });

    internal void SavePendingRevocation(byte[] deviceId, byte[] record) => RunWriteTransaction((conn, tx) =>
    {
        if (deviceId.Length != 16 || record.Length is < 1 or > MaxControlRecordBytes)
            throw new InvalidDataException("Invalid pending revocation.");
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT INTO pending_revocations(device_id,signed_record) VALUES($id,$record);";
        cmd.Parameters.AddWithValue("$id", deviceId);
        cmd.Parameters.AddWithValue("$record", record);
        cmd.ExecuteNonQuery();
        _ = IsAccountUnavailable(conn, tx, out long hwTs);
        DeleteAllPreviousReceiveInternal(conn, tx, Math.Max(0, hwTs));
    });

    internal void DiscardPendingRevocation(byte[] deviceId) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM pending_revocations WHERE device_id=$id;";
        cmd.Parameters.AddWithValue("$id", deviceId);
        cmd.ExecuteNonQuery();
    });

    public IReadOnlyList<byte[]> LoadControlLog() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT cose_bytes FROM control_log ORDER BY recovery_gen, sequence;";
        using var reader = cmd.ExecuteReader();
        var records = new List<byte[]>();
        long total = 0;
        while (reader.Read())
        {
            byte[] record = (byte[])reader[0];
            total += record.Length;
            if (total > MaxControlLogBytes || records.Count >= MaxControlRecords || record.Length is < 1 or > MaxControlRecordBytes)
                throw new InvalidDataException("Control log exceeds its bounds.");
            records.Add(record);
        }
        return records;
    });

    // A server response is never authoritative by itself. Append only a verified,
    // witnessed extension of the exact durable log, in one local transaction.
    public void ApplyWitnessedControlLog(IReadOnlyList<byte[]> suppliedLog, FreshnessDecision proof, long now)
    {
        if (suppliedLog.Count is < 1 or > MaxControlRecords ||
            suppliedLog.Any(r => r.Length is < 1 or > MaxControlRecordBytes) ||
            suppliedLog.Sum(r => (long)r.Length) > MaxControlLogBytes)
            throw new InvalidDataException("Invalid control log bounds.");
        byte[][] log = suppliedLog.Select(r => r.ToArray()).ToArray();
        var chain = ControlChainState.ReplayLog(log);
        if (!proof.ConfirmsControlHead(chain, now))
            throw new InvalidDataException("A fresh witness must confirm this exact control head.");

        RunWriteTransaction((conn, tx) =>
        {
            using var read = conn.CreateCommand();
            read.Transaction = tx;
            read.CommandText = """
                SELECT account_id, own_device_id, head_digest, hw_recovery_gen, hw_sequence,
                       hw_deletion_floor, hw_witness_ts, is_retired, is_frozen, mls_sig_pub
                FROM account_meta WHERE id=1;
                """;
            using var reader = read.ExecuteReader();
            if (!reader.Read()) throw new InvalidOperationException("Account not initialized.");
            byte[] account = (byte[])reader[0], device = (byte[])reader[1], oldHead = (byte[])reader[2];
            ulong oldGen = checked((ulong)reader.GetInt64(3)), oldSeq = checked((ulong)reader.GetInt64(4));
            ulong oldFloor = checked((ulong)reader.GetInt64(5));
            long oldTs = reader.GetInt64(6);
            byte[] ownMlsPub = (byte[])reader[9];
            if (reader.GetInt64(7) != 0 || reader.GetInt64(8) != 0 ||
                !account.AsSpan().SequenceEqual(chain.AccountId))
                throw new InvalidDataException("Account is unavailable or does not match the log.");
            reader.Close();
            using var localFloor = conn.CreateCommand();
            localFloor.Transaction = tx;
            localFloor.CommandText = "SELECT COALESCE(MAX(deletion_floor),0) FROM sync_state WHERE account_id=$id;";
            localFloor.Parameters.AddWithValue("$id", account);
            oldFloor = Math.Max(oldFloor, checked((ulong)Convert.ToInt64(localFloor.ExecuteScalar())));
            if (chain.RecoveryGeneration < oldGen ||
                (chain.RecoveryGeneration == oldGen && chain.Sequence < oldSeq) ||
                chain.DeletionFloor < oldFloor || proof.WitnessTimestamp < oldTs)
                throw new InvalidDataException("Control rollback rejected.");

            using var prior = conn.CreateCommand();
            prior.Transaction = tx;
            prior.CommandText = "SELECT cose_bytes FROM control_log ORDER BY recovery_gen, sequence;";
            using var rows = prior.ExecuteReader();
            int prefix = 0;
            while (rows.Read())
            {
                if (prefix >= log.Length || !((byte[])rows[0]).AsSpan().SequenceEqual(log[prefix++]))
                    throw new InvalidDataException("Control log does not extend the durable prefix.");
            }
            rows.Close();
            if (prefix == 0 || !ControlRecordCodec.DigestOfRecord(log[prefix - 1]).AsSpan().SequenceEqual(oldHead))
                throw new InvalidDataException("Durable control head does not match its log.");
            var oldChain = ControlChainState.ReplayLog(log[..prefix]);
            bool authorityChanged = !oldChain.AdminPublicKey.AsSpan().SequenceEqual(chain.AdminPublicKey);
            bool reset = chain.RecoveryGeneration > oldGen;
            bool revoked = reset || chain.IsRetired || !chain.IsAuthorizedMlsLeaf(ownMlsPub, device);
            bool anyDeviceRemoved = oldChain.ActiveDevices.Any(
                d => !chain.IsAuthorizedMlsLeaf(d.MlsSigningMlDsa44PublicKey, d.DeviceId));

            for (int i = prefix; i < log.Length; i++)
            {
                if (!Encoding.CoseControl.TryExtractUnverifiedPayload(log[i], out _, out _, out byte[] raw, out _) ||
                    !ControlRecordCodec.TryDecodePayload(raw, out var p))
                    throw new InvalidDataException("Invalid control record.");
                using var insert = conn.CreateCommand();
                insert.Transaction = tx;
                insert.CommandText = "INSERT INTO control_log(recovery_gen, sequence, digest, cose_bytes) VALUES($g,$s,$d,$b);";
                insert.Parameters.AddWithValue("$g", checked((long)p.RecoveryGeneration));
                insert.Parameters.AddWithValue("$s", checked((long)p.Sequence));
                insert.Parameters.AddWithValue("$d", ControlRecordCodec.DigestOfRecord(log[i]));
                insert.Parameters.AddWithValue("$b", log[i]);
                insert.ExecuteNonQuery();
            }

            using var update = conn.CreateCommand();
            update.Transaction = tx;
            update.CommandText = """
                UPDATE account_meta SET handle=$handle, head_digest=$head,
                    hw_recovery_gen=$gen, hw_sequence=$seq, hw_deletion_floor=$floor, hw_witness_ts=$ts,
                    is_retired=$retired, is_approving_device=CASE WHEN $clear=1 THEN 0 ELSE is_approving_device END,
                    wrapped_admin_priv=CASE WHEN $clear=1 THEN NULL ELSE wrapped_admin_priv END
                WHERE id=1;
                """;
            update.Parameters.AddWithValue("$handle", chain.Handle);
            update.Parameters.AddWithValue("$head", chain.HeadDigest);
            update.Parameters.AddWithValue("$gen", checked((long)chain.RecoveryGeneration));
            update.Parameters.AddWithValue("$seq", checked((long)chain.Sequence));
            update.Parameters.AddWithValue("$floor", checked((long)chain.DeletionFloor));
            update.Parameters.AddWithValue("$ts", proof.WitnessTimestamp);
            update.Parameters.AddWithValue("$retired", revoked ? 1 : 0);
            update.Parameters.AddWithValue("$clear", revoked || authorityChanged ? 1 : 0);
            update.ExecuteNonQuery();
            SyncDevicesFromChain(conn, tx, chain);
            if (revoked || anyDeviceRemoved)
                DeleteAllPreviousReceiveInternal(conn, tx, Math.Max(now, proof.WitnessTimestamp));
            else
                PurgeExpiredPreviousReceiveStatesInternal(conn, tx, Math.Max(now, proof.WitnessTimestamp), observeLocalNow: now);
            if (revoked)
            {
                using var signOut = conn.CreateCommand();
                signOut.Transaction = tx;
                signOut.CommandText = "UPDATE account_enrollment SET stay_signed_in=0 WHERE id=1;";
                signOut.ExecuteNonQuery();
            }
        });
    }
}
