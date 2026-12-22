using System.Security.Cryptography;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class AppearancePreferencesTests
{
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
