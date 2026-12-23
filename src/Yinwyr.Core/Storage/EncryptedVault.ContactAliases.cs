using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Yinwyr.Core.Storage;

public sealed record PendingContactLink(bool ReplyReady, string Code);
public sealed partial class EncryptedVault
{
    public static bool TryNormalizeContactAlias(string? value, out string? alias)
    {
        alias = value?.Trim();
        if (string.IsNullOrEmpty(alias)) { alias = null; return true; }
        if (alias.Length > 64 || alias.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029' ||
            char.GetUnicodeCategory(c) == UnicodeCategory.Format && c is not ('\u200C' or '\u200D')))
        {
            alias = null;
            return false;
        }
        try { _ = new UTF8Encoding(false, true).GetByteCount(alias); }
        catch (EncoderFallbackException) { alias = null; return false; }
        return true;
    }

    public bool SetContactAlias(ReadOnlySpan<byte> accountId, string? value)
    {
        if (accountId.Length != 32 || !TryNormalizeContactAlias(value, out string? alias)) return false;
        byte[] id = accountId.ToArray();
        return RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT 1 FROM contacts WHERE account_id=$id AND is_friend=1;";
            cmd.Parameters.AddWithValue("$id", id);
            if (cmd.ExecuteScalar() is null) return false;
            cmd.CommandText = alias is null
                ? "DELETE FROM contact_aliases WHERE account_id=$id;"
                : "INSERT INTO contact_aliases(account_id,alias) VALUES($id,$alias) ON CONFLICT(account_id) DO UPDATE SET alias=excluded.alias;";
            if (alias is not null) cmd.Parameters.AddWithValue("$alias", alias);
            cmd.ExecuteNonQuery();
            return true;
        });
    }

    // A connect flow in progress (an invite code or the reply code waiting to be sent)
    // stays in the vault so leaving the page does not throw it away.
    public void SavePendingContactLink(byte[] peerId, bool replyReady, string code, long nowUnixSeconds)
    {
        if (peerId.Length != 32) throw new ArgumentException("Invalid contact id.", nameof(peerId));
        if (string.IsNullOrEmpty(code) || code.Length > 400_000) throw new ArgumentException("Invalid connection code.", nameof(code));
        byte[] id = peerId.ToArray();
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO pending_contact_links(peer_account_id,reply_ready,code,updated_at)
                VALUES($peer,$ready,$code,$ts)
                ON CONFLICT(peer_account_id) DO UPDATE SET
                    reply_ready=excluded.reply_ready, code=excluded.code, updated_at=excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$peer", id);
            cmd.Parameters.AddWithValue("$ready", replyReady ? 1 : 0);
            cmd.Parameters.AddWithValue("$code", code);
            cmd.Parameters.AddWithValue("$ts", nowUnixSeconds);
            cmd.ExecuteNonQuery();
        });
    }

    public PendingContactLink? ReadPendingContactLink(byte[] peerId)
    {
        if (peerId.Length != 32) return null;
        byte[] id = peerId.ToArray();
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT reply_ready,code,updated_at FROM pending_contact_links WHERE peer_account_id=$peer;";
            cmd.Parameters.AddWithValue("$peer", id);
            using var row = cmd.ExecuteReader();
            if (!row.Read()) return null;
            // Links older than a week are dead (the handshake codes inside
            // expire far sooner); treat them as absent instead of reviving.
            if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() - row.GetInt64(2) > 7 * 24 * 3600) return null;
            return new PendingContactLink(row.GetInt64(0) != 0, row.GetString(1));
        });
    }

    public bool ClearPendingContactLink(byte[] peerId)
    {
        if (peerId.Length != 32) return false;
        byte[] id = peerId.ToArray();
        return RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM pending_contact_links WHERE peer_account_id=$peer;";
            cmd.Parameters.AddWithValue("$peer", id);
            return cmd.ExecuteNonQuery() == 1;
        });
    }
    private static Dictionary<string, string> ReadContactAliases(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT account_id,alias FROM contact_aliases;";
        using var reader = cmd.ExecuteReader();
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        while (reader.Read()) aliases.Add(Convert.ToHexString((byte[])reader[0]), (string)reader[1]);
        return aliases;
    }
}
