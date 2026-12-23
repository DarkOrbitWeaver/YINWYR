using Yinwyr.Core.Encoding;
using Yinwyr.Core.Messaging;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class AttachmentCaptionTests
{
    private static (byte[] Manifest, byte[] Group) BuildManifest(AttachmentInfo info, AttachmentAlbumItem? album = null)
    {
        byte[] group = new byte[32];
        for (int i = 0; i < group.Length; i++) group[i] = (byte)(i + 1);
        using var writer = new CborCanonicalWriter(AttachmentManifest.MaxEncodedBytes);
        AttachmentManifest.WriteHeader(writer, group, new byte[16], info.Size, info, album);
        for (int i = 0; i < AttachmentManifest.ChunkCount(info.Size); i++)
            AttachmentManifest.WriteChunk(writer, new byte[12], new byte[48], new byte[32]);
        return (writer.ToArray(), group);
    }

    [Fact]
    public void CaptionRoundTripsWithoutAlbum()
    {
        var info = new AttachmentInfo("photo.png", AttachmentKind.Image, 1000, "Lake at dawn");
        var (manifest, group) = BuildManifest(info);
        var descriptor = AttachmentManifest.Describe(manifest, group);
        Assert.Equal(info, descriptor.Info);
        Assert.Null(descriptor.Album);
    }

    [Fact]
    public void CaptionRoundTripsWithAlbum()
    {
        var album = new AttachmentAlbumItem(Guid.NewGuid(), 1, 3);
        var info = new AttachmentInfo("photo.png", AttachmentKind.Image, 1000, "Lake at dawn");
        var (manifest, group) = BuildManifest(info, album);
        var descriptor = AttachmentManifest.Describe(manifest, group);
        Assert.Equal(info, descriptor.Info);
        Assert.Equal(album, descriptor.Album);
    }

    [Fact]
    public void LegacyManifestHasNoCaption()
    {
        var info = new AttachmentInfo("photo.png", AttachmentKind.Image, 1000);
        var (manifest, group) = BuildManifest(info, new AttachmentAlbumItem(Guid.NewGuid(), 0, 2));
        var descriptor = AttachmentManifest.Describe(manifest, group);
        Assert.Equal(info, descriptor.Info);
        Assert.Null(descriptor.Info.Caption);
    }

    [Fact]
    public void InvalidCaptionsAreRejected()
    {
        Assert.Throws<InvalidDataException>(() =>
            AttachmentManifest.ValidateInfo(new AttachmentInfo("Sticker.png", AttachmentKind.Sticker, 10, "cap")));
        Assert.Throws<InvalidDataException>(() =>
            AttachmentManifest.ValidateInfo(new AttachmentInfo("Voice.wav", AttachmentKind.Voice, 10, "cap")));
        Assert.Throws<InvalidDataException>(() =>
            AttachmentManifest.ValidateInfo(new AttachmentInfo("photo.png", AttachmentKind.Image, 10, new string('é', 300))));
        Assert.Throws<InvalidDataException>(() =>
            AttachmentManifest.ValidateInfo(new AttachmentInfo("photo.png", AttachmentKind.Image, 10, "bad\ncaption")));
        Assert.Throws<InvalidDataException>(() =>
            AttachmentManifest.ValidateInfo(new AttachmentInfo("photo.png", AttachmentKind.Image, 10, "bad\u202Ecaption")));
        Assert.Throws<InvalidDataException>(() =>
            AttachmentManifest.ValidateInfo(new AttachmentInfo("photo.png", AttachmentKind.Image, 10, "   ")));
    }
}