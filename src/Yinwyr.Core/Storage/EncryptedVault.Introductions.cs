using Microsoft.Data.Sqlite;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Storage;

internal sealed record UploadedPackageMaterial(byte[] InitPrivate, byte[] LeafPrivate);

// The next introduction record one person needs from us. Record is null until it can be signed;
// after that every retry sends the same bytes under the same delivery ID. GrantOnly leaves the handshake out.
internal sealed record OutgoingIntroduction(byte[] DeliveryId, byte[]? Record, long RetryAtUnixSeconds, bool GrantOnly = false);

public sealed partial class EncryptedVault
{
    // Stored before the upload, so a Welcome made for the package can always be opened.
    internal void StoreUploadedPackage(byte[] reference, byte[] initPrivate, byte[] leafPrivate, byte[] package, long now) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO uploaded_key_packages(ref_hex,init_private,leaf_private,created_at,pending_upload)
            VALUES($ref,$init,$leaf,$now,$package);
            """;
        cmd.Parameters.AddWithValue("$ref", Convert.ToHexString(reference));
        cmd.Parameters.AddWithValue("$init", initPrivate);
        cmd.Parameters.AddWithValue("$leaf", leafPrivate);
        cmd.Parameters.AddWithValue("$package", package);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
    });

    internal List<(byte[] Reference, byte[] PackageBytes, long CreatedAt)> LoadPendingPackageUploads(int limit) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT ref_hex,pending_upload,created_at FROM uploaded_key_packages
            WHERE pending_upload IS NOT NULL ORDER BY created_at,ref_hex LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        var pending = new List<(byte[], byte[], long)>();
        using var rows = cmd.ExecuteReader();
        while (rows.Read()) pending.Add((Convert.FromHexString(rows.GetString(0)), (byte[])rows[1], rows.GetInt64(2)));
        return pending;
    });

    internal void FinishPackageUpload(IEnumerable<byte[]> references) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE uploaded_key_packages SET pending_upload=NULL WHERE ref_hex=$ref;";
        var reference = cmd.Parameters.Add("$ref", SqliteType.Text);
        foreach (var bytes in references)
        {
            reference.Value = Convert.ToHexString(bytes);
            cmd.ExecuteNonQuery();
        }
    });

    internal UploadedPackageMaterial? LoadUploadedPackage(byte[] reference) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT init_private,leaf_private FROM uploaded_key_packages WHERE ref_hex=$ref;";
        cmd.Parameters.AddWithValue("$ref", Convert.ToHexString(reference));
        using var r = cmd.ExecuteReader();
        return r.Read() ? new UploadedPackageMaterial((byte[])r[0], (byte[])r[1]) : null;
    });

    internal void DeleteUploadedPackage(byte[] reference) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM uploaded_key_packages WHERE ref_hex=$ref;";
        cmd.Parameters.AddWithValue("$ref", Convert.ToHexString(reference));
        cmd.ExecuteNonQuery();
    });

    internal bool KeyPackageStockCheckedSince(long time) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM uploaded_key_packages WHERE checked_at>=$time);";
        cmd.Parameters.AddWithValue("$time", time);
        return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
    });

    internal int CountUploadedPackages() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM uploaded_key_packages;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    });

    internal void SetKeyPackageStockChecked(long time) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE uploaded_key_packages SET checked_at=$time;";
        cmd.Parameters.AddWithValue("$time", time);
        cmd.ExecuteNonQuery();
    });

    internal void DeletePackagesCreatedBefore(long time) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM uploaded_key_packages WHERE created_at<$time;";
        cmd.Parameters.AddWithValue("$time", time);
        cmd.ExecuteNonQuery();
    });

    internal void SaveOutgoingIntroduction(byte[] peerId, OutgoingIntroduction outgoing) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO outgoing_introductions(peer_account_id,delivery_id,record,retry_at,grant_only) VALUES($peer,$delivery,$record,$retry,$grant)
            ON CONFLICT(peer_account_id) DO UPDATE SET
                delivery_id=excluded.delivery_id,record=excluded.record,retry_at=excluded.retry_at,grant_only=excluded.grant_only;
            """;
        cmd.Parameters.AddWithValue("$peer", peerId);
        cmd.Parameters.AddWithValue("$delivery", outgoing.DeliveryId);
        cmd.Parameters.AddWithValue("$record", (object?)outgoing.Record ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$retry", outgoing.RetryAtUnixSeconds);
        cmd.Parameters.AddWithValue("$grant", outgoing.GrantOnly ? 1 : 0);
        cmd.ExecuteNonQuery();
    });

    internal OutgoingIntroduction? LoadOutgoingIntroduction(byte[] peerId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT delivery_id,record,retry_at,grant_only FROM outgoing_introductions WHERE peer_account_id=$peer;";
        cmd.Parameters.AddWithValue("$peer", peerId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new OutgoingIntroduction((byte[])r[0], r.IsDBNull(1) ? null : (byte[])r[1], r.GetInt64(2), r.GetBoolean(3)) : null;
    });

    internal void DeleteOutgoingIntroduction(byte[] peerId) => RunWriteTransaction((conn, tx) =>
        DeleteOutgoingIntroductionInTx(conn, tx, peerId));

    private static void DeleteOutgoingIntroductionInTx(SqliteConnection conn, SqliteTransaction tx, byte[] peerId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM outgoing_introductions WHERE peer_account_id=$peer;";
        cmd.Parameters.AddWithValue("$peer", peerId);
        cmd.ExecuteNonQuery();
    }

    // Opens the local chat with a pinned contact, before there may be a group to send in. Works offline.
    public string OpenDirectChat(byte[] peerId, long now)
    {
        if (FindContact(peerId)?.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned))
            throw new InvalidOperationException("This contact can't be messaged.");
        var own = ControlChainState.ReplayLog(LoadControlLog());
        var peer = ControlChainState.ReplayLog(LoadPeerControlLog(peerId));
        byte[] groupId = PairingCeremony.DeriveCanonicalDirectGroupId(own.AccountId, peer.AccountId, own.RecoveryGeneration, peer.RecoveryGeneration);
        string chatId = Convert.ToHexString(groupId);
        RunWriteTransaction((conn, tx) =>
        {
            EnsureConversationInternal(conn, tx, new StoredConversation(chatId, peer.AccountId, groupId, false, false, false, now));
            RevealConversationInTx(conn, tx, chatId);
        });
        return chatId;
    }

    // A chat someone else started stays out of the list until their first message can be read.
    internal void AddHiddenConversation(byte[] peerId, byte[] groupId, long now) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO conversations(chat_id,peer_account_id,group_id_hex,is_pinned,is_muted,is_archived,last_activity,is_hidden_local)
            VALUES($chat,$peer,$chat,0,0,0,$now,1) ON CONFLICT DO NOTHING;
            """;
        cmd.Parameters.AddWithValue("$chat", Convert.ToHexString(groupId));
        cmd.Parameters.AddWithValue("$peer", peerId);
        cmd.Parameters.AddWithValue("$now", now);
        cmd.ExecuteNonQuery();
    });

    internal bool HasPendingSends(string chatId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT EXISTS(SELECT 1 FROM pending_text_sends WHERE chat_id=$chat AND delivery_state<>$failed)
                OR EXISTS(SELECT 1 FROM pending_attachment_sends WHERE chat_id=$chat AND delivery_state<>$failed);
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
        return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
    });

    internal bool FailPendingSends(string chatId, string reason) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            UPDATE pending_text_sends SET delivery_state=$failed,reason=$reason WHERE chat_id=$chat AND delivery_state<>$failed;
            UPDATE pending_attachment_sends SET delivery_state=$failed,reason=$reason WHERE chat_id=$chat AND delivery_state<>$failed;
            """;
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$reason", reason);
        cmd.Parameters.AddWithValue("$failed", (int)MessageDeliveryState.Failed);
        return cmd.ExecuteNonQuery() > 0;
    });

    // True once a message from this person has been opened, which proves they joined the group.
    internal bool HasMessageFrom(byte[] peerId, string chatId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM events WHERE chat_id=$chat AND author_account_id=$peer);";
        cmd.Parameters.AddWithValue("$chat", chatId);
        cmd.Parameters.AddWithValue("$peer", peerId);
        return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
    });

    // Contacts to receive from. A chat the user deleted here stays in the list, so a new message can bring it back.
    internal IReadOnlyList<byte[]> LoadDirectPeerIds() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT p.account_id FROM contacts p WHERE p.trust_state IN ($verified,$pinned) AND EXISTS
                (SELECT 1 FROM conversations c WHERE c.peer_account_id=p.account_id AND c.conversation_kind=0)
            ORDER BY p.account_id;
            """;
        cmd.Parameters.AddWithValue("$verified", (int)FriendTrustState.Verified);
        cmd.Parameters.AddWithValue("$pinned", (int)FriendTrustState.Pinned);
        var peers = new List<byte[]>();
        using var r = cmd.ExecuteReader();
        while (r.Read()) peers.Add((byte[])r[0]);
        return peers;
    });
}
