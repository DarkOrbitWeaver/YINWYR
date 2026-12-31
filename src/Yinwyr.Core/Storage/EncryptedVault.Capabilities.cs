using System.Security.Cryptography;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Storage;

internal sealed record IssuedMailboxCapability(byte[] Id,ulong Generation,byte[] Secret,bool Active,bool Confirmed,ulong PeerRecoveryGeneration=1):IDisposable
{
    public void Dispose()=>CryptographicOperations.ZeroMemory(Secret);
}

public sealed partial class EncryptedVault
{
    internal IssuedMailboxCapability? LoadIssuedCapability(byte[] peerId)=>RunRead(conn=>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT c.capability_id,c.generation,c.capability,c.is_active,c.is_confirmed,COALESCE(g.peer_generation,1) FROM issued_mailbox_capabilities c LEFT JOIN issued_mailbox_peer_generations g ON g.peer_account_id=c.peer_account_id WHERE c.peer_account_id=$id;";
        cmd.Parameters.AddWithValue("$id",peerId);
        using var r=cmd.ExecuteReader();
        return r.Read()?new IssuedMailboxCapability((byte[])r[0],checked((ulong)r.GetInt64(1)),(byte[])r[2],r.GetInt64(3)==1,r.GetInt64(4)==1,checked((ulong)r.GetInt64(5))):null;
    });

    // Blocked while the service couldn't be reached, so their grant still works there.
    internal IReadOnlyList<byte[]> LoadBlockedPeersWithGrant() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT m.peer_account_id FROM issued_mailbox_capabilities m JOIN contacts c ON c.account_id=m.peer_account_id
            WHERE c.trust_state=$blocked AND (m.is_active=1 OR m.is_confirmed=0);
            """;
        cmd.Parameters.AddWithValue("$blocked", (int)FriendTrustState.Blocked);
        var peers = new List<byte[]>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) peers.Add((byte[])r[0]);
        return peers;
    });

    internal void StageIssuedCapability(byte[] peerId,IssuedMailboxCapability? prior,IssuedMailboxCapability next)
    {
        if(next.Confirmed || next.Id.Length!=16 || next.Secret.Length!=32 ||
            (prior is null ? next.Generation!=1 || !next.Active :
                !prior.Confirmed || !prior.Id.AsSpan().SequenceEqual(next.Id) || next.Generation!=checked(prior.Generation+1)))
            throw new InvalidDataException("Invalid capability transition.");
        RunWriteTransaction((conn,tx)=>
        {
            using var cmd=conn.CreateCommand();
            cmd.Transaction=tx;
            cmd.CommandText=prior is null?"""
                INSERT INTO issued_mailbox_capabilities VALUES($peer,$id,$gen,$secret,$active,0);
                """:"""
                UPDATE issued_mailbox_capabilities SET generation=$gen,capability=$secret,is_active=$active,is_confirmed=0
                  WHERE peer_account_id=$peer AND capability_id=$id AND generation=$previous AND is_confirmed=1;
                """;
            cmd.Parameters.AddWithValue("$peer",peerId);
            cmd.Parameters.AddWithValue("$id",next.Id);
            cmd.Parameters.AddWithValue("$gen",checked((long)next.Generation));
            cmd.Parameters.AddWithValue("$secret",next.Secret);
            cmd.Parameters.AddWithValue("$active",next.Active?1:0);
            if(prior is not null)cmd.Parameters.AddWithValue("$previous",checked((long)prior.Generation));
            if(cmd.ExecuteNonQuery()!=1)throw new InvalidDataException("Capability state changed.");
            using var gen=conn.CreateCommand();gen.Transaction=tx;
            gen.CommandText="INSERT INTO issued_mailbox_peer_generations VALUES($peer,$gen) ON CONFLICT(peer_account_id) DO UPDATE SET peer_generation=excluded.peer_generation;";
            gen.Parameters.AddWithValue("$peer",peerId);gen.Parameters.AddWithValue("$gen",checked((long)next.PeerRecoveryGeneration));gen.ExecuteNonQuery();
        });
    }

    internal void ConfirmIssuedCapability(byte[] peerId,IssuedMailboxCapability capability)=>RunWriteTransaction((conn,tx)=>
    {
        using var cmd=conn.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            UPDATE issued_mailbox_capabilities SET is_confirmed=1 WHERE peer_account_id=$peer AND capability_id=$id
                AND generation=$gen AND capability=$secret AND is_active=$active;
            """;
        cmd.Parameters.AddWithValue("$peer",peerId);
        cmd.Parameters.AddWithValue("$id",capability.Id);
        cmd.Parameters.AddWithValue("$gen",checked((long)capability.Generation));
        cmd.Parameters.AddWithValue("$secret",capability.Secret);
        cmd.Parameters.AddWithValue("$active",capability.Active?1:0);
        if(cmd.ExecuteNonQuery()!=1)throw new InvalidDataException("Capability confirmation mismatch.");
    });

    // Returns true for the first grant from that device.
    public bool ApplyVerifiedMailboxGrant(byte[] signedGrant,ControlChainState own,ControlChainState peer,
        FreshnessDecision ownProof,FreshnessDecision peerProof,long now)
    {
        if(!ownProof.IsCurrentFor(own,now)||!peerProof.IsCurrentFor(peer,now))
            throw new CryptographicException("Current authority proofs required.");
        var grant=MailboxCapabilityGrant.Verify(signedGrant,peer,own.AccountId,own.RecoveryGeneration);
        try
        {
            return RunWriteTransaction((conn,tx)=>
            {
                using var check=conn.CreateCommand();
                check.Transaction=tx;
                check.CommandText="""
                    SELECT c.recovery_pub,c.trust_state,a.account_id,a.head_digest,a.is_retired,a.is_frozen
                    FROM contacts c CROSS JOIN account_meta a WHERE c.account_id=$peer AND a.id=1;
                    """;
                check.Parameters.AddWithValue("$peer",peer.AccountId);
                using var r=check.ExecuteReader();
                if(!r.Read()||!((byte[])r[0]).AsSpan().SequenceEqual(peer.RootIdentityMaterial)||
                    (FriendTrustState)r.GetInt64(1) is not (FriendTrustState.Verified or FriendTrustState.Pinned)||
                    !((byte[])r[2]).AsSpan().SequenceEqual(own.AccountId)||
                    !((byte[])r[3]).AsSpan().SequenceEqual(own.HeadDigest)||r.GetInt64(4)!=0||r.GetInt64(5)!=0)
                    throw new CryptographicException("Mailbox grant does not match the pinned contact.");
                r.Close();
                using var known=conn.CreateCommand();
                known.Transaction=tx;
                known.CommandText="SELECT 1 FROM received_mailbox_capabilities WHERE peer_account_id=$peer AND peer_device_id=$device;";
                known.Parameters.AddWithValue("$peer",peer.AccountId);
                known.Parameters.AddWithValue("$device",grant.IssuerDeviceId);
                bool first=known.ExecuteScalar() is null;
                using var cmd=conn.CreateCommand();
                cmd.Transaction=tx;
                // Same generation is accepted only for the same capability bytes.
                // ML-DSA signatures may be randomized, so the signature digest is
                // evidence, not the identity of an idempotent grant.
                cmd.CommandText="""
                    INSERT INTO received_mailbox_capabilities VALUES($peer,$device,$id,$gen,$recovery,$cap,$digest)
                    ON CONFLICT(peer_account_id,peer_device_id) DO UPDATE SET generation=excluded.generation,
                        capability=excluded.capability,grant_digest=excluded.grant_digest
                    WHERE received_mailbox_capabilities.capability_id=excluded.capability_id
                      AND received_mailbox_capabilities.recovery_generation=excluded.recovery_generation
                      AND (excluded.generation>received_mailbox_capabilities.generation OR
                        (excluded.generation=received_mailbox_capabilities.generation AND excluded.capability=received_mailbox_capabilities.capability));
                    """;
                cmd.Parameters.AddWithValue("$peer",peer.AccountId);
                cmd.Parameters.AddWithValue("$device",grant.IssuerDeviceId);
                cmd.Parameters.AddWithValue("$id",grant.CapabilityId);
                cmd.Parameters.AddWithValue("$gen",checked((long)grant.Generation));
                cmd.Parameters.AddWithValue("$recovery",checked((long)grant.RecoveryGeneration));
                cmd.Parameters.AddWithValue("$cap",grant.Capability);
                cmd.Parameters.AddWithValue("$digest",SHA384.HashData(signedGrant));
                if(cmd.ExecuteNonQuery()!=1)throw new CryptographicException("Mailbox capability rollback or slot conflict.");
                return first;
            });
        }
        finally{CryptographicOperations.ZeroMemory(grant.Capability);}
    }

    internal byte[]? ReadPeerMailboxCapability(byte[] peerId,byte[] deviceId,ulong recoveryGeneration)=>RunRead(conn=>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT m.capability FROM received_mailbox_capabilities m JOIN contacts c ON c.account_id=m.peer_account_id
              WHERE m.peer_account_id=$peer AND m.peer_device_id=$device AND m.recovery_generation=$gen AND c.trust_state IN ($verified,$pinned);
            """;
        cmd.Parameters.AddWithValue("$peer",peerId);
        cmd.Parameters.AddWithValue("$device",deviceId);
        cmd.Parameters.AddWithValue("$gen",checked((long)recoveryGeneration));
        cmd.Parameters.AddWithValue("$verified",(int)FriendTrustState.Verified);
        cmd.Parameters.AddWithValue("$pinned",(int)FriendTrustState.Pinned);
        return cmd.ExecuteScalar() as byte[];
    });
}
