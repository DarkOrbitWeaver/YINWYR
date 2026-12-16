using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Storage;

internal sealed record OwnerGrantEnvelope(byte[] Target,byte[] GroupId,ulong Epoch,byte[] CapabilityId,ulong Generation,
    byte[] DeliveryId,byte[] Ciphertext,byte[] Digest,long Expires,bool Accepted)
{
    internal bool IsCurrent(MlsGroupSession session,SiblingMailboxGrant grant,long now)=>
        GroupId.AsSpan().SequenceEqual(session.GroupContext.GroupId)&&Epoch==session.GroupContext.Epoch&&
        CapabilityId.AsSpan().SequenceEqual(grant.Id)&&Generation==grant.Generation&&Expires>now;
}

public sealed partial class EncryptedVault
{
    internal OwnerGrantEnvelope? LoadOwnerGrantEnvelope(byte[] target)=>RunRead(conn=>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT group_id,epoch,capability_id,capability_generation,delivery_id,ciphertext,digest,expires_at,accepted
            FROM owner_grant_outbox WHERE target_device_id=$target;
            """;
        cmd.Parameters.AddWithValue("$target",target);
        using var r=cmd.ExecuteReader();
        return r.Read()?new OwnerGrantEnvelope(target,(byte[])r[0],checked((ulong)r.GetInt64(1)),(byte[])r[2],
            checked((ulong)r.GetInt64(3)),(byte[])r[4],(byte[])r[5],(byte[])r[6],r.GetInt64(7),r.GetInt64(8)==1):null;
    });

    private static void CheckOwnerGrantEpoch(SqliteConnection conn,SqliteTransaction tx,ControlChainState chain,
        byte[] local,byte[] sibling,MlsGroupSession session)
    {
        CheckSiblingAuthority(conn,tx,chain,local,sibling);
        if(!OwnerGroupAdmission.MatchesRoster(session,chain,local))
            throw new CryptographicException("Owner group roster changed.");
        using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            SELECT EXISTS(SELECT 1 FROM mls_groups WHERE group_id_hex=$gid AND epoch=$epoch)
                AND NOT EXISTS(SELECT 1 FROM pending_group_advances WHERE group_id_hex=$gid);
            """;
        cmd.Parameters.AddWithValue("$gid",Convert.ToHexString(session.GroupContext.GroupId));
        cmd.Parameters.AddWithValue("$epoch",checked((long)session.GroupContext.Epoch));
        if(Convert.ToInt64(cmd.ExecuteScalar())!=1)throw new CryptographicException("Owner group epoch changed.");
    }

    internal void StageOwnerGrantEnvelope(ControlChainState chain,FreshnessDecision proof,byte[] local,
        OwnerGrantEnvelope envelope,MlsGroupSession updated,long now)
    {
        if(!proof.IsCurrentFor(chain,now)||envelope.Accepted||envelope.Epoch!=updated.GroupContext.Epoch||
            !envelope.GroupId.AsSpan().SequenceEqual(updated.GroupContext.GroupId)||envelope.Expires<=now||
            envelope.DeliveryId.Length!=16||envelope.Digest.Length!=48||
            !SHA384.HashData(envelope.Ciphertext).AsSpan().SequenceEqual(envelope.Digest))
            throw new CryptographicException("Invalid owner grant envelope.");
        byte[] snapshot=updated.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn,tx)=>
            {
                CheckOwnerGrantEpoch(conn,tx,chain,local,envelope.Target,updated);
                using var check=conn.CreateCommand();check.Transaction=tx;
                check.CommandText="""
                    SELECT EXISTS(SELECT 1 FROM issued_sibling_capabilities WHERE source_device_id=$target
                    AND recovery_generation=$recovery AND capability_id=$id AND generation=$gen AND is_confirmed=1);
                    """;
                check.Parameters.AddWithValue("$target",envelope.Target);
                check.Parameters.AddWithValue("$recovery",checked((long)chain.RecoveryGeneration));
                check.Parameters.AddWithValue("$id",envelope.CapabilityId);
                check.Parameters.AddWithValue("$gen",checked((long)envelope.Generation));
                if(Convert.ToInt64(check.ExecuteScalar())!=1)throw new CryptographicException("Issued grant changed.");
                using var cmd=conn.CreateCommand();cmd.Transaction=tx;
                cmd.CommandText="""
                    INSERT INTO owner_grant_outbox VALUES($target,$gid,$epoch,$id,$gen,$delivery,$ct,$digest,$expires,0)
                    ON CONFLICT(target_device_id) DO UPDATE SET group_id=excluded.group_id,epoch=excluded.epoch,
                      capability_id=excluded.capability_id,capability_generation=excluded.capability_generation,
                      delivery_id=excluded.delivery_id,ciphertext=excluded.ciphertext,digest=excluded.digest,
                      expires_at=excluded.expires_at,accepted=0;
                    """;
                cmd.Parameters.AddWithValue("$target",envelope.Target);cmd.Parameters.AddWithValue("$gid",envelope.GroupId);
                cmd.Parameters.AddWithValue("$epoch",checked((long)envelope.Epoch));
                cmd.Parameters.AddWithValue("$id",envelope.CapabilityId);cmd.Parameters.AddWithValue("$gen",checked((long)envelope.Generation));
                cmd.Parameters.AddWithValue("$delivery",envelope.DeliveryId);cmd.Parameters.AddWithValue("$ct",envelope.Ciphertext);
                cmd.Parameters.AddWithValue("$digest",envelope.Digest);cmd.Parameters.AddWithValue("$expires",envelope.Expires);
                cmd.ExecuteNonQuery();
                PersistMlsSessionInTx(conn,tx,updated,snapshot,null,1,now,proof.WitnessTimestamp,null,requireNoPendingAdvance:true);
            });
        }
        finally{CryptographicOperations.ZeroMemory(snapshot);}
    }

    internal void ConfirmOwnerGrantEnvelope(OwnerGrantEnvelope envelope)=>RunWriteTransaction((conn,tx)=>
    {
        using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            UPDATE owner_grant_outbox SET accepted=1 WHERE target_device_id=$target AND delivery_id=$delivery AND digest=$digest;
            """;
        cmd.Parameters.AddWithValue("$target",envelope.Target);
        cmd.Parameters.AddWithValue("$delivery",envelope.DeliveryId);cmd.Parameters.AddWithValue("$digest",envelope.Digest);
        if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Owner grant envelope changed.");
    });

    internal void CommitOwnerGrant(ControlChainState chain,FreshnessDecision proof,byte[] local,RelayEnvelope envelope,
        SiblingMailboxGrant grant,MlsGroupSession updated,long now,MlsReceiveMetadata? metadata=null,MlsSessionToken? token=null)
    {
        if(!proof.IsCurrentFor(chain,now)||!grant.Source.AsSpan().SequenceEqual(local))
            throw new CryptographicException("Current owner grant authority required.");
        string gid=Convert.ToHexString(updated.GroupContext.GroupId),delivery=Convert.ToHexString(envelope.DeliveryId);
        byte[] snapshot=updated.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn,tx)=>
            {
                CheckOwnerGrantEpoch(conn,tx,chain,local,grant.Issuer,updated);
                if(CheckDedupInTx(conn,tx,delivery,gid,envelope.Digest)!=DeliveryDedupStatus.New)return;
                bool applied=ApplySiblingGrantInTx(conn,tx,chain,local,grant,now);
                TryInsertDedupInternal(conn,tx,delivery,gid,envelope.Digest,envelope.Sequence,
                    applied?"owner_grant":"stale_owner_grant",now);
                PersistMlsSessionInTx(conn,tx,updated,snapshot,null,0,now,proof.WitnessTimestamp,token,requireNoPendingAdvance:true);
                if(metadata is { } meta)ApplyReceiveMetadataGapsInTx(conn,tx,gid,meta,now);
            });
        }
        finally{CryptographicOperations.ZeroMemory(snapshot);}
    }
}
