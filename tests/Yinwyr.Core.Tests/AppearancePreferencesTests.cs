using System.Security.Cryptography;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class AppearancePreferencesTests
{
    [Fact]
    public void WallpaperUpgradesFromSchemaNineAndKeepsOnlyTheSelectedImage()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-wallpaper-");
        string path = Path.Combine(directory.FullName, "vault.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        var theme = new AppearancePreferences(115, false, true, "snow");
        byte[] jpegHeader = [0xff, 0xd8, 0xff, 0xe0];
        try
        {
            using (var old = EncryptedVault.OpenOrCreate(path, key))
            {
                old.SaveAppearance(theme);
                old.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "DROP TABLE local_chat_wallpaper; PRAGMA user_version = 9;";
                    cmd.ExecuteNonQuery();
                });
            }
            using (var migrated = EncryptedVault.OpenExisting(path, key))
            {
                Assert.Equal(ChatWallpaperKind.Theme, migrated.ReadChatWallpaper().Kind);
                Assert.Throws<ArgumentException>(() => migrated.SaveChatWallpaper(new(ChatWallpaperKind.Custom, [1, 2, 3, 4])));
                migrated.SaveChatWallpaper(new(ChatWallpaperKind.Custom, jpegHeader));
            }
            using var reopened = EncryptedVault.OpenExisting(path, key);
            Assert.Equal(jpegHeader, reopened.ReadChatWallpaper().Image);
            reopened.SaveChatWallpaper(new(ChatWallpaperKind.Plain));
            Assert.Equal(new ChatWallpaperPreference(ChatWallpaperKind.Plain), reopened.ReadChatWallpaper());
            Assert.Equal(theme, reopened.ReadAppearance());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ChatOverridesKeepTheGlobalChoiceAndAreRemovedWhenAChatIsDeleted()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-chat-wallpaper-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        string path = Path.Combine(directory.FullName, "vault.db");
        byte[] photo = [0xff, 0xd8, 0xff, 0xe0];
        try
        {
            using (var old = EncryptedVault.OpenOrCreate(path, key))
            {
                old.EnsureConversation(new StoredConversation("first", RandomNumberGenerator.GetBytes(32),
                    RandomNumberGenerator.GetBytes(32), false, false, false, 1));
                old.EnsureConversation(new StoredConversation("second", RandomNumberGenerator.GetBytes(32),
                    RandomNumberGenerator.GetBytes(32), false, false, false, 1));
                old.SaveChatWallpaper(new(ChatWallpaperKind.Snowfield));
                old.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "DROP TABLE chat_wallpaper_overrides; PRAGMA user_version=10;";
                    cmd.ExecuteNonQuery();
                });
            }
            using (var vault = EncryptedVault.OpenExisting(path, key))
            {
                Assert.Null(vault.ReadChatWallpaperOverride("first"));
                Assert.True(vault.SaveChatWallpaperOverride("first", new(ChatWallpaperKind.Custom, photo)));
                Assert.True(vault.SaveChatWallpaperOverride("second", new(ChatWallpaperKind.Plain)));
                Assert.False(vault.SaveChatWallpaperOverride("missing", new(ChatWallpaperKind.Plain)));
            }
            using var reopened = EncryptedVault.OpenExisting(path, key);
            Assert.Equal(photo, reopened.ReadChatWallpaperOverride("first")?.Image);
            Assert.Equal(ChatWallpaperKind.Plain, reopened.ReadChatWallpaperOverride("second")?.Kind);
            Assert.Equal(ChatWallpaperKind.Snowfield, reopened.ReadChatWallpaper().Kind);
            Assert.True(reopened.SaveChatWallpaperOverride("first", new(ChatWallpaperKind.Inherit)));
            Assert.Null(reopened.ReadChatWallpaperOverride("first"));
            Assert.True(reopened.DeleteLocalConversation("second", 2));
            Assert.Null(reopened.ReadChatWallpaperOverride("second"));
            Assert.False(reopened.SaveChatWallpaperOverride("second", new(ChatWallpaperKind.Plain)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ExistingVaultKeepsAppearanceAfterReopening()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-appearance-");
        string path = Path.Combine(directory.FullName, "vault.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using (var old = EncryptedVault.OpenOrCreate(path, key))
            {
                old.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "DROP TABLE local_appearance; PRAGMA user_version = 1;";
                    cmd.ExecuteNonQuery();
                });
            }

            var chosen = new AppearancePreferences(130, false, true, "snow");
            using (var migrated = EncryptedVault.OpenExisting(path, key))
            {
                Assert.Equal(new AppearancePreferences(100, true, false, "dark"), migrated.ReadAppearance());
                migrated.SaveAppearance(chosen);
                Assert.Throws<ArgumentOutOfRangeException>(() => migrated.SaveAppearance(chosen with { TextPercent = 600 }));
                Assert.Throws<ArgumentOutOfRangeException>(() => migrated.SaveAppearance(chosen with { Theme = "neon" }));
            }
            using var reopened = EncryptedVault.OpenExisting(path, key);
            Assert.Equal(chosen, reopened.ReadAppearance());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(recursive: true);
        }
    }
}
