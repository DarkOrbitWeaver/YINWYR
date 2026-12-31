using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Storage;

internal sealed record PendingGroupAdvance(long ParentEpoch,byte[] ParentDigest,
    OrderedCommit Candidate,byte[] NextSnapshot):IDisposable
{
    public void Dispose()=>CryptographicOperations.ZeroMemory(NextSnapshot);
}

public sealed partial class EncryptedVault
{
    internal bool ShouldRotateGroupForPcs(byte[] gid, long nowUnixSeconds, int maxMessages = 50, long maxAgeSeconds = 86_400) =>
        RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT sent_since_update, last_update_at FROM mls_groups WHERE group_id_hex = $gid;";
            cmd.Parameters.AddWithValue("$gid", Convert.ToHexString(gid));
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return false;
            long sent = r.GetInt64(0);
            long lastUpdate = r.GetInt64(1);
            return sent >= maxMessages || (sent > 0 && lastUpdate > 0 && nowUnixSeconds - lastUpdate >= maxAgeSeconds);
        });

    internal bool HasPendingGroupAdvance(byte[] gid)=>RunRead(conn=>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT EXISTS(SELECT 1 FROM pending_group_advances WHERE group_id_hex=$gid);";
        cmd.Parameters.AddWithValue("$gid",Convert.ToHexString(gid));
        return Convert.ToInt64(cmd.ExecuteScalar())==1;
    });

    internal PendingGroupAdvance? LoadPendingGroupAdvance(byte[] gid)=>RunRead(conn=>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT parent_epoch,parent_digest,request_id,transition_digest,commit_bytes,next_snapshot
            FROM pending_group_advances WHERE group_id_hex=$gid;
            """;
        cmd.Parameters.AddWithValue("$gid",Convert.ToHexString(gid));
        using var r=cmd.ExecuteReader();
        return !r.Read()?null:new PendingGroupAdvance(r.GetInt64(0),(byte[])r[1],
            new OrderedCommit((byte[])r[2],(byte[])r[3],(byte[])r[4]),(byte[])r[5]);
    });

    internal void StageGroupAdvance(MlsGroupSession parent,MlsGroupSession next,ControlChainState own,
        ControlChainState? peer,OrderedCommit commit,OrderedGroupWelcome? addition=null)
    {
        if(next.GroupContext.Epoch!=checked(parent.GroupContext.Epoch+1) ||
            !next.GroupContext.GroupId.AsSpan().SequenceEqual(parent.GroupContext.GroupId) ||
            next.Suite.Id!=parent.Suite.Id || next.Policy!=parent.Policy ||
            next.OwnLeafIndex!=parent.OwnLeafIndex ||
            next.ActiveSavedReceiveKeyCount!=0 || next.HasPreviousReceiveState)
            throw new InvalidDataException("Invalid tentative epoch.");
        string gid=Convert.ToHexString(parent.GroupContext.GroupId);
        byte[] snapshot=next.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn,tx)=>
            {
                using var cmd=conn.CreateCommand();cmd.Transaction=tx;
                cmd.CommandText="""
                    INSERT INTO pending_group_advances
                    SELECT $gid,$epoch,$parent,$own,$peer,$request,$digest,$bytes,$snapshot
                    FROM mls_groups WHERE group_id_hex=$gid AND epoch=$epoch
                      AND EXISTS(SELECT 1 FROM account_meta WHERE id=1 AND head_digest=$own AND is_retired=0 AND is_frozen=0)
                      AND ($peer IS NULL OR EXISTS(SELECT 1 FROM peer_authority p JOIN contacts c ON c.account_id=p.account_id
                        WHERE p.account_id=$peerId AND p.head_digest=$peer AND c.trust_state IN ($verified,$pinned)));
                    """;
                cmd.Parameters.AddWithValue("$gid",gid);
                cmd.Parameters.AddWithValue("$epoch",checked((long)parent.GroupContext.Epoch));
                cmd.Parameters.AddWithValue("$parent",SHA384.HashData(parent.GroupContext.Encode()));
                cmd.Parameters.AddWithValue("$own",own.HeadDigest);
                cmd.Parameters.AddWithValue("$peer",(object?)peer?.HeadDigest??DBNull.Value);
                cmd.Parameters.AddWithValue("$peerId",(object?)peer?.AccountId??DBNull.Value);
                cmd.Parameters.AddWithValue("$verified",(int)FriendTrustState.Verified);
                cmd.Parameters.AddWithValue("$pinned",(int)FriendTrustState.Pinned);
                cmd.Parameters.AddWithValue("$request",commit.RequestId);
                cmd.Parameters.AddWithValue("$digest",commit.Digest);
                cmd.Parameters.AddWithValue("$bytes",commit.Bytes);
                cmd.Parameters.AddWithValue("$snapshot",snapshot);
                if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Group authority or epoch changed.");
                if(addition is not null)
                {
                    using var add=conn.CreateCommand();add.Transaction=tx;
                    // Burn the package when a tentative Commit is created, even if
                    // the Commit loses. Never reuse its init key in another Commit.
                    add.CommandText="""
                        INSERT INTO consumed_key_packages(ref_hex,consumed_at) VALUES($ref,$now);
                        INSERT INTO ordered_group_welcomes VALUES($gid,$admission,$request,$digest,$welcome,0);
                        """;
                    add.Parameters.AddWithValue("$ref",Convert.ToHexString(addition.PackageReference));
                    add.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                    add.Parameters.AddWithValue("$gid",gid);
                    add.Parameters.AddWithValue("$admission",addition.Authorization);
                    add.Parameters.AddWithValue("$request",commit.RequestId);
                    add.Parameters.AddWithValue("$digest",commit.Digest);
                    add.Parameters.AddWithValue("$welcome",addition.Record);
                    add.ExecuteNonQuery();
                }
            });
        }
        finally{CryptographicOperations.ZeroMemory(snapshot);}
    }

    internal void CommitOrderedAdvance(MlsGroupSession parent,MlsGroupSession next,ControlChainState own,
        ControlChainState? peer,OrderedCommit winner,FreshnessDecision ownProof,FreshnessDecision? peerProof,long now,
        IReadOnlyList<byte[]>? addedReferences=null,bool allowPreviousReceiveRetention=true)
    {
        if(now<0 || now>long.MaxValue-MlsGroupSession.PreviousReceiveLifetimeSeconds ||
            !ownProof.IsCurrentFor(own,now)||(peer is not null && (peerProof is null||!peerProof.IsCurrentFor(peer,now)))||
            next.GroupContext.Epoch!=checked(parent.GroupContext.Epoch+1) ||
            !next.GroupContext.GroupId.AsSpan().SequenceEqual(parent.GroupContext.GroupId) ||
            next.Suite.Id!=parent.Suite.Id || next.Policy!=parent.Policy ||
            next.OwnLeafIndex!=parent.OwnLeafIndex || next.HasPreviousReceiveState ||
            winner.RequestId.Length!=16 || winner.Digest.Length!=48 ||
            winner.Bytes.Length is <1 or >OrderedCommit.MaxBytes ||
            !CryptographicOperations.FixedTimeEquals(SHA384.HashData(winner.Bytes),winner.Digest))
            throw new CryptographicException("Current group authority required.");
        byte[] expectedGroupId=peer is null
            ? OwnerGroupAdmission.GroupId(own)
            : PairingCeremony.DeriveCanonicalDirectGroupId(own.AccountId,peer.AccountId,own.RecoveryGeneration,peer.RecoveryGeneration);
        if(!parent.GroupContext.GroupId.AsSpan().SequenceEqual(expectedGroupId) ||
            !AllLeavesKnown(next,own,peer))
            throw new CryptographicException("Group identity or next roster does not match current authority.");

        string gid=Convert.ToHexString(parent.GroupContext.GroupId);
        long parentEpoch=checked((long)parent.GroupContext.Epoch);
        long nextEpoch=checked((long)next.GroupContext.Epoch);
        int nextSaved=next.ActiveSavedReceiveKeyCount;
        byte[] parentDigest=SHA384.HashData(parent.GroupContext.Encode());
        byte[] successorDigest=SHA384.HashData(next.GroupContext.Encode());
        byte[] snapshot=next.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn,tx)=>
            {
                long hwWitnessTs;
                using(var auth=conn.CreateCommand())
                {
                    auth.Transaction=tx;
                    auth.CommandText="SELECT account_id,head_digest,is_retired,is_frozen,hw_witness_ts,own_device_id,mls_sig_pub FROM account_meta WHERE id=1;";
                    using var r=auth.ExecuteReader();
                    if(!r.Read() || !((byte[])r[0]).AsSpan().SequenceEqual(own.AccountId) ||
                        !((byte[])r[1]).AsSpan().SequenceEqual(own.HeadDigest) ||
                        r.GetInt64(2)!=0 || r.GetInt64(3)!=0)
                        throw new InvalidOperationException("Group authority or epoch changed.");
                    hwWitnessTs=r.GetInt64(4);
                    byte[] ownDev=(byte[])r[5],ownMlsPub=(byte[])r[6];
                    if(!own.IsAuthorizedMlsLeaf(ownMlsPub,ownDev) ||
                        next.OwnLeafIndex>=next.Tree.LeafCount ||
                        next.Tree.GetLeaf((int)next.OwnLeafIndex) is not { } nextOwnLeaf ||
                        !nextOwnLeaf.Credential.Identity.AsSpan().SequenceEqual(ownDev) ||
                        !nextOwnLeaf.SignatureKey.AsSpan().SequenceEqual(ownMlsPub))
                        throw new CryptographicException("Local group identity mismatch.");
                    if(ownProof.WitnessTimestamp<hwWitnessTs)
                        throw new CryptographicException("Own witness timestamp regression rejected.");
                }

                long peerWitnessTs=0;
                if(peer is not null)
                {
                    using var pauth=conn.CreateCommand();pauth.Transaction=tx;
                    pauth.CommandText="""
                        SELECT p.head_digest,p.witness_timestamp,c.recovery_pub,c.trust_state
                        FROM peer_authority p JOIN contacts c ON c.account_id=p.account_id
                        WHERE p.account_id=$peerId;
                        """;
                    pauth.Parameters.AddWithValue("$peerId",peer.AccountId);
                    using var r=pauth.ExecuteReader();
                    if(!r.Read() || !((byte[])r[0]).AsSpan().SequenceEqual(peer.HeadDigest) ||
                        !((byte[])r[2]).AsSpan().SequenceEqual(peer.RootIdentityMaterial) ||
                        (FriendTrustState)r.GetInt64(3) is not (FriendTrustState.Verified or FriendTrustState.Pinned))
                        throw new InvalidOperationException("Group authority or epoch changed.");
                    peerWitnessTs=r.GetInt64(1);
                    if(peerProof!.WitnessTimestamp<peerWitnessTs)
                        throw new CryptographicException("Peer witness timestamp regression rejected.");
                }

                long durableSaved,durableUpdatedAt;
                byte[] durableBlob;
                using(var read=conn.CreateCommand())
                {
                    read.Transaction=tx;
                    read.CommandText="SELECT epoch,saved_key_count,updated_at,state_blob FROM mls_groups WHERE group_id_hex=$gid;";
                    read.Parameters.AddWithValue("$gid",gid);
                    using var r=read.ExecuteReader();
                    if(!r.Read() || r.GetInt64(0)!=parentEpoch)
                        throw new InvalidOperationException("Group authority or epoch changed.");
                    durableSaved=r.GetInt64(1);
                    durableUpdatedAt=r.GetInt64(2);
                    durableBlob=(byte[])r[3];
                }

                long priorPrevLastSeen=0;
                using(var prevMeta=conn.CreateCommand())
                {
                    prevMeta.Transaction=tx;
                    prevMeta.CommandText="SELECT COALESCE((SELECT last_seen_at FROM mls_previous_epochs WHERE group_id_hex=$gid),0);";
                    prevMeta.Parameters.AddWithValue("$gid",gid);
                    priorPrevLastSeen=Convert.ToInt64(prevMeta.ExecuteScalar());
                }

                long effectiveWitness=Math.Max(Math.Max(ownProof.WitnessTimestamp,hwWitnessTs),
                    Math.Max(peerProof?.WitnessTimestamp??0,peerWitnessTs));
                long effectiveExpiryNow=Math.Max(now,effectiveWitness);
                long durableClockFloor=Math.Max(durableUpdatedAt,priorPrevLastSeen);

                // Capture from the committed parent snapshot inside the transaction so a stale
                // caller-held session can never resurrect an already consumed application key.
                byte[]? prevBlob=null;
                int prevSkipped=0;
                int lostAppKeys=0;
                try
                {
                    try
                    {
                        using var durableParent=MlsGroupSession.ImportSnapshot(durableBlob);
                        if(durableParent.ActiveSavedReceiveKeyCount!=durableSaved ||
                            durableParent.Suite.Id!=parent.Suite.Id ||
                            durableParent.Policy!=parent.Policy ||
                            durableParent.OwnLeafIndex!=parent.OwnLeafIndex ||
                            !durableParent.GroupContext.GroupId.AsSpan().SequenceEqual(parent.GroupContext.GroupId) ||
                            !CryptographicOperations.FixedTimeEquals(SHA384.HashData(durableParent.GroupContext.Encode()),parentDigest))
                            throw new InvalidOperationException("Durable parent group context changed.");

                        PurgeExpiredPreviousReceiveStatesInternal(conn,tx,effectiveExpiryNow,observeLocalNow:now);
                        DeletePreviousReceiveForGroupInternal(conn,tx,gid,effectiveExpiryNow,recordGap:true);

                        EnforceSavedKeyBudgetInternal(conn,tx,gid,nextSaved,0);

                        bool clockOk=now>=durableClockFloor &&
                            effectiveExpiryNow<now+MlsGroupSession.PreviousReceiveLifetimeSeconds &&
                            (effectiveWitness<=FreshnessEvaluator.ChallengeWindowSeconds ||
                             now>=effectiveWitness-FreshnessEvaluator.ChallengeWindowSeconds);
                        bool canRetain=peer is not null && allowPreviousReceiveRetention && clockOk &&
                            AllLeavesAuthorized(durableParent,own,peer) && AllLeavesAuthorized(next,own,peer);
                        if(canRetain)
                        {
                            prevBlob=next.CapturePreviousReceiveState(durableParent,now,out prevSkipped);
                            if(prevBlob is not null && !FitsSavedKeyBudgetInternal(conn,tx,gid,nextSaved,prevSkipped))
                            {
                                CryptographicOperations.ZeroMemory(prevBlob);
                                prevBlob=null;
                                prevSkipped=0;
                            }
                        }
                        if(prevBlob is null)
                            lostAppKeys=durableParent.CountRemoteApplicationSkippedKeys();
                    }
                    finally
                    {
                        CryptographicOperations.ZeroMemory(durableBlob);
                    }

                    using var cmd=conn.CreateCommand();cmd.Transaction=tx;
                    cmd.CommandText="""
                        UPDATE mls_groups
                        SET epoch=$next,state_blob=$snapshot,saved_key_count=$saved,
                            sent_since_update=0,last_update_at=MAX(last_update_at,$now),updated_at=MAX(updated_at,$now)
                        WHERE group_id_hex=$gid AND epoch=$epoch;
                        """;
                    cmd.Parameters.AddWithValue("$gid",gid);
                    cmd.Parameters.AddWithValue("$epoch",parentEpoch);
                    cmd.Parameters.AddWithValue("$next",nextEpoch);
                    cmd.Parameters.AddWithValue("$snapshot",snapshot);
                    cmd.Parameters.AddWithValue("$saved",nextSaved);
                    cmd.Parameters.AddWithValue("$now",now);
                    if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Group authority or epoch changed.");

                    if(prevBlob is not null)
                    {
                        using var insPrev=conn.CreateCommand();insPrev.Transaction=tx;
                        insPrev.CommandText="""
                            INSERT INTO mls_previous_epochs(
                                group_id_hex,epoch,cipher_suite,parent_digest,successor_digest,
                                retained_at,expires_at,last_seen_at,saved_key_count,state_blob)
                            VALUES($gid,$epoch,$suite,$parent,$successor,$now,$expires,$now,$saved,$blob);
                            """;
                        insPrev.Parameters.AddWithValue("$gid",gid);
                        insPrev.Parameters.AddWithValue("$epoch",parentEpoch);
                        insPrev.Parameters.AddWithValue("$suite",(int)parent.Suite.Id);
                        insPrev.Parameters.AddWithValue("$parent",parentDigest);
                        insPrev.Parameters.AddWithValue("$successor",successorDigest);
                        insPrev.Parameters.AddWithValue("$now",now);
                        insPrev.Parameters.AddWithValue("$expires",now+MlsGroupSession.PreviousReceiveLifetimeSeconds);
                        insPrev.Parameters.AddWithValue("$saved",prevSkipped);
                        insPrev.Parameters.AddWithValue("$blob",prevBlob);
                        insPrev.ExecuteNonQuery();
                    }
                    else if(lostAppKeys>0)
                    {
                        RecordDroppedSkippedKeysInTx(conn,tx,gid,parentEpoch,lostAppKeys,Math.Max(now,durableClockFloor));
                    }

                    ClearRejoinRequirementThroughEpochInTx(conn,tx,gid,parentEpoch,Math.Max(now,durableClockFloor));
                }
                finally
                {
                    if(prevBlob is not null)CryptographicOperations.ZeroMemory(prevBlob);
                }

                using var log=conn.CreateCommand();log.Transaction=tx;
                log.CommandText="""
                    INSERT INTO group_order_checkpoints VALUES($gid,$epoch,$parent,$digest,$request);
                    DELETE FROM group_order_checkpoints WHERE group_id_hex=$gid AND parent_epoch<$epoch;
                    UPDATE ordered_group_welcomes SET is_committed=1 WHERE group_id_hex=$gid AND is_committed=0 AND request_id=$request AND transition_digest=$digest;
                    DELETE FROM ordered_group_welcomes WHERE group_id_hex=$gid AND is_committed=0;
                    DELETE FROM pending_group_advances WHERE group_id_hex=$gid AND parent_epoch=$epoch;
                    """;
                log.Parameters.AddWithValue("$gid",gid);
                log.Parameters.AddWithValue("$epoch",parentEpoch);
                log.Parameters.AddWithValue("$parent",parentDigest);
                log.Parameters.AddWithValue("$digest",winner.Digest);
                log.Parameters.AddWithValue("$request",winner.RequestId);
                log.ExecuteNonQuery();
                if(addedReferences is not null)
                    foreach(byte[] reference in addedReferences)
                    {
                        using var burn=conn.CreateCommand();burn.Transaction=tx;
                        burn.CommandText="INSERT INTO consumed_key_packages(ref_hex,consumed_at) VALUES($ref,$now);";
                        burn.Parameters.AddWithValue("$ref",Convert.ToHexString(reference));
                        burn.Parameters.AddWithValue("$now",now);burn.ExecuteNonQuery();
                    }

                // Old-epoch queued data is never re-encrypted or released as a
                // retry. Uncertain delivery remains uncertain.
                using var affected=conn.CreateCommand();affected.Transaction=tx;
                affected.CommandText="""
                    SELECT DISTINCT event_id FROM outbox_attempts WHERE hex(group_id)=$gid
                      AND status IN ('Sealed','Queued','WaitingProof','Uncertain');
                    """;
                affected.Parameters.AddWithValue("$gid",gid);
                var events=new List<string>();
                using(var reader=affected.ExecuteReader())while(reader.Read())events.Add(reader.GetString(0));
                using var cancel=conn.CreateCommand();cancel.Transaction=tx;
                cancel.CommandText="""
                    UPDATE outbox_attempts SET status=CASE WHEN status='Uncertain' THEN 'ExpiredUncertain' ELSE 'Expired' END
                    WHERE hex(group_id)=$gid AND status IN ('Sealed','Queued','WaitingProof','Uncertain');
                    """;
                cancel.Parameters.AddWithValue("$gid",gid);cancel.ExecuteNonQuery();
                foreach(string evt in events)RecomputeEventDeliveryStateInternal(conn,tx,evt);
            });
        }
        finally{CryptographicOperations.ZeroMemory(snapshot);}
    }
}
