namespace Yinwyr.Core.Storage;

public readonly record struct AppearancePreferences(int TextPercent, bool EnterToSend, bool ReduceMotion, string Theme = "dark");

public enum ChatWallpaperKind { Theme, Plain, Moontrail, Snowfield, NightPines, Custom }

public sealed record ChatWallpaperPreference(ChatWallpaperKind Kind, byte[]? Image = null);

public sealed partial class EncryptedVault
{
    public const int MaxWallpaperImageBytes = 2 * 1024 * 1024;

    public ChatWallpaperPreference ReadChatWallpaper() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT kind, image, length(image) FROM local_chat_wallpaper WHERE id=1;";
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return new ChatWallpaperPreference(ChatWallpaperKind.Theme);
        var kind = (ChatWallpaperKind)row.GetInt32(0);
        if (!Enum.IsDefined(kind)) return new ChatWallpaperPreference(ChatWallpaperKind.Theme);
        if (kind != ChatWallpaperKind.Custom) return new ChatWallpaperPreference(kind);
        if (row.IsDBNull(2) || row.GetInt64(2) is < 4 or > MaxWallpaperImageBytes)
            return new ChatWallpaperPreference(ChatWallpaperKind.Theme);
        return new ChatWallpaperPreference(kind, row.GetFieldValue<byte[]>(1));
    });

    public void SaveChatWallpaper(ChatWallpaperPreference wallpaper)
    {
        if (!Enum.IsDefined(wallpaper.Kind) ||
            (wallpaper.Kind == ChatWallpaperKind.Custom
                ? wallpaper.Image is not { Length: >= 4 and <= MaxWallpaperImageBytes } image ||
                    !image.AsSpan().StartsWith(new byte[] { 0xff, 0xd8, 0xff })
                : wallpaper.Image is not null))
            throw new ArgumentException("Invalid chat wallpaper.", nameof(wallpaper));

        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_chat_wallpaper(id, kind, image) VALUES(1, $kind, $image)
                ON CONFLICT(id) DO UPDATE SET kind=excluded.kind, image=excluded.image;
                """;
            cmd.Parameters.AddWithValue("$kind", (int)wallpaper.Kind);
            cmd.Parameters.AddWithValue("$image", (object?)wallpaper.Image ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        });
    }

    public AppearancePreferences ReadAppearance() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT text_percent, enter_to_send, reduce_motion, theme FROM local_appearance WHERE id=1;";
        using var row = cmd.ExecuteReader();
        return row.Read() ? new AppearancePreferences(row.GetInt32(0), row.GetBoolean(1), row.GetBoolean(2), row.GetString(3))
            : new AppearancePreferences(100, true, false, "dark");
    });

    public void SaveAppearance(AppearancePreferences appearance)
    {
        if (appearance.TextPercent is not (100 or 115 or 130))
            throw new ArgumentOutOfRangeException(nameof(appearance));
        if (appearance.Theme is not ("dark" or "snow"))
            throw new ArgumentOutOfRangeException(nameof(appearance));

        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_appearance(id, text_percent, enter_to_send, reduce_motion, theme)
                VALUES(1, $size, $enter, $motion, $theme)
                ON CONFLICT(id) DO UPDATE SET text_percent=excluded.text_percent,
                    enter_to_send=excluded.enter_to_send, reduce_motion=excluded.reduce_motion, theme=excluded.theme;
                """;
            cmd.Parameters.AddWithValue("$size", appearance.TextPercent);
            cmd.Parameters.AddWithValue("$enter", appearance.EnterToSend);
            cmd.Parameters.AddWithValue("$motion", appearance.ReduceMotion);
            cmd.Parameters.AddWithValue("$theme", appearance.Theme);
            cmd.ExecuteNonQuery();
        });
    }
}
