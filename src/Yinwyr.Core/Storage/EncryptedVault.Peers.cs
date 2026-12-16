using System.Security.Cryptography;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Storage;

internal sealed record PeerCheckpoint(ulong RecoveryGeneration,ulong Sequence,ulong DeletionFloor,long WitnessTimestamp);

public sealed partial class EncryptedVault
{
    internal PeerCheckpoint? ReadPeerCheckpoint(byte[] accountId)=>RunRead(conn=>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT recovery_generation,sequence,deletion_floor,witness_timestamp FROM peer_authority WHERE account_id=$id;";
        cmd.Parameters.AddWithValue("$id",accountId);
        using var r=cmd.ExecuteReader();
        return r.Read()?new PeerCheckpoint(checked((ulong)r.GetInt64(0)),checked((ulong)r.GetInt64(1)),
            checked((ulong)r.GetInt64(2)),r.GetInt64(3)):null;
    });

    internal bool SaveWitnessedPeerDirectory(byte[] expectedFingerprint,IReadOnlyList<byte[]> log,
        FreshnessDecision proof,long now,bool allowNewPin)
    {
        if (expectedFingerprint.Length!=32 || log.Count is <1 or >MaxControlRecords ||
            log.Any(r=>r.Length is <1 or >MaxControlRecordBytes) || log.Sum(r=>(long)r.Length)>MaxControlLogBytes)
            throw new InvalidDataException("Invalid peer directory.");
        var chain=ControlChainState.ReplayLog(log);
        byte[] root=RecoveryKeyCodec.ComputeRootFingerprint(chain.RecoveryPublicKey);
        if(!CryptographicOperations.FixedTimeEquals(root,expectedFingerprint) || !proof.IsCurrentFor(chain,now))
            throw new CryptographicException("Peer identity or fresh witness proof does not match.");
        return RunWriteTransaction((conn,tx)=>
        {
            using var own=conn.CreateCommand();
            own.Transaction=tx;
            own.CommandText="SELECT account_id FROM account_meta WHERE id=1;";
            if(own.ExecuteScalar() is not byte[] ownId || ownId.AsSpan().SequenceEqual(chain.AccountId))
                throw new InvalidOperationException("Cannot pin this account as a contact.");
            using var contact=conn.CreateCommand();
            contact.Transaction=tx;
            contact.CommandText="SELECT recovery_pub,trust_state FROM contacts WHERE account_id=$id;";
            contact.Parameters.AddWithValue("$id",chain.AccountId);
            using var row=contact.ExecuteReader();
            bool existing=row.Read();
            var trust=existing?(FriendTrustState)row.GetInt64(1):FriendTrustState.Verified;
            if(existing && (!((byte[])row[0]).AsSpan().SequenceEqual(chain.RecoveryPublicKey) ||
                (trust!=FriendTrustState.Verified && !(allowNewPin && trust==FriendTrustState.IdentityChanged))))
                throw new CryptographicException("Contact requires explicit identity resolution.");
            if(!existing && !allowNewPin) throw new InvalidOperationException("Contact has not been independently verified.");
            row.Close();
            if(!existing)
            {
                using var insert=conn.CreateCommand();
                insert.Transaction=tx;
                insert.CommandText="""
                    INSERT INTO contacts(account_id,recovery_pub,handle,display_name,trust_state,inbox_write_cap,
                        inbox_read_cap,fingerprint,added_note,is_friend,updated_at)
                    VALUES($id,$root,$handle,$handle,$verified,NULL,NULL,$fp,NULL,1,$now);
                    """;
                insert.Parameters.AddWithValue("$id",chain.AccountId);
                insert.Parameters.AddWithValue("$root",chain.RecoveryPublicKey);
                insert.Parameters.AddWithValue("$handle",chain.Handle);
                insert.Parameters.AddWithValue("$verified",(int)FriendTrustState.Verified);
                insert.Parameters.AddWithValue("$fp",RecoveryKeyCodec.FormatFingerprintGroups(root));
                insert.Parameters.AddWithValue("$now",now);
                insert.ExecuteNonQuery();
            }
            using var prior=conn.CreateCommand();
            prior.Transaction=tx;
            prior.CommandText="SELECT head_digest,recovery_generation,sequence,deletion_floor,witness_timestamp FROM peer_authority WHERE account_id=$id;";
            prior.Parameters.AddWithValue("$id",chain.AccountId);
            using var checkpoint=prior.ExecuteReader();
            byte[]? oldHead=null;
            bool reset=false;
            if(checkpoint.Read())
            {
                oldHead=(byte[])checkpoint[0];
                ulong generation=checked((ulong)checkpoint.GetInt64(1)),sequence=checked((ulong)checkpoint.GetInt64(2));
                reset=chain.RecoveryGeneration>generation;
                if(chain.RecoveryGeneration<generation || (chain.RecoveryGeneration==generation && chain.Sequence<sequence) ||
                    chain.DeletionFloor<checked((ulong)checkpoint.GetInt64(3)) || proof.WitnessTimestamp<checkpoint.GetInt64(4))
                    throw new InvalidDataException("Peer authority rollback rejected.");
            }
            checkpoint.Close();
            using var prefix=conn.CreateCommand();
            prefix.Transaction=tx;
            prefix.CommandText="SELECT record FROM peer_control_log WHERE account_id=$id ORDER BY position;";
            prefix.Parameters.AddWithValue("$id",chain.AccountId);
            using var records=prefix.ExecuteReader();
            int position=0;
            while(records.Read())
            {
                if(position>=log.Count || !((byte[])records[0]).AsSpan().SequenceEqual(log[position++]))
                    throw new InvalidDataException("Peer control log conflicts with its durable prefix.");
            }
            records.Close();
            if(oldHead is not null && (position==0 || !ControlRecordCodec.DigestOfRecord(log[position-1]).AsSpan().SequenceEqual(oldHead)))
                throw new InvalidDataException("Stored peer checkpoint is inconsistent.");
            if(reset)
            {
                using var affected=conn.CreateCommand();affected.Transaction=tx;
                affected.CommandText="SELECT DISTINCT o.event_id FROM outbox_attempts o JOIN conversations c ON hex(o.group_id)=c.group_id_hex WHERE c.peer_account_id=$id AND o.status IN ('Sealed','Queued','WaitingProof','Uncertain');";
                affected.Parameters.AddWithValue("$id",chain.AccountId);
                var eventIds=new List<string>();
                using(var events=affected.ExecuteReader())while(events.Read())eventIds.Add(events.GetString(0));
                using var invalidate=conn.CreateCommand();
                invalidate.Transaction=tx;
                invalidate.CommandText="""
                    UPDATE contacts SET trust_state=$changed WHERE account_id=$id;
                    UPDATE outbox_attempts SET status=CASE WHEN status='Uncertain' THEN 'ExpiredUncertain' ELSE 'Expired' END
                      WHERE hex(group_id) IN (SELECT group_id_hex FROM conversations WHERE peer_account_id=$id)
                        AND status IN ('Sealed','Queued','WaitingProof','Uncertain');
                    DELETE FROM received_mailbox_capabilities WHERE peer_account_id=$id;
                    DELETE FROM direct_setup WHERE peer_account_id=$id;
                    DELETE FROM ordered_group_welcomes WHERE group_id_hex IN (SELECT group_id_hex FROM conversations WHERE peer_account_id=$id);
                    DELETE FROM pending_group_advances WHERE group_id_hex IN (SELECT group_id_hex FROM conversations WHERE peer_account_id=$id);
                    DELETE FROM mls_groups WHERE group_id_hex IN (SELECT group_id_hex FROM conversations WHERE peer_account_id=$id);
                    UPDATE conversations SET is_archived=1,is_pinned=0 WHERE peer_account_id=$id;
                    """;
                invalidate.Parameters.AddWithValue("$id",chain.AccountId);
                invalidate.Parameters.AddWithValue("$changed",(int)FriendTrustState.IdentityChanged);
                invalidate.ExecuteNonQuery();
                foreach(var eventId in eventIds)RecomputeEventDeliveryStateInternal(conn,tx,eventId);
            }
            else if(allowNewPin && trust==FriendTrustState.IdentityChanged)
            {
                using var reverify=conn.CreateCommand();reverify.Transaction=tx;
                reverify.CommandText="UPDATE contacts SET trust_state=$verified WHERE account_id=$id;";
                reverify.Parameters.AddWithValue("$id",chain.AccountId);
                reverify.Parameters.AddWithValue("$verified",(int)FriendTrustState.Verified);
                reverify.ExecuteNonQuery();
            }
            using var update=conn.CreateCommand();
            update.Transaction=tx;
            update.CommandText="""
                INSERT INTO peer_authority VALUES($id,$head,$gen,$seq,$floor,$ts)
                ON CONFLICT(account_id) DO UPDATE SET head_digest=excluded.head_digest,recovery_generation=excluded.recovery_generation,
                    sequence=excluded.sequence,deletion_floor=excluded.deletion_floor,witness_timestamp=excluded.witness_timestamp;
                UPDATE contacts SET handle=$handle,updated_at=$now WHERE account_id=$id;
                """;
            update.Parameters.AddWithValue("$id",chain.AccountId);
            update.Parameters.AddWithValue("$head",chain.HeadDigest);
            update.Parameters.AddWithValue("$gen",checked((long)chain.RecoveryGeneration));
            update.Parameters.AddWithValue("$seq",checked((long)chain.Sequence));
            update.Parameters.AddWithValue("$floor",checked((long)chain.DeletionFloor));
            update.Parameters.AddWithValue("$ts",proof.WitnessTimestamp);
            update.Parameters.AddWithValue("$handle",chain.Handle);
            update.Parameters.AddWithValue("$now",now);
            update.ExecuteNonQuery();
            for(int i=position;i<log.Count;i++)
            {
                using var append=conn.CreateCommand();
                append.Transaction=tx;
                append.CommandText="INSERT INTO peer_control_log VALUES($id,$position,$record);";
                append.Parameters.AddWithValue("$id",chain.AccountId);
                append.Parameters.AddWithValue("$position",i);
                append.Parameters.AddWithValue("$record",log[i]);
                append.ExecuteNonQuery();
            }
            return !reset;
        });
    }
}
