using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Storage;

internal sealed record PendingDirectSetup(byte[] Request, byte[]? InitPrivate, byte[]? LeafPrivate,
    byte[]? Response, bool Completed) : IDisposable
{
    public void Dispose()
    {
        if (InitPrivate is not null) CryptographicOperations.ZeroMemory(InitPrivate);
        if (LeafPrivate is not null) CryptographicOperations.ZeroMemory(LeafPrivate);
    }
}

public sealed partial class EncryptedVault
{
    internal PendingDirectSetup? LoadDirectSetup(byte[] peerId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT request_bytes,package_init_private,package_leaf_private,response_bytes,completed FROM direct_setup WHERE peer_account_id=$id;";
        cmd.Parameters.AddWithValue("$id", peerId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new PendingDirectSetup((byte[])r[0], r.IsDBNull(1)?null:(byte[])r[1],
            r.IsDBNull(2)?null:(byte[])r[2], r.IsDBNull(3)?null:(byte[])r[3],r.GetInt64(4)==1):null;
    });

    internal void StageDirectRequest(byte[] peerId, byte[] request, MlsKeyPackageBundle package)
    {
        byte[] init=package.InitPrivateKey.ToArray(),leaf=package.EncryptionPrivateKey.ToArray();
        try
        {
            RunWriteTransaction((conn,tx)=>
            {
                using var cmd=conn.CreateCommand();
                cmd.Transaction=tx;
                // An introduction record that carried the request this one replaces is out of date too.
                cmd.CommandText="""
                    DELETE FROM direct_setup WHERE peer_account_id=$peer AND completed=0;
                    INSERT INTO direct_setup VALUES($peer,$request,$init,$leaf,NULL,0);
                    DELETE FROM outgoing_introductions WHERE peer_account_id=$peer;
                    """;
                cmd.Parameters.AddWithValue("$peer",peerId);
                cmd.Parameters.AddWithValue("$request",request);
                cmd.Parameters.AddWithValue("$init",init);
                cmd.Parameters.AddWithValue("$leaf",leaf);
                cmd.ExecuteNonQuery();
            });
        }
        finally { CryptographicOperations.ZeroMemory(init); CryptographicOperations.ZeroMemory(leaf); }
    }

    internal void CommitDirectSetup(ControlChainState own, ControlChainState peer,
        byte[] request, byte[] response, byte[] packageReference, MlsGroupSession session,
        bool isCreator, long now,bool orderedAdmission=false,bool replace=false)
    {
        byte[] groupId=PairingCeremony.DeriveCanonicalDirectGroupId(own.AccountId,peer.AccountId,own.RecoveryGeneration,peer.RecoveryGeneration);
        if(!session.GroupContext.GroupId.AsSpan().SequenceEqual(groupId)||(orderedAdmission ? isCreator||session.GroupContext.Epoch<2 : session.GroupContext.Epoch!=1) ||
            session.HasPreviousReceiveState || session.ActiveSavedReceiveKeyCount!=0 ||
            !Messaging.MessagingEngine.ValidateGroupMembershipAgainstRosters(session,own,peer,out _))
            throw new CryptographicException("Direct conversation group does not match verified identities.");
        byte[] snapshot=session.ExportSnapshot();
        string gid=Convert.ToHexString(groupId);
        try
        {
            RunWriteTransaction((conn,tx)=>
            {
                using var check=conn.CreateCommand();
                check.Transaction=tx;
                check.CommandText="""
                    SELECT a.account_id,a.head_digest,a.is_retired,a.is_frozen,c.recovery_pub,c.trust_state,p.head_digest
                    FROM account_meta a JOIN contacts c ON c.account_id=$peer
                    JOIN peer_authority p ON p.account_id=c.account_id WHERE a.id=1;
                    """;
                check.Parameters.AddWithValue("$peer",peer.AccountId);
                using var r=check.ExecuteReader();
                if(!r.Read() || !((byte[])r[0]).AsSpan().SequenceEqual(own.AccountId) ||
                    !((byte[])r[1]).AsSpan().SequenceEqual(own.HeadDigest) || r.GetInt64(2)!=0 || r.GetInt64(3)!=0 ||
                    !((byte[])r[4]).AsSpan().SequenceEqual(peer.RootIdentityMaterial) ||
                    (FriendTrustState)r.GetInt64(5) is not (FriendTrustState.Verified or FriendTrustState.Pinned) ||
                    !((byte[])r[6]).AsSpan().SequenceEqual(peer.HeadDigest))
                    throw new CryptographicException("Direct setup authority changed.");
                r.Close();
                using var consume=conn.CreateCommand();
                consume.Transaction=tx;
                consume.CommandText="INSERT INTO consumed_key_packages(ref_hex,consumed_at) VALUES($ref,$now) ON CONFLICT DO NOTHING;";
                consume.Parameters.AddWithValue("$ref",Convert.ToHexString(packageReference));
                consume.Parameters.AddWithValue("$now",now);
                if(consume.ExecuteNonQuery()!=1)throw new CryptographicException("This KeyPackage was already used.");
                if(replace)RemoveUnjoinedGroupInTx(conn,tx,peer.AccountId,gid);
                EnforceSavedKeyBudgetInternal(conn,tx,gid,0,0);
                using var store=conn.CreateCommand();
                store.Transaction=tx;
                store.CommandText="""
                    DELETE FROM mls_previous_epochs WHERE group_id_hex=$gid;
                    INSERT INTO mls_groups(group_id_hex,epoch,state_blob,sent_since_update,last_update_at,updated_at,saved_key_count)
                    VALUES($gid,$epoch,$blob,0,$now,$now,0);
                    """;
                store.Parameters.AddWithValue("$gid",gid);
                store.Parameters.AddWithValue("$epoch",checked((long)session.GroupContext.Epoch));
                store.Parameters.AddWithValue("$blob",snapshot);
                store.Parameters.AddWithValue("$now",now);
                store.ExecuteNonQuery();
                EnsureConversationInternal(conn,tx,new StoredConversation(gid,peer.AccountId,groupId,false,false,false,now));
                using var setup=conn.CreateCommand();
                setup.Transaction=tx;
                setup.CommandText=isCreator?
                    "INSERT INTO direct_setup VALUES($peer,$request,NULL,NULL,$response,1);":
                    """
                    UPDATE direct_setup SET response_bytes=$response,completed=1,
                        package_init_private=NULL,package_leaf_private=NULL
                    WHERE peer_account_id=$peer AND request_bytes=$request AND completed=0;
                    """;
                setup.Parameters.AddWithValue("$peer",peer.AccountId);
                setup.Parameters.AddWithValue("$request",request);
                setup.Parameters.AddWithValue("$response",response);
                if(setup.ExecuteNonQuery()!=1)
                {
                    if(isCreator) throw new InvalidOperationException("Direct setup changed.");
                    // Joining from their Welcome. A request of ours that crossed with it is no longer needed.
                    using var insertSetup=conn.CreateCommand();
                    insertSetup.Transaction=tx;
                    insertSetup.CommandText="""
                        DELETE FROM direct_setup WHERE peer_account_id=$peer AND completed=0;
                        INSERT INTO direct_setup VALUES($peer,$request,NULL,NULL,$response,1);
                        """;
                    insertSetup.Parameters.AddWithValue("$peer",peer.AccountId);
                    insertSetup.Parameters.AddWithValue("$request",request);
                    insertSetup.Parameters.AddWithValue("$response",response);
                    insertSetup.ExecuteNonQuery();
                }
            });
        }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
    }

    // The other person never joined this group, so nothing sealed for it can ever be read.
    private static void RemoveUnjoinedGroupInTx(SqliteConnection conn, SqliteTransaction tx, byte[] peerId, string groupIdHex)
    {
        using var affected = conn.CreateCommand();
        affected.Transaction = tx;
        affected.CommandText = "SELECT DISTINCT event_id FROM outbox_attempts WHERE hex(group_id)=$gid;";
        affected.Parameters.AddWithValue("$gid", groupIdHex);
        var eventIds = new List<string>();
        using (var rows = affected.ExecuteReader())
            while (rows.Read()) eventIds.Add(rows.GetString(0));
        using var remove = conn.CreateCommand();
        remove.Transaction = tx;
        remove.CommandText = """
            UPDATE outbox_attempts SET status='Expired' WHERE hex(group_id)=$gid;
            DELETE FROM direct_setup WHERE peer_account_id=$peer;
            DELETE FROM mls_groups WHERE group_id_hex=$gid;
            """;
        remove.Parameters.AddWithValue("$gid", groupIdHex);
        remove.Parameters.AddWithValue("$peer", peerId);
        remove.ExecuteNonQuery();
        foreach (string eventId in eventIds) RecomputeEventDeliveryStateInternal(conn, tx, eventId);
    }
}
