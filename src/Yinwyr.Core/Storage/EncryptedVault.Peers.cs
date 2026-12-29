using System.Security.Cryptography;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Storage;

internal sealed record PeerCheckpoint(ulong RecoveryGeneration,ulong Sequence,ulong DeletionFloor,long WitnessTimestamp,byte[] HeadDigest);

public sealed partial class EncryptedVault
{
    internal PeerCheckpoint? ReadPeerCheckpoint(byte[] accountId)=>RunRead(conn=>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT recovery_generation,sequence,deletion_floor,witness_timestamp,head_digest FROM peer_authority WHERE account_id=$id;";
        cmd.Parameters.AddWithValue("$id",accountId);
        using var r=cmd.ExecuteReader();
        return r.Read()?new PeerCheckpoint(checked((ulong)r.GetInt64(0)),checked((ulong)r.GetInt64(1)),
            checked((ulong)r.GetInt64(2)),r.GetInt64(3),(byte[])r[4]):null;
    });

    internal IReadOnlyList<byte[]> LoadPeerControlLog(byte[] accountId)=>RunRead(conn=>{
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT record FROM peer_control_log WHERE account_id=$id ORDER BY position;";
        cmd.Parameters.AddWithValue("$id",accountId);
        using var r=cmd.ExecuteReader();
        var records=new List<byte[]>();
        while(r.Read()) records.Add((byte[])r[0]);
        return records;
    });

    // Marks a contact whose published safety code no longer matches the saved one. Sending stops
    // until the codes are compared again, which is the only state the chat can recover from.
    public void MarkContactIdentityChanged(byte[] accountId)=>RunWriteTransaction((conn,tx)=>
    {
        using var cmd=conn.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="UPDATE contacts SET trust_state=$changed WHERE account_id=$id AND trust_state<>$blocked;";
        cmd.Parameters.AddWithValue("$id",accountId);
        cmd.Parameters.AddWithValue("$changed",(int)FriendTrustState.IdentityChanged);
        cmd.Parameters.AddWithValue("$blocked",(int)FriendTrustState.Blocked);
        cmd.ExecuteNonQuery();
    });

    internal bool SaveWitnessedPeerDirectory(byte[] expectedFingerprint,IReadOnlyList<byte[]> log,
        FreshnessDecision proof,long now,bool allowNewPin,bool allowBlockedRefresh=false,bool newPersonPin=false)
    {
        if (expectedFingerprint.Length!=32 || log.Count is <1 or >MaxControlRecords ||
            log.Any(r=>r.Length is <1 or >MaxControlRecordBytes) || log.Sum(r=>(long)r.Length)>MaxControlLogBytes)
            throw new InvalidDataException("Invalid peer directory.");
        var chain=ControlChainState.ReplayLog(log);
        byte[] root=RecoveryKeyCodec.ComputeRootFingerprint(chain.RecoveryPublicKey);
        if(!CryptographicOperations.FixedTimeEquals(root,expectedFingerprint) || !proof.ConfirmsControlHead(chain,now))
            throw new CryptographicException("Peer identity or fresh witness proof does not match.");
        return RunWriteTransaction((conn,tx)=>
        {
            byte[] ownId;
            ulong ownGen;
            using(var own=conn.CreateCommand())
            {
                own.Transaction=tx;
                own.CommandText="SELECT account_id,hw_recovery_gen FROM account_meta WHERE id=1;";
                using var ownRow=own.ExecuteReader();
                if(!ownRow.Read())throw new InvalidOperationException("Cannot pin this account as a contact.");
                ownId=(byte[])ownRow[0];
                ownGen=checked((ulong)ownRow.GetInt64(1));
                if(ownId.AsSpan().SequenceEqual(chain.AccountId))
                    throw new InvalidOperationException("Cannot pin this account as a contact.");
            }
            using var contact=conn.CreateCommand();
            contact.Transaction=tx;
            contact.CommandText="SELECT recovery_pub,trust_state FROM contacts WHERE account_id=$id;";
            contact.Parameters.AddWithValue("$id",chain.AccountId);
            using var row=contact.ExecuteReader();
            bool existing=row.Read();
            var trust=existing?(FriendTrustState)row.GetInt64(1):FriendTrustState.Verified;
            bool refreshable=trust is FriendTrustState.Verified or FriendTrustState.Pinned ||
                (newPersonPin && trust==FriendTrustState.PendingVerification);
            // The saved safety code no longer describes the directory. Replacing it is allowed only
            // through an explicit comparison, which is what allowNewPin marks. Every other refresh
            // path leaves the contact alone instead of silently adopting a new identity.
            bool rootRotated=existing && !((byte[])row[0]).AsSpan().SequenceEqual(chain.RecoveryPublicKey);
            if(existing && ((rootRotated && !allowNewPin) ||
                (!refreshable && !(allowNewPin && (trust==FriendTrustState.IdentityChanged || rootRotated)) &&
                    !((allowNewPin || chain.IsRetired) && trust==FriendTrustState.IdentityChanged) &&
                    !(allowBlockedRefresh && trust==FriendTrustState.Blocked))))
                throw new CryptographicException("Contact requires explicit identity resolution.");
            if(!existing && chain.IsRetired)throw new CryptographicException("This contact's account has been closed.");
            if(!existing && !allowNewPin && !newPersonPin) throw new InvalidOperationException("Contact has not been independently verified.");
            row.Close();
            if(!existing)
            {
                using var insert=conn.CreateCommand();
                insert.Transaction=tx;
                insert.CommandText="""
                    INSERT INTO contacts(account_id,recovery_pub,handle,display_name,trust_state,inbox_write_cap,
                        inbox_read_cap,fingerprint,added_note,is_friend,is_new_person,updated_at)
                    VALUES($id,$root,$handle,$handle,$trust,NULL,NULL,$fp,NULL,$friend,$newperson,$now);
                    """;
                insert.Parameters.AddWithValue("$id",chain.AccountId);
                insert.Parameters.AddWithValue("$root",chain.RecoveryPublicKey);
                insert.Parameters.AddWithValue("$handle",chain.Handle);
                insert.Parameters.AddWithValue("$trust",newPersonPin?(int)FriendTrustState.Pinned:(int)FriendTrustState.Verified);
                insert.Parameters.AddWithValue("$friend",newPersonPin?0:1);
                insert.Parameters.AddWithValue("$newperson",newPersonPin?1:0);
                insert.Parameters.AddWithValue("$fp",RecoveryKeyCodec.FormatFingerprintGroups(root));
                insert.Parameters.AddWithValue("$now",now);
                insert.ExecuteNonQuery();
            }
            else if(newPersonPin && trust==FriendTrustState.PendingVerification)
            {
                // A first message pins a not-yet-verified contact without friending them.
                using var pin=conn.CreateCommand();
                pin.Transaction=tx;
                pin.CommandText="UPDATE contacts SET trust_state=$pinned,is_friend=0,is_new_person=1 WHERE account_id=$id;";
                pin.Parameters.AddWithValue("$id",chain.AccountId);
                pin.Parameters.AddWithValue("$pinned",(int)FriendTrustState.Pinned);
                pin.ExecuteNonQuery();
            }
            else if(allowNewPin)
            {
                // The person compared safety codes. That says who this is, not whether they are a friend.
                using var restore=conn.CreateCommand();
                restore.Transaction=tx;
                restore.CommandText="""
                    UPDATE contacts SET
                        trust_state=CASE WHEN trust_state=$pinned THEN $verified ELSE trust_state END,
                        is_new_person=CASE WHEN trust_state=$pinned THEN 0 ELSE is_new_person END
                    WHERE account_id=$id;
                    """;
                restore.Parameters.AddWithValue("$id",chain.AccountId);
                restore.Parameters.AddWithValue("$pinned",(int)FriendTrustState.Pinned);
                restore.Parameters.AddWithValue("$verified",(int)FriendTrustState.Verified);
                restore.ExecuteNonQuery();
            }
            using var prior=conn.CreateCommand();
            prior.Transaction=tx;
            prior.CommandText="SELECT head_digest,recovery_generation,sequence,deletion_floor,witness_timestamp FROM peer_authority WHERE account_id=$id;";
            prior.Parameters.AddWithValue("$id",chain.AccountId);
            using var checkpoint=prior.ExecuteReader();
            byte[]? oldHead=null;
            ulong oldPeerGen=chain.RecoveryGeneration;
            bool reset=false;
            if(checkpoint.Read())
            {
                oldHead=(byte[])checkpoint[0];
                ulong generation=checked((ulong)checkpoint.GetInt64(1)),sequence=checked((ulong)checkpoint.GetInt64(2));
                oldPeerGen=generation;
                reset=rootRotated || chain.RecoveryGeneration>generation;
                // A different root is a different identity, so the old generations and floors say
                // nothing about this one and only the comparison above authorizes the change.
                if(!rootRotated && (chain.RecoveryGeneration<generation ||
                    (chain.RecoveryGeneration==generation && chain.Sequence<sequence) ||
                    chain.DeletionFloor<checked((ulong)checkpoint.GetInt64(3)) || proof.WitnessTimestamp<checkpoint.GetInt64(4)))
                    throw new InvalidDataException("Peer authority rollback rejected.");
            }
            checkpoint.Close();
            if(rootRotated)
            {
                // The stored chain describes the identity that was replaced, so it is dropped rather
                // than extended. Anything sealed to it stays unusable, which is why the invalidation
                // below also expires the outbox and the group material for this contact.
                using var wipe=conn.CreateCommand();
                wipe.Transaction=tx;
                wipe.CommandText="DELETE FROM peer_control_log WHERE account_id=$id; DELETE FROM peer_authority WHERE account_id=$id;";
                wipe.Parameters.AddWithValue("$id",chain.AccountId);
                wipe.ExecuteNonQuery();
                oldHead=null;
                reset=true;
            }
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
            bool peerDeviceRemoved=false;
            if(!reset && position>0)
            {
                var oldPeerChain=ControlChainState.ReplayLog(log.Take(position).ToArray());
                peerDeviceRemoved=oldPeerChain.ActiveDevices.Any(
                    d=>!chain.IsAuthorizedMlsLeaf(d.MlsSigningMlDsa44PublicKey,d.DeviceId));
            }
            if(reset || chain.IsRetired)
            {
                string oldGid=Convert.ToHexString(PairingCeremony.DeriveCanonicalDirectGroupId(ownId,chain.AccountId,ownGen,oldPeerGen));
                long resetTime=Math.Max(now,proof.WitnessTimestamp);
                DeletePreviousReceiveForPeerInternal(conn,tx,chain.AccountId,resetTime,oldPeerGen);
                var droppedActive=new List<(string Gid,long Epoch,long Saved)>();
                using(var activeSel=conn.CreateCommand())
                {
                    activeSel.Transaction=tx;
                    activeSel.CommandText="""
                        SELECT group_id_hex,epoch,saved_key_count FROM mls_groups
                        WHERE (group_id_hex IN (SELECT group_id_hex FROM conversations WHERE peer_account_id=$id) OR group_id_hex=$oldGid)
                          AND saved_key_count>0;
                        """;
                    activeSel.Parameters.AddWithValue("$id",chain.AccountId);
                    activeSel.Parameters.AddWithValue("$oldGid",oldGid);
                    using var ar=activeSel.ExecuteReader();
                    while(ar.Read())droppedActive.Add((ar.GetString(0),ar.GetInt64(1),ar.GetInt64(2)));
                }
                foreach(var (dg,de,ds) in droppedActive)RecordDroppedSkippedKeysInTx(conn,tx,dg,de,ds,resetTime);
                using var affected=conn.CreateCommand();affected.Transaction=tx;
                affected.CommandText="""
                    SELECT DISTINCT o.event_id FROM outbox_attempts o
                    WHERE (hex(o.group_id) IN (SELECT group_id_hex FROM conversations WHERE peer_account_id=$id) OR hex(o.group_id)=$oldGid)
                      AND o.status IN ('Sealed','Queued','WaitingProof','Uncertain');
                    """;
                affected.Parameters.AddWithValue("$id",chain.AccountId);
                affected.Parameters.AddWithValue("$oldGid",oldGid);
                var eventIds=new List<string>();
                using(var events=affected.ExecuteReader())while(events.Read())eventIds.Add(events.GetString(0));
                using var invalidate=conn.CreateCommand();
                invalidate.Transaction=tx;
                invalidate.CommandText="""
                    UPDATE contacts SET trust_state=$changed WHERE account_id=$id;
                    UPDATE outbox_attempts SET status=CASE WHEN status='Uncertain' THEN 'ExpiredUncertain' ELSE 'Expired' END
                      WHERE (hex(group_id) IN (SELECT group_id_hex FROM conversations WHERE peer_account_id=$id) OR hex(group_id)=$oldGid)
                        AND status IN ('Sealed','Queued','WaitingProof','Uncertain');
                    DELETE FROM received_mailbox_capabilities WHERE peer_account_id=$id;
                    DELETE FROM direct_setup WHERE peer_account_id=$id;
                    DELETE FROM outgoing_introductions WHERE peer_account_id=$id;
                    DELETE FROM pending_message_controls WHERE chat_id IN (SELECT chat_id FROM conversations WHERE peer_account_id=$id);
                    DELETE FROM ordered_group_welcomes WHERE group_id_hex IN (SELECT group_id_hex FROM conversations WHERE peer_account_id=$id) OR group_id_hex=$oldGid;
                    DELETE FROM pending_group_advances WHERE group_id_hex IN (SELECT group_id_hex FROM conversations WHERE peer_account_id=$id) OR group_id_hex=$oldGid;
                    DELETE FROM mls_groups WHERE group_id_hex IN (SELECT group_id_hex FROM conversations WHERE peer_account_id=$id) OR group_id_hex=$oldGid;
                    UPDATE conversations SET is_archived=1,is_pinned=0 WHERE peer_account_id=$id;
                    """;
                invalidate.Parameters.AddWithValue("$id",chain.AccountId);
                invalidate.Parameters.AddWithValue("$oldGid",oldGid);
                invalidate.Parameters.AddWithValue("$changed",(int)FriendTrustState.IdentityChanged);
                invalidate.ExecuteNonQuery();
                foreach(var eventId in eventIds)RecomputeEventDeliveryStateInternal(conn,tx,eventId);
            }
            if(rootRotated)
            {
                // The person compared the full codes out of band, so the new root becomes the saved
                // one and the contact is usable again without a second confirmation.
                using var repin=conn.CreateCommand();
                repin.Transaction=tx;
                repin.CommandText="""
                    UPDATE contacts SET recovery_pub=$root,fingerprint=$fp,trust_state=$verified,
                        is_new_person=0,updated_at=$now WHERE account_id=$id;
                    """;
                repin.Parameters.AddWithValue("$id",chain.AccountId);
                repin.Parameters.AddWithValue("$root",chain.RecoveryPublicKey);
                repin.Parameters.AddWithValue("$fp",RecoveryKeyCodec.FormatFingerprintGroups(chain.RecoveryPublicKey));
                repin.Parameters.AddWithValue("$verified",(int)FriendTrustState.Verified);
                repin.Parameters.AddWithValue("$now",now);
                repin.ExecuteNonQuery();
            }
            else if(allowNewPin && trust==FriendTrustState.IdentityChanged)
            {
                using var reverify=conn.CreateCommand();reverify.Transaction=tx;
                reverify.CommandText="UPDATE contacts SET trust_state=$verified,is_new_person=0 WHERE account_id=$id;";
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
            if(peerDeviceRemoved)
                DeletePreviousReceiveForPeerInternal(conn,tx,chain.AccountId,Math.Max(now,proof.WitnessTimestamp),chain.RecoveryGeneration);
            PurgeExpiredPreviousReceiveStatesInternal(conn,tx,Math.Max(now,proof.WitnessTimestamp),observeLocalNow:now);
            // A rotated root is only reachable through the comparison above, so the contact is live
            // again even though the reset invalidated everything sealed to the old identity.
            return !chain.IsRetired && (!reset || rootRotated);
        });
    }
}
