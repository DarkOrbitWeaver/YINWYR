namespace Yinwyr.Core.Storage;

public sealed record LocalStorageUsage(long VaultBytes, int DownloadCount, long DownloadBytes, long CacheRevision);

public sealed partial class EncryptedVault
{
    private const string IncomingDownloadQuery = """
        FROM message_attachment_chunks c JOIN events e ON e.event_id=c.event_id
            JOIN account_meta a ON a.id=1 AND e.author_account_id<>a.account_id
        """;

    public LocalStorageUsage ReadLocalStorageUsage() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(DISTINCT c.event_id),COALESCE(SUM(length(c.ciphertext)),0) " + IncomingDownloadQuery;
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) throw new InvalidOperationException("Couldn’t read download usage.");
        int count = reader.GetInt32(0);
        long bytes = reader.GetInt64(1);
        reader.Close();
        cmd.CommandText = "SELECT revision FROM download_cache_state WHERE id=1;";
        long revision = Convert.ToInt64(cmd.ExecuteScalar());
        return new LocalStorageUsage(new FileInfo(dbPath).Length, count, bytes, revision);
    });

    internal long ReadDownloadCacheEpoch() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT epoch FROM download_cache_state WHERE id=1;";
        return Convert.ToInt64(cmd.ExecuteScalar());
    });

    public bool ClearDownloadedAttachments(long expectedRevision) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT revision FROM download_cache_state WHERE id=1;";
        if (Convert.ToInt64(cmd.ExecuteScalar()) != expectedRevision) return false;
        cmd.CommandText = "DELETE FROM message_attachment_chunks WHERE event_id IN (SELECT c.event_id " + IncomingDownloadQuery + ");";
        cmd.ExecuteNonQuery();
        cmd.CommandText = "UPDATE download_cache_state SET epoch=epoch+1,revision=revision+1 WHERE id=1 AND epoch<9223372036854775807 AND revision<9223372036854775807;";
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Download cache state is unavailable.");
        return true;
    });

    private static void RecordDownloadCacheChangeInTx(Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction tx, long expectedEpoch)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE download_cache_state SET revision=revision+1 WHERE id=1 AND epoch=$epoch AND revision<9223372036854775807;";
        cmd.Parameters.AddWithValue("$epoch", expectedEpoch);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Downloads were cleared while this file was loading.");
    }
}
