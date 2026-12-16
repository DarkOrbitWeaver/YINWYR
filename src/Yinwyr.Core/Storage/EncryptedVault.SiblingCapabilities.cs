using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Microsoft.Data.Sqlite;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    private static void CheckSiblingAuthority(SqliteConnection conn,SqliteTransaction tx,ControlChainState chain,
        byte[] local,byte[] sibling)
    {
        using var check=conn.CreateCommand();check.Transaction=tx;
        check.CommandText="""
            SELECT EXISTS(SELECT 1 FROM account_meta a JOIN devices d ON d.device_id=$sibling
              JOIN devices l ON l.device_id=a.own_device_id
              WHERE a.id=1 AND a.account_id=$account AND a.head_digest=$head AND a.hw_recovery_gen=$gen
                AND a.own_device_id=$local AND a.is_retired=0 AND a.is_frozen=0 AND d.device_id<>l.device_id);
            """;
        check.Parameters.AddWithValue("$sibling",sibling);
        check.Parameters.AddWithValue("$account",chain.AccountId);
        check.Parameters.AddWithValue("$head",chain.HeadDigest);
        check.Parameters.AddWithValue("$gen",checked((long)chain.RecoveryGeneration));
        check.Parameters.AddWithValue("$local",local);
        if(Convert.ToInt64(check.ExecuteScalar())!=1)throw new CryptographicException("Sibling authority changed.");
    }

    internal IssuedMailboxCapability? LoadIssuedSiblingCapability(byte[] source,ulong recovery)=>RunRead(conn=>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT capability_id,generation,capability,is_confirmed FROM issued_sibling_capabilities WHERE source_device_id=$source AND recovery_generation=$recovery;";
        cmd.Parameters.AddWithValue("$source",source);cmd.Parameters.AddWithValue("$recovery",checked((long)recovery));
        using var r=cmd.ExecuteReader();
        return r.Read()?new IssuedMailboxCapability((byte[])r[0],checked((ulong)r.GetInt64(1)),(byte[])r[2],true,r.GetInt64(3)==1,recovery):null;
    });

    internal void StageSiblingCapability(ControlChainState chain,byte[] local,byte[] source,
        IssuedMailboxCapability? prior,IssuedMailboxCapability next)
    {
        if(next.Confirmed || !next.Active || next.Id.Length!=16||next.Secret.Length!=32||
            next.PeerRecoveryGeneration!=chain.RecoveryGeneration||
            (prior is null?next.Generation!=1:!prior.Confirmed||
                !prior.Id.AsSpan().SequenceEqual(next.Id)||next.Generation!=checked(prior.Generation+1)))
            throw new InvalidDataException("Invalid sibling capability transition.");
        RunWriteTransaction((conn,tx)=>
        {
        CheckSiblingAuthority(conn,tx,chain,local,source);
        using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText=prior is null?
            "INSERT INTO issued_sibling_capabilities VALUES($source,$recovery,$id,$gen,$secret,0);":
            """
            UPDATE issued_sibling_capabilities SET generation=$gen,capability=$secret,is_confirmed=0
            WHERE source_device_id=$source AND recovery_generation=$recovery AND capability_id=$id
                AND generation=$prior AND is_confirmed=1;
            """;
        cmd.Parameters.AddWithValue("$source",source);
        cmd.Parameters.AddWithValue("$recovery",checked((long)chain.RecoveryGeneration));
        cmd.Parameters.AddWithValue("$id",next.Id);
        cmd.Parameters.AddWithValue("$gen",checked((long)next.Generation));
        cmd.Parameters.AddWithValue("$secret",next.Secret);
        if(prior is not null)cmd.Parameters.AddWithValue("$prior",checked((long)prior.Generation));
        if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Sibling grant changed.");
    });
}

internal void ConfirmSiblingCapability(ControlChainState chain,byte[] local,byte[] source,IssuedMailboxCapability grant)=>
    RunWriteTransaction((conn,tx)=>
{
    CheckSiblingAuthority(conn,tx,chain,local,source);
    using var cmd=conn.CreateCommand();cmd.Transaction=tx;
    cmd.CommandText="""
        UPDATE issued_sibling_capabilities SET is_confirmed=1 WHERE source_device_id=$source
          AND recovery_generation=$recovery AND capability_id=$id AND generation=$gen AND capability=$secret;
        """;
    cmd.Parameters.AddWithValue("$source",source);
    cmd.Parameters.AddWithValue("$recovery",checked((long)chain.RecoveryGeneration));
    cmd.Parameters.AddWithValue("$id",grant.Id);cmd.Parameters.AddWithValue("$gen",checked((long)grant.Generation));
    cmd.Parameters.AddWithValue("$secret",grant.Secret);
    if(cmd.ExecuteNonQuery()!=1)throw new InvalidOperationException("Sibling capability confirmation changed.");
});

internal void ApplySiblingGrant(ControlChainState chain,FreshnessDecision proof,byte[] local,byte[] record,long now)
{
    if(!proof.IsCurrentFor(chain,now))throw new CryptographicException("Current sibling authority required.");
    using var grant=SiblingMailboxGrant.Verify(record,chain,local);
    RunWriteTransaction((conn,tx)=>
    {
        if(!ApplySiblingGrantInTx(conn,tx,chain,local,grant,now))
            throw new CryptographicException("Sibling capability rollback or slot conflict.");
    });
}

private static bool ApplySiblingGrantInTx(SqliteConnection conn,SqliteTransaction tx,ControlChainState chain,
    byte[] local,SiblingMailboxGrant grant,long now)
{
        CheckSiblingAuthority(conn,tx,chain,local,grant.Issuer);
        using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            INSERT INTO received_sibling_capabilities VALUES($target,$recovery,$id,$gen,$secret)
            ON CONFLICT(target_device_id) DO UPDATE SET generation=excluded.generation,capability=excluded.capability
            WHERE received_sibling_capabilities.recovery_generation=excluded.recovery_generation
                AND received_sibling_capabilities.capability_id=excluded.capability_id
                AND (excluded.generation>received_sibling_capabilities.generation OR
                    (excluded.generation=received_sibling_capabilities.generation AND excluded.capability=received_sibling_capabilities.capability));
            """;
        cmd.Parameters.AddWithValue("$target",grant.Issuer);
        cmd.Parameters.AddWithValue("$recovery",checked((long)chain.RecoveryGeneration));
        cmd.Parameters.AddWithValue("$id",grant.Id);cmd.Parameters.AddWithValue("$gen",checked((long)grant.Generation));
        cmd.Parameters.AddWithValue("$secret",grant.Secret);
        if(cmd.ExecuteNonQuery()!=1)return false;
        using var wake=conn.CreateCommand();wake.Transaction=tx;
        wake.CommandText="""
            UPDATE outbox_attempts SET next_retry_at=$now
            WHERE is_sibling=1 AND target_device_id=$target AND status IN ('Queued','Sealed','WaitingProof','Uncertain');
            """;
        wake.Parameters.AddWithValue("$now",now);wake.Parameters.AddWithValue("$target",grant.Issuer);wake.ExecuteNonQuery();
        return true;
    }

    internal byte[]? ReadSiblingCapability(byte[] target,ulong recovery)=>RunRead(conn=>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT c.capability FROM received_sibling_capabilities c JOIN devices d ON d.device_id=c.target_device_id
                JOIN account_meta a ON a.id=1 AND a.hw_recovery_gen=c.recovery_generation
            WHERE c.target_device_id=$target AND c.recovery_generation=$recovery
                AND d.device_id<>a.own_device_id AND a.is_retired=0 AND a.is_frozen=0;
            """;
        cmd.Parameters.AddWithValue("$target",target);cmd.Parameters.AddWithValue("$recovery",checked((long)recovery));
        return cmd.ExecuteScalar() as byte[];
    });

    private static void PruneSiblingCapabilities(SqliteConnection conn,SqliteTransaction tx)
    {
        using var cmd=conn.CreateCommand();cmd.Transaction=tx;
        cmd.CommandText="""
            DELETE FROM owner_grant_outbox WHERE target_device_id NOT IN (SELECT device_id FROM devices)
                OR NOT EXISTS(SELECT 1 FROM account_meta WHERE id=1 AND is_retired=0 AND is_frozen=0);
            DELETE FROM issued_sibling_capabilities WHERE source_device_id NOT IN (SELECT device_id FROM devices)
                OR NOT EXISTS(SELECT 1 FROM account_meta WHERE id=1 AND hw_recovery_gen=recovery_generation AND is_retired=0 AND is_frozen=0);
            DELETE FROM received_sibling_capabilities WHERE target_device_id NOT IN (SELECT device_id FROM devices)
                OR NOT EXISTS(SELECT 1 FROM account_meta WHERE id=1 AND hw_recovery_gen=recovery_generation AND is_retired=0 AND is_frozen=0);
            """;
        cmd.ExecuteNonQuery();
    }
}
