using Microsoft.Data.Sqlite;

namespace Yinwyr.Core.Storage;

internal sealed record UploadedPackageMaterial(byte[] InitPrivate, byte[] LeafPrivate);

internal sealed record IntroductionOutboxRow(byte[] PeerAccountId, string BodyText, byte[] DeliveryId,
    byte[]? WelcomeBytes, byte[]? PackageBytes, byte[]? GrantBytes, long CreatedAtUnixSeconds);

public sealed partial class EncryptedVault
{
    internal void StoreUploadedPackage(byte[] reference, byte[] initPrivate, byte[] leafPrivate, long now)
    {
        string refHex = Convert.ToHexString(reference);
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO uploaded_key_packages VALUES($ref,$init,$leaf,$now)
                ON CONFLICT(ref_hex) DO NOTHING;
                """;
            cmd.Parameters.AddWithValue("$ref", refHex);
            cmd.Parameters.AddWithValue("$init", initPrivate);
            cmd.Parameters.AddWithValue("$leaf", leafPrivate);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        });
    }

    internal UploadedPackageMaterial? LoadUploadedPackage(byte[] reference)
    {
        string refHex = Convert.ToHexString(reference);
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT init_private,leaf_private FROM uploaded_key_packages WHERE ref_hex=$ref;";
            cmd.Parameters.AddWithValue("$ref", refHex);
            using var r = cmd.ExecuteReader();
            return r.Read() ? new UploadedPackageMaterial((byte[])r[0], (byte[])r[1]) : null;
        });
    }

    internal void DeleteUploadedPackage(byte[] reference)
    {
        string refHex = Convert.ToHexString(reference);
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM uploaded_key_packages WHERE ref_hex=$ref;";
            cmd.Parameters.AddWithValue("$ref", refHex);
            cmd.ExecuteNonQuery();
        });
    }

    internal int CountUploadedPackages() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM uploaded_key_packages;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    });

    internal void UpsertIntroductionOutbox(byte[] peerId, string bodyText, byte[] deliveryId,
        byte[]? welcomeBytes, byte[]? packageBytes, byte[]? grantBytes, long now)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO introduction_outbox VALUES($peer,$body,$delivery,$welcome,$package,$grant,$now)
                ON CONFLICT(peer_account_id) DO UPDATE SET
                    body_text=excluded.body_text,
                    delivery_id=excluded.delivery_id,
                    welcome_bytes=excluded.welcome_bytes,
                    package_bytes=excluded.package_bytes,
                    grant_bytes=excluded.grant_bytes,
                    created_at=excluded.created_at;
                """;
            cmd.Parameters.AddWithValue("$peer", peerId);
            cmd.Parameters.AddWithValue("$body", bodyText);
            cmd.Parameters.AddWithValue("$delivery", deliveryId);
            cmd.Parameters.AddWithValue("$welcome", (object?)welcomeBytes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$package", (object?)packageBytes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$grant", (object?)grantBytes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$now", now);
            cmd.ExecuteNonQuery();
        });
    }

    internal IntroductionOutboxRow? LoadIntroductionOutbox(byte[] peerId) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT peer_account_id,body_text,delivery_id,welcome_bytes,package_bytes,grant_bytes,created_at
            FROM introduction_outbox WHERE peer_account_id=$peer;
            """;
        cmd.Parameters.AddWithValue("$peer", peerId);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new IntroductionOutboxRow(
            (byte[])r[0],
            (string)r[1],
            (byte[])r[2],
            r.IsDBNull(3) ? null : (byte[])r[3],
            r.IsDBNull(4) ? null : (byte[])r[4],
            r.IsDBNull(5) ? null : (byte[])r[5],
            Convert.ToInt64(r[6])) : null;
    });

    internal void DeleteIntroductionOutbox(byte[] peerId) => RunWriteTransaction((conn, tx) =>
        DeleteIntroductionOutboxInTx(conn, tx, peerId));

    internal static void DeleteIntroductionOutboxInTx(SqliteConnection conn, SqliteTransaction tx, byte[] peerId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM introduction_outbox WHERE peer_account_id=$peer;";
        cmd.Parameters.AddWithValue("$peer", peerId);
        cmd.ExecuteNonQuery();
    }

    // Marks the queued first message as sealed while keeping the row (and its
    // stored Welcome) so a canonical introduction can be retried idempotently.
    internal static void MarkIntroductionBodySealedInTx(SqliteConnection conn, SqliteTransaction tx, byte[] peerId)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE introduction_outbox SET body_text='' WHERE peer_account_id=$peer;";
        cmd.Parameters.AddWithValue("$peer", peerId);
        cmd.ExecuteNonQuery();
    }
}
