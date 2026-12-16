using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Storage;

internal sealed record LinkedOwnerPackage(byte[] Admission, byte[] Package, byte[] InitPrivate, byte[] LeafPrivate) : IDisposable
{
    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(InitPrivate);
        CryptographicOperations.ZeroMemory(LeafPrivate);
    }
}

internal sealed record StoredOwnerWelcome(byte[] Admission, byte[] Record);
internal sealed record OrderedGroupWelcome(byte[] Authorization,byte[] PackageReference,byte[] Record);
internal sealed record StoredOrderedWelcome(byte[] Record,bool Committed);

public sealed partial class EncryptedVault
{
    internal LinkedOwnerPackage? LoadLinkedOwnerPackage() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT l.admission_digest,l.package_bytes,l.package_init_private,l.package_leaf_private
            FROM linked_enrollment l JOIN account_enrollment e ON e.id=l.id
            WHERE l.id=1 AND e.is_confirmed=1;
            """;
        using var r = cmd.ExecuteReader();
        return r.Read() ? new LinkedOwnerPackage((byte[])r[0],(byte[])r[1],(byte[])r[2],(byte[])r[3]) : null;
    });

    internal StoredOwnerWelcome? LoadOwnerWelcome(byte[] groupId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT admission_digest,signed_welcome FROM owner_group_bootstrap WHERE group_id_hex=$gid;";
        cmd.Parameters.AddWithValue("$gid", Convert.ToHexString(groupId));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new StoredOwnerWelcome((byte[])r[0],(byte[])r[1]) : null;
    });

    internal StoredOrderedWelcome? LoadOrderedWelcome(byte[] gid,byte[] admission)=>RunRead(conn=>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT signed_welcome,is_committed FROM ordered_group_welcomes WHERE group_id_hex=$gid AND authorization_digest=$admission;";
        cmd.Parameters.AddWithValue("$gid",Convert.ToHexString(gid));
        cmd.Parameters.AddWithValue("$admission",admission);
        using var r=cmd.ExecuteReader();
        return r.Read()?new StoredOrderedWelcome((byte[])r[0],r.GetInt64(1)==1):null;
    });

    internal void CommitOwnerBootstrap(ControlChainState chain, FreshnessDecision proof, byte[] ownDevice,
        byte[] admission, byte[] target, byte[] packageReference, byte[] record, MlsGroupSession session,
        bool creator, long now)
    {
        if (!proof.IsCurrentFor(chain, now) || (creator ? session.GroupContext.Epoch!=1 : session.GroupContext.Epoch==0) ||
            session.HasPreviousReceiveState || session.ActiveSavedReceiveKeyCount!=0 ||
            !OwnerGroupAdmission.MatchesRoster(session, chain, ownDevice) ||
            creator == ownDevice.AsSpan().SequenceEqual(target))
            throw new CryptographicException("Owner-group bootstrap authority mismatch.");
        if(!OwnerGroupAdmission.Verify(record, chain, admission, target, packageReference).Matches(session))
            throw new CryptographicException("Welcome does not match the joined epoch.");
        string gid = Convert.ToHexString(session.GroupContext.GroupId);
        byte[] snapshot = session.ExportSnapshot();
        try
        {
            RunWriteTransaction((conn, tx) =>
            {
                using var check = conn.CreateCommand();
                check.Transaction = tx;
                check.CommandText = """
                    SELECT a.account_id,a.own_device_id,a.head_digest,a.is_approving_device,a.is_retired,a.is_frozen
                    FROM account_meta a JOIN account_enrollment e ON e.id=a.id WHERE a.id=1 AND e.is_confirmed=1;
                    """;
                using var r = check.ExecuteReader();
                if (!r.Read() || !((byte[])r[0]).AsSpan().SequenceEqual(chain.AccountId) ||
                    !((byte[])r[1]).AsSpan().SequenceEqual(ownDevice) ||
                    !((byte[])r[2]).AsSpan().SequenceEqual(chain.HeadDigest) ||
                    (r.GetInt64(3)==1)!=creator || r.GetInt64(4)!=0 || r.GetInt64(5)!=0)
                    throw new CryptographicException("Owner-group authority changed.");
                r.Close();

                EnforceSavedKeyBudgetInternal(conn, tx, gid, 0, 0);
                using var store = conn.CreateCommand();
                store.Transaction = tx;
                store.CommandText = """
                    DELETE FROM mls_previous_epochs WHERE group_id_hex=$gid;
                    INSERT INTO consumed_key_packages(ref_hex,consumed_at) VALUES($ref,$now);
                    INSERT INTO mls_groups(group_id_hex,epoch,state_blob,sent_since_update,last_update_at,updated_at,saved_key_count)
                    VALUES($gid,$epoch,$blob,0,$now,$now,0);
                    INSERT INTO owner_group_bootstrap VALUES($gid,$admission,$welcome);
                    """;
                store.Parameters.AddWithValue("$ref",Convert.ToHexString(packageReference));
                store.Parameters.AddWithValue("$now",now);
                store.Parameters.AddWithValue("$gid",gid);
                store.Parameters.AddWithValue("$blob",snapshot);
                store.Parameters.AddWithValue("$epoch",checked((long)session.GroupContext.Epoch));
                store.Parameters.AddWithValue("$admission",admission);
                store.Parameters.AddWithValue("$welcome",record);
                store.ExecuteNonQuery();
                if (!creator)
                {
                    using var consume = conn.CreateCommand();
                    consume.Transaction = tx;
                    consume.CommandText = "DELETE FROM linked_enrollment WHERE id=1 AND admission_digest=$admission;";
                    consume.Parameters.AddWithValue("$admission",admission);
                    if (consume.ExecuteNonQuery()!=1) throw new InvalidOperationException("Linked package changed.");
                }
            });
        }
        finally { CryptographicOperations.ZeroMemory(snapshot); }
    }
}
