using System.Security.Cryptography;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Storage;

public sealed partial class EncryptedVault
{
    public Guid SaveLocalSticker(string name, byte[] png)
    {
        LocalSticker.ValidateName(name);
        LocalSticker.ValidatePng(png);
        Guid id = Guid.NewGuid();
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_stickers(id,name,png) SELECT $id,$name,$png
                WHERE (SELECT count(*) FROM local_stickers)<$limit
                    AND (SELECT COALESCE(SUM(length(png)),0) FROM local_stickers)<=$remaining;
                """;
            cmd.Parameters.AddWithValue("$id", id.ToByteArray());
            cmd.Parameters.AddWithValue("$name", name);
            cmd.Parameters.AddWithValue("$png", png);
            cmd.Parameters.AddWithValue("$limit", LocalSticker.MaxCount);
            cmd.Parameters.AddWithValue("$remaining", LocalSticker.MaxLibraryBytes - png.Length);
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("The local sticker library is full.");
        });
        return id;
    }

    public IReadOnlyList<LocalSticker> ListLocalStickers(string search = "", bool favoritesOnly = false)
    {
        if (search.Length > 48) return [];
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT id,name,favorite,last_used FROM local_stickers WHERE $favorites=0 OR favorite=1 ORDER BY last_used DESC,name,id LIMIT $limit;";
            cmd.Parameters.AddWithValue("$favorites", favoritesOnly ? 1 : 0);
            cmd.Parameters.AddWithValue("$limit", LocalSticker.MaxCount);
            using var rows = cmd.ExecuteReader();
            var result = new List<LocalSticker>();
            while (rows.Read())
            {
                string name = rows.GetString(1);
                LocalSticker.ValidateName(name);
                if (name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))
                    result.Add(new(new Guid((byte[])rows[0]), name, rows.GetBoolean(2), rows.GetInt64(3)));
            }
            return result;
        });
    }

    // The caller owns the returned PNG and clears it after use.
    public byte[] ReadLocalSticker(Guid id) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT png FROM local_stickers WHERE id=$id;";
        cmd.Parameters.AddWithValue("$id", id.ToByteArray());
        byte[] png = cmd.ExecuteScalar() as byte[] ?? throw new InvalidOperationException("The sticker is unavailable.");
        try { LocalSticker.ValidatePng(png); return png; }
        catch { CryptographicOperations.ZeroMemory(png); throw; }
    });

    public bool UpdateLocalSticker(Guid id, bool favorite) => ChangeLocalSticker(id,
        "UPDATE local_stickers SET favorite=$favorite WHERE id=$id;", favorite ? 1 : 0);

    public bool MarkLocalStickerUsed(Guid id) => ChangeLocalSticker(id,
        "UPDATE local_stickers SET last_used=$favorite WHERE id=$id;", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    public bool DeleteLocalSticker(Guid id) => ChangeLocalSticker(id, "DELETE FROM local_stickers WHERE id=$id;", null);

    private bool ChangeLocalSticker(Guid id, string sql, long? value) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("$id", id.ToByteArray());
        if (value is not null) cmd.Parameters.AddWithValue("$favorite", value.Value);
        return cmd.ExecuteNonQuery() == 1;
    });
}
