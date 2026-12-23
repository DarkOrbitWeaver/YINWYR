using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Yinwyr.Core.Storage;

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
