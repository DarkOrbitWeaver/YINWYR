using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Storage;

internal sealed record PendingGroupAdvance(long ParentEpoch,byte[] ParentDigest,byte[] OwnHead,byte[]? PeerHead,
    OrderedCommit Candidate,byte[] NextSnapshot):IDisposable
{
    public void Dispose()=>CryptographicOperations.ZeroMemory(NextSnapshot);
}

public sealed partial class EncryptedVault
{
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
            SELECT parent_epoch,parent_digest,own_head,peer_head,request_id,transition_digest,commit_bytes,next_snapshot
            FROM pending_group_advances WHERE group_id_hex=$gid;
            """;
        cmd.Parameters.AddWithValue("$gid",Convert.ToHexString(gid));
        using var r=cmd.ExecuteReader();
        return !r.Read()?null:new PendingGroupAdvance(r.GetInt64(0),(byte[])r[1],(byte[])r[2],r.IsDBNull(3)?null:(byte[])r[3],
            new OrderedCommit((byte[])r[4],(byte[])r[5],(byte[])r[6]),(byte[])r[7]);
    });

    internal void StageGroupAdvance(MlsGroupSession parent,MlsGroupSession next,ControlChainState own,
        ControlChainState? peer,OrderedCommit commit,OrderedGroupWelcome? addition=null)
    {
        if(next.GroupContext.Epoch!=checked(parent.GroupContext.Epoch+1) ||
            !next.GroupContext.GroupId.AsSpan().SequenceEqual(parent.GroupContext.GroupId))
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
                        WHERE p.account_id=$peerId AND p.head_digest=$peer AND c.trust_state=$verified));
                    """;
                cmd.Parameters.AddWithValue("$gid",gid);
                cmd.Parameters.AddWithValue("$epoch",checked((long)parent.GroupContext.Epoch));
                cmd.Parameters.AddWithValue("$parent",SHA384.HashData(parent.GroupContext.Encode()));
                cmd.Parameters.AddWithValue("$own",own.HeadDigest);
                cmd.Parameters.AddWithValue("$peer",(object?)peer?.HeadDigest??DBNull.Value);
                cmd.Parameters.AddWithValue("$peerId",(object?)peer?.AccountId??DBNull.Value);
                cmd.Parameters.AddWithValue("$verified",(int)FriendTrustState.Verified);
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
        ControlChainState? peer,OrderedCommit winner,FreshnessDecision ownProof,FreshnessDecision? peerProof,long now,IReadOnlyList<byte[]>? addedReferences=null)
    {
        if(!ownProof.IsCurrentFor(own,now)||(peer is not null && (peerProof is null||!peerProof.IsCurrentFor(peer,now)))||
            next.GroupContext.Epoch!=checked(parent.GroupContext.Epoch+1) ||
            !next.GroupContext.GroupId.AsSpan().SequenceEqual(parent.GroupContext.GroupId))
            throw new CryptographicException("Current group authority required.");
        string gid=Convert.ToHexString(parent.GroupContext.GroupId);
        byte[] snapshot=next.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn,tx)=>
            {
                using var cmd=conn.CreateCommand();cmd.Transaction=tx;
                cmd.CommandText="""
                    UPDATE mls_groups SET epoch=$next,state_blob=$snapshot,sent_since_update=0,last_update_at=$now,updated_at=$now
                    WHERE group_id_hex=$gid AND epoch=$epoch
                      AND EXISTS(SELECT 1 FROM account_meta WHERE id=1 AND head_digest=$own AND is_retired=0 AND is_frozen=0)
                      AND ($peer IS NULL OR EXISTS(SELECT 1 FROM peer_authority p JOIN contacts c ON c.account_id=p.account_id
                        WHERE p.account_id=$peerId AND p.head_digest=$peer AND c.trust_state=$verified));
                    """;
                cmd.Parameters.AddWithValue("$gid",gid);
                cmd.Parameters.AddWithValue("$epoch",checked((long)parent.GroupContext.Epoch));
                cmd.Parameters.AddWithValue("$next",checked((long)next.GroupContext.Epoch));
                cmd.Parameters.AddWithValue("$snapshot",snapshot);
                cmd.Parameters.AddWithValue("$now",now);
                cmd.Parameters.AddWithValue("$own",own.HeadDigest);
                cmd.Parameters.AddWithValue("$peer",(object?)peer?.HeadDigest??DBNull.Value);
                cmd.Parameters.AddWithValue("$peerId",(object?)peer?.AccountId??DBNull.Value);
                cmd.Parameters.AddWithValue("$verified",(int)FriendTrustState.Verified);
                if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Group authority or epoch changed.");
                using var log=conn.CreateCommand();log.Transaction=tx;
                log.CommandText="""
                    INSERT INTO group_order_checkpoints VALUES($gid,$epoch,$parent,$digest,$request);
                    UPDATE ordered_group_welcomes SET is_committed=1 WHERE group_id_hex=$gid AND is_committed=0 AND request_id=$request AND transition_digest=$digest;
                    DELETE FROM ordered_group_welcomes WHERE group_id_hex=$gid AND is_committed=0;
                    DELETE FROM pending_group_advances WHERE group_id_hex=$gid AND parent_epoch=$epoch;
                    """;
                log.Parameters.AddWithValue("$gid",gid);
                log.Parameters.AddWithValue("$epoch",checked((long)parent.GroupContext.Epoch));
                log.Parameters.AddWithValue("$parent",SHA384.HashData(parent.GroupContext.Encode()));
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
