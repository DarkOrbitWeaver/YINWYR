using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class StickerTests
{
    // A single red pixel, encoded as a metadata-free PNG.
    private const string PixelPng = "89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c489" +
        "00000010494441547801010500faff00ff0000ff050001fffa5c88d10000000049454e44ae426082";

    [Fact]
    public void LocalLibraryPersistsAndStagesThroughTheAttachmentManifest()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-sticker-");
        byte[] key = RandomNumberGenerator.GetBytes(32), group = RandomNumberGenerator.GetBytes(32);
        byte[] png = Convert.FromHexString(PixelPng);
        string path = Path.Combine(directory.FullName, "test.vault");
        try
        {
            Guid sticker;
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                vault.EnsureConversation(new StoredConversation("chat", RandomNumberGenerator.GetBytes(32), group, false, false, false, 1));
                sticker = vault.SaveLocalSticker("Red", png);
                Assert.True(vault.UpdateLocalSticker(sticker, true));
                Assert.Single(vault.ListLocalStickers("red", favoritesOnly: true));
            }
            using var reopened = EncryptedVault.OpenExisting(path, key);
            Assert.True(reopened.ListLocalStickers().Single().Favorite);
            Guid draft = reopened.StageLocalSticker(group, "chat", sticker, default);
            Assert.Equal(AttachmentKind.Sticker, Assert.Single(reopened.ReadAttachmentDrafts("chat", group)).Info.Kind);
            using (var staged = reopened.ReadStagedAttachmentForTransfer(group, draft))
            {
                Assert.Equal(3, staged.Manifest[1]);
                Assert.Equal(AttachmentKind.Sticker, AttachmentManifest.Describe(staged.Manifest, group).Info.Kind);
                byte[] downgraded = staged.Manifest.ToArray();
                try
                {
                    downgraded[1] = 2;
                    Assert.Throws<InvalidDataException>(() => AttachmentManifest.Validate(downgraded, group));
                }
                finally { CryptographicOperations.ZeroMemory(downgraded); }
                byte[] opened = AttachmentManifest.Open(staged.Manifest, group, staged.Ciphertext);
                try { Assert.Equal(png, opened); }
                finally { CryptographicOperations.ZeroMemory(opened); }
            }
            Assert.Throws<InvalidOperationException>(() => reopened.StageLocalSticker(group, "chat", sticker, default));
            Assert.Equal(draft, Assert.Single(reopened.ReadAttachmentDrafts("chat", group)).Id);
            Assert.True(reopened.DeleteLocalSticker(sticker));
            Assert.Empty(reopened.ListLocalStickers());
            Assert.Equal(draft, Assert.Single(reopened.ReadAttachmentDrafts("chat", group)).Id);
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(png); directory.Delete(true); }
    }

    [Fact]
    public void StickerValidationRejectsCorruptOrExtendedImagesAndInvalidNames()
    {
        byte[] png = Convert.FromHexString(PixelPng);
        LocalSticker.ValidatePng(png);
        png[32] ^= 1;
        Assert.Throws<InvalidDataException>(() => LocalSticker.ValidatePng(png));
        byte[] trailing = [.. Convert.FromHexString(PixelPng), 0];
        Assert.Throws<InvalidDataException>(() => LocalSticker.ValidatePng(trailing));
        Assert.Throws<InvalidDataException>(() => LocalSticker.ValidateName(" \n"));
        Assert.Throws<InvalidDataException>(() => LocalSticker.ValidateName("\ud800"));
    }
}
