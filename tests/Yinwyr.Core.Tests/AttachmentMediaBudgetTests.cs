using System.Buffers.Binary;
using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Media;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class AttachmentMediaBudgetTests
{
    [Fact]
    public void ValidMediaContainersReturnBoundedMetadata()
    {
        var png = AttachmentMediaBudget.ValidateImage(Png(640, 480), "photo.png");
        Assert.Equal((MediaContainerKind.Png, 640, 480), (png.Container, png.Width, png.Height));
        var jpeg = AttachmentMediaBudget.ValidateImage(Jpeg(800, 600, exif: true), "photo.jpg");
        Assert.Equal((MediaContainerKind.Jpeg, 800, 600), (jpeg.Container, jpeg.Width, jpeg.Height));
        var webp = AttachmentMediaBudget.ValidateImage(WebP(320, 200), "photo.webp");
        Assert.Equal((MediaContainerKind.WebP, 320, 200), (webp.Container, webp.Width, webp.Height));
        var gif = AttachmentMediaBudget.ValidateImage([.. "GIF89a"u8, 1, 0, 2, 0, 0, 0, 0, 0], "anim.gif");
        Assert.Equal((MediaContainerKind.Gif, 1, 2), (gif.Container, gif.Width, gif.Height));

        var video = AttachmentMediaBudget.ValidateVideo(Mp4(640, 480, 1000, 2000, video: true, audio: true), "clip.mp4");
        Assert.Equal((MediaContainerKind.Mp4, 640, 480), (video.Container, video.Width, video.Height));
        Assert.Equal(2000, video.Duration!.Value.TotalMilliseconds);
        var m4a = AttachmentMediaBudget.ValidateAudio(Mp4(0, 0, 1000, 3000, video: false, audio: true), "song.m4a");
        Assert.Equal(MediaContainerKind.Mp4, m4a.Container);
        Assert.Equal(3000, m4a.Duration!.Value.TotalMilliseconds);
        byte[] webmBytes = WebM(1500, 1280, 720);
        Assert.Equal(MediaContainerKind.WebM, AttachmentMediaBudget.Sniff(webmBytes));
        var webm = AttachmentMediaBudget.ValidateVideo(webmBytes, "clip.webm");
        Assert.Equal((MediaContainerKind.WebM, 1280, 720), (webm.Container, webm.Width, webm.Height));

        var wav = AttachmentMediaBudget.ValidateAudio(Wav(44100, 2, 16, 88200), "voice.wav");
        Assert.Equal(MediaContainerKind.Wav, wav.Container);
        Assert.Equal(500, wav.Duration!.Value.TotalMilliseconds);
        var mp3 = AttachmentMediaBudget.ValidateAudio(Mp3(2), "song.mp3");
        Assert.Equal(MediaContainerKind.Mp3, mp3.Container);
        Assert.True(mp3.Duration > TimeSpan.Zero);
        var flac = AttachmentMediaBudget.ValidateAudio(Flac(48000, 2, 16, 2, totalSamples: 96000), "song.flac");
        Assert.Equal(MediaContainerKind.Flac, flac.Container);
        Assert.Equal(2000, flac.Duration!.Value.TotalMilliseconds);
        var ogg = AttachmentMediaBudget.ValidateAudio(OggOpus(2, 48000), "song.opus");
        Assert.Equal(MediaContainerKind.Ogg, ogg.Container);
        Assert.Equal(1000, ogg.Duration!.Value.TotalMilliseconds);

        var info = new AttachmentInfo("clip.mp4", AttachmentKind.Video, 1);
        Assert.Equal(MediaContainerKind.Mp4, AttachmentMediaBudget.Validate(Mp4(640, 480, 1000, 1000), info).Container);
    }

    [Fact]
    public void RejectsOversizedMismatchedAndCancelledMedia()
    {
        byte[] png = Png(10, 10);
        byte[] mp4 = Mp4(320, 240, 1000, 1000);
        byte[] wav = Wav(16000, 1, 16, 3200);
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateAudio([], "song.wav"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateVideo(new byte[AttachmentMediaBudget.MaxEncodedBytes + 1], "clip.mp4"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(png, "photo.jpg"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateVideo(mp4, "clip.webm"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateAudio(wav, "song.mp3"));
        Assert.Throws<InvalidDataException>(() =>
            AttachmentMediaBudget.Validate(png, new AttachmentInfo("photo.bmp", AttachmentKind.Image, png.Length)));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(System.Text.Encoding.ASCII.GetBytes("not an image"), "photo.png"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage([.. System.Text.Encoding.ASCII.GetBytes("<html>"), .. png], "photo.png"));
        Assert.Throws<OperationCanceledException>(() =>
            AttachmentMediaBudget.ValidateImage(png, "photo.png", new CancellationToken(true)));
        Assert.Throws<OperationCanceledException>(() =>
            AttachmentMediaBudget.ValidateVideo(mp4, "clip.mp4", new CancellationToken(true)));
    }

    [Fact]
    public void RejectsHostileImageHeadersBeforeDecode()
    {
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(Png(5000, 100), "big.png"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(Png(4096, 4096), "big.png"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(Png(10, 10)[..20], "cut.png"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(Jpeg(9000, 100), "big.jpg"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(Jpeg(100, 100)[..8], "cut.jpg"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(WebP(5000, 100), "big.webp"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(WebP(100, 100)[..18], "cut.webp"));
        byte[] cutGif = [.. "GIF89a"u8, 1, 0, 2, 0, 0, 0, 0, 0];
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(cutGif[..8], "anim.gif"));
        byte[] truncatedJpeg = Jpeg(100, 100);
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(truncatedJpeg[..6], "cut.jpg"));
    }

    [Fact]
    public void RejectsOversizedAndMalformedVideoContainers()
    {
        Assert.Throws<InvalidDataException>(() =>
            AttachmentMediaBudget.ValidateVideo(Mp4(640, 480, 1, 14_401, video: true), "long.mp4"));
        Assert.Throws<InvalidDataException>(() =>
            AttachmentMediaBudget.ValidateVideo(Mp4(5000, 100, 1000, 1000, video: true), "big.mp4"));
        Assert.Throws<InvalidDataException>(() =>
            AttachmentMediaBudget.ValidateVideo(Mp4(640, 480, 1000, 1000, video: false, audio: true), "audio.mp4"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateVideo(Mp4(640, 480, 1000, 1000, tracks: 33), "many.mp4"));
        byte[] cutMp4 = Mp4(640, 480, 1000, 1000);
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateVideo(cutMp4[..40], "cut.mp4"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateVideo(Mp4(640, 480, 1000, 1000,
            sampleTicks: 14_401_000, mediaTimescale: 1000), "lying.mp4"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateVideo(DeepMp4(8), "deep.mp4"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateVideo(ManyMp4Boxes(5000), "boxes.mp4"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateVideo(WebM(TimeSpan.FromHours(5).TotalMilliseconds, 640, 480), "long.webm"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateVideo(WebM(1000, 5000, 100), "big.webm"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateVideo(WebM(1000, 640, 480, docType: false), "bad.webm"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateVideo(WebM(1000, 640, 480, trackCount: 33), "many.webm"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateVideo(WebM(1000, 640, 480)[..12], "cut.webm"));
    }

    [Fact]
    public void RejectsHostileAudioContainersAndKeepsMetadataPolicyExplicit()
    {
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateAudio(Wav(384000, 2, 16, 1024), "bad.wav"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateAudio(Wav(48000, 9, 16, 1024), "bad.wav"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateAudio(Wav(48000, 1, 16, 1024)[..30], "cut.wav"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateAudio([.. Mp3(1)[..20], 1, 2, 3, 4], "bad.mp3"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateAudio([.. "ID3"u8, 4, 0, 0, 0x7F, 0x7F, 0x7F, 0x7F], "tag.mp3"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateAudio(Flac(48000, 2, 16, 0, totalSamples: 48000UL * 20000), "long.flac"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateAudio(Flac(48000, 2, 16, 96000)[..40], "cut.flac"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateAudio(OggOpus(2, 48000UL * 20000), "long.opus"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateAudio(OggOpus(2, 48000)[..24], "cut.opus"));
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateAudio([.. "OggS"u8, .. new byte[20]], "bad.ogg"));
        Assert.Contains("Original file", AttachmentMediaBudget.OriginalMetadataPolicy, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("EXIF/GPS kept", AttachmentMediaBudget.OriginalMetadataPolicy, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RejectsHostileFieldsBeyondSignedIntegerRanges()
    {
        byte[] hugePng = Png(1, 1);
        BinaryPrimitives.WriteUInt32BigEndian(hugePng.AsSpan(16, 4), 0x80000000);
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(hugePng, "big.png"));
        byte[] hugeWebp = WebP(10, 10);
        BinaryPrimitives.WriteUInt32LittleEndian(hugeWebp.AsSpan(16, 4), 0xFFFFFFFF);
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(hugeWebp, "big.webp"));
        BinaryPrimitives.WriteUInt32LittleEndian(hugeWebp.AsSpan(16, 4), int.MaxValue);
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateImage(hugeWebp, "big.webp"));
        byte[] hugeWav = Wav(8000, 1, 8, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(hugeWav.AsSpan(24, 4), 0x80000000);
        Assert.Throws<InvalidDataException>(() => AttachmentMediaBudget.ValidateAudio(hugeWav, "big.wav"));
        Assert.Throws<InvalidDataException>(() =>
            AttachmentMediaBudget.ValidateVideo(WebM(1000, 10, 10, rawWidth: 0x80000000UL), "big.webm"));
    }

    [Fact]
    public async Task OriginalMediaBytesIncludingExifArePreservedForSharing()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-media-policy-");
        byte[] key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        byte[] group = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        byte[] original = Jpeg(120, 80, exif: true);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "test.vault"), key);
            vault.EnsureConversation(new StoredConversation("chat",
                System.Security.Cryptography.RandomNumberGenerator.GetBytes(32), group, false, false, false, 1));
            Guid id = await vault.StageFileAttachmentAsync(group, "photo.jpg", new MemoryStream(original), default, "chat");
            using var staged = vault.ReadStagedAttachmentForTransfer(group, id);
            byte[] opened = AttachmentManifest.Open(staged.Manifest, group, staged.Ciphertext);
            try { Assert.Equal(original, opened); }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(opened); }
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public void CleanerRemovesSupportedPhotoMetadataAndRejectsMalformedContainers()
    {
        byte[] jpeg = AttachmentMetadataCleaner.Clean("photo.jpg", Jpeg(120, 80, exif: true));
        byte[] png = AttachmentMetadataCleaner.Clean("photo.png", Png(120, 80, metadata: true));
        byte[] webp = AttachmentMetadataCleaner.Clean("photo.webp", WebP(120, 80, metadata: true));
        try
        {
            Assert.False(ContainsSequence(jpeg, "Exif"u8));
            Assert.False(ContainsSequence(png, "Exif"u8));
            Assert.False(ContainsSequence(png, "GPS:42,17"u8));
            Assert.False(ContainsSequence(webp, "EXIF"u8));
            Assert.False(ContainsSequence(webp, "XMP "u8));
            Assert.Equal(120, AttachmentMediaBudget.ValidateImage(jpeg, "photo.jpg").Width);
            Assert.Equal(120, AttachmentMediaBudget.ValidateImage(png, "photo.png").Width);
            Assert.Equal(120, AttachmentMediaBudget.ValidateImage(webp, "photo.webp").Width);
            Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("photo.jpg", jpeg[..^2]));
            Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("photo.png", png[..^2]));
            Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("photo.webp", webp[..^1]));
            Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("animation.gif", [.. "GIF89a"u8, 1, 0, 1, 0, 0, 0, 0, 0]));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(jpeg);
            CryptographicOperations.ZeroMemory(png);
            CryptographicOperations.ZeroMemory(webp);
        }
    }

    [Fact]
    public async Task DirectStagingCleansLocallyByDefaultAndRespectsOptOut()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-media-clean-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] account = RandomNumberGenerator.GetBytes(32);
        string chatId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        byte[] group = Convert.FromHexString(chatId);
        byte[] original = Jpeg(120, 80, exif: true);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "test.vault"), key);
            vault.EnsureConversation(new StoredConversation(chatId, account, group, false, false, false, 1));
            using var wire = new YinwyrWireClient(new Uri("https://api.yinwyr.example"));
            await using var lifecycle = new AccountLifecycle(vault, wire, "https://api.yinwyr.example");

            var cleanedDraft = await lifecycle.StageDirectFileAsync(chatId, "photo.jpg", new MemoryStream(original));
            using (var staged = vault.ReadStagedAttachmentForTransfer(group, cleanedDraft.Id))
            {
                byte[] opened = AttachmentManifest.Open(staged.Manifest, group, staged.Ciphertext);
                try { Assert.False(ContainsSequence(opened, "Exif"u8)); }
                finally { CryptographicOperations.ZeroMemory(opened); }
            }

            vault.SetCleanMediaMetadata(false);
            var originalDraft = await lifecycle.StageDirectFileAsync(chatId, "photo.jpg", new MemoryStream(original));
            using (var staged = vault.ReadStagedAttachmentForTransfer(group, originalDraft.Id))
            {
                byte[] opened = AttachmentManifest.Open(staged.Manifest, group, staged.Ciphertext);
                try { Assert.Equal(original, opened); }
                finally { CryptographicOperations.ZeroMemory(opened); }
            }

        }
        finally
        {
            CryptographicOperations.ZeroMemory(original);
            CryptographicOperations.ZeroMemory(account);
            CryptographicOperations.ZeroMemory(group);
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public void LocalProfileOverridesAndPhotoStayEncryptedAndDeviceLocal()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-local-profile-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] avatar = Jpeg(120, 80, exif: true);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "test.vault"), key);
            Assert.Equal(new LocalProfile(null, null, ProfileVisibility.Everyone), vault.ReadLocalProfile());
            vault.SetLocalProfileDisplayName("  Device name  ");
            vault.SetLocalProfileAvatar("profile.jpg", avatar);

            var profile = vault.ReadLocalProfile();
            try
            {
                Assert.Equal("Device name", profile.DisplayNameOverride);
                Assert.NotNull(profile.AvatarImage);
                Assert.False(ContainsSequence(profile.AvatarImage, "Exif"u8));
            }
            finally
            {
                if (profile.AvatarImage is { } savedAvatar) CryptographicOperations.ZeroMemory(savedAvatar);
            }

            vault.SetLocalProfileDisplayName(null);
            vault.SetLocalProfileAvatar(null, null);
            Assert.Equal(new LocalProfile(null, null, ProfileVisibility.Everyone), vault.ReadLocalProfile());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(avatar);
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public void CleanerStripsExtendedJpegMetadataAndPreservesIccWhileRejectingMalformedContainers()
    {
        byte[] richJpeg = JpegWithMetadataSegments();
        byte[] cleanedJpeg = AttachmentMetadataCleaner.Clean("rich.jpg", richJpeg);
        try
        {
            Assert.True(cleanedJpeg.Length <= richJpeg.Length);
            Assert.False(ContainsSequence(cleanedJpeg, "Exif\0\0"u8));
            Assert.False(ContainsSequence(cleanedJpeg, "GPS:34.02"u8));
            Assert.False(ContainsSequence(cleanedJpeg, "IPTC-SECRET"u8));
            Assert.False(ContainsSequence(cleanedJpeg, "MPF-EXT"u8));
            Assert.False(ContainsSequence(cleanedJpeg, "JFXX-THUMB"u8));
            Assert.False(ContainsSequence(cleanedJpeg, "JFIF-THUMB-DATA"u8));
            Assert.True(ContainsSequence(cleanedJpeg, "ICC_PROFILE\0"u8));
            Assert.Equal(64, AttachmentMediaBudget.ValidateImage(cleanedJpeg, "rich.jpg").Width);
            Assert.Throws<OperationCanceledException>(() =>
                AttachmentMetadataCleaner.Clean("rich.jpg", richJpeg, new CancellationToken(true)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(richJpeg);
            CryptographicOperations.ZeroMemory(cleanedJpeg);
        }

        // JPEG without SOF frame before SOS must fail.
        byte[] noFrameJpeg =
        [
            0xFF, 0xD8,
            0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00,
            0xFF, 0xD9
        ];
        Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("noframe.jpg", noFrameJpeg));

        // JPEG with trailing bytes after EOI must fail.
        byte[] trailingJpeg = [.. Jpeg(32, 32, exif: true), 0x00];
        Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("trailing.jpg", trailingJpeg));

        // PNG with invalid CRC, duplicate IHDR, non-contiguous IDAT, or unknown critical chunk must fail.
        byte[] badCrcPng = Png(32, 32, metadata: true);
        badCrcPng[^1] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("badcrc.png", badCrcPng));

        Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("duphdr.png", PngWithExtraChunks(["IHDR"])));
        Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("noncontig.png", PngWithNonContiguousIdat()));
        Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("crit.png", PngWithExtraChunks(["ABCD"])));
        Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("reserved.png", PngWithExtraChunks(["abcd"])));

        // WebP malformed containers: invalid padding, bad VP8X reserved bits, mismatched animation flags,
        // EXIF without VP8X, and truncated ANMF frame.
        Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("badpad.webp", WebPWithBadPadding()));
        Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("badvp8x.webp", WebPWithReservedVp8xBit()));
        Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("badanimflag.webp", WebPWithMismatchedAnimationFlag()));
        Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("exifnovp8x.webp", WebPWithExifWithoutVp8x()));
        Assert.Throws<InvalidDataException>(() => AttachmentMetadataCleaner.Clean("badanmf.webp", WebPWithMalformedAnmf()));
    }

    [Fact]
    public void LocalProfileRejectsInvalidNamesAndMalformedOrOversizedAvatars()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-local-profile-neg-");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] validPng = Png(32, 32, metadata: true);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "test.vault"), key);
            vault.SetLocalProfileDisplayName("Valid Local");
            vault.SetLocalProfileAvatar("avatar.png", validPng);

            // Reserved names, overlong names, and control/bidi-only names are rejected without clobbering existing profile.
            Assert.Throws<LocalProfileException>(() => vault.SetLocalProfileDisplayName("admin"));
            Assert.Throws<LocalProfileException>(() => vault.SetLocalProfileDisplayName("yinwyr"));
            Assert.Throws<LocalProfileException>(() => vault.SetLocalProfileDisplayName(new string('a', 65)));
            Assert.Throws<LocalProfileException>(() => vault.SetLocalProfileDisplayName("\0\u202E"));

            // Whitespace-only name clears the override back to null without failing.
            vault.SetLocalProfileDisplayName("   ");
            Assert.Null(vault.ReadLocalProfile().DisplayNameOverride);
            vault.SetLocalProfileDisplayName("Valid Local");

            // Invalid, empty, unsupported, or oversized avatars are rejected without clobbering existing avatar.
            Assert.Throws<LocalProfileException>(() => vault.SetLocalProfileAvatar("avatar.png", []));
            Assert.Throws<LocalProfileException>(() => vault.SetLocalProfileAvatar("avatar.png", "not an image"u8.ToArray()));
            Assert.Throws<LocalProfileException>(() => vault.SetLocalProfileAvatar("avatar.gif", [.. "GIF89a"u8, 1, 0, 1, 0, 0, 0, 0, 0]));
            Assert.Throws<ArgumentException>(() => vault.SetLocalProfileAvatar(null, validPng));
            Assert.Throws<ArgumentNullException>(() => vault.SetLocalProfileAvatar("avatar.png", null));

            var intact = vault.ReadLocalProfile();
            try
            {
                Assert.Equal("Valid Local", intact.DisplayNameOverride);
                Assert.NotNull(intact.AvatarImage);
                Assert.False(ContainsSequence(intact.AvatarImage, "GPS:42,17"u8));
            }
            finally
            {
                if (intact.AvatarImage is { } img) CryptographicOperations.ZeroMemory(img);
            }

            // Oversized stored avatar (>1 MB) is blocked by the DB CHECK constraint itself.
            Assert.Throws<Microsoft.Data.Sqlite.SqliteException>(() =>
                vault.RunWriteTransaction((conn, tx) =>
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = "UPDATE local_profile SET avatar_image=$big WHERE id=1;";
                    cmd.Parameters.AddWithValue("$big", new byte[EncryptedVault.MaxLocalProfileAvatarBytes + 1]);
                    cmd.ExecuteNonQuery();
                }));

            vault.RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = "UPDATE local_profile SET avatar_image=NULL, display_name_override='' WHERE id=1;";
                cmd.ExecuteNonQuery();
            });
            Assert.Throws<InvalidDataException>(() => vault.ReadLocalProfile());
        }
        finally
        {
            CryptographicOperations.ZeroMemory(validPng);
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public void LocalProfileVisibilityAndAtomicBatchPersistSafely()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-local-profile-batch-");
        string vaultPath = Path.Combine(directory.FullName, "test.vault");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] avatar = Png(32, 32, metadata: true);
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(vaultPath, key))
            {
                var initial = vault.ReadLocalProfile();
                Assert.Equal(ProfileVisibility.Everyone, initial.Visibility);
                Assert.Null(initial.DisplayNameOverride);
                Assert.Null(initial.AvatarImage);

                vault.SetLocalProfileBatch("Nadia Benali", updateAvatar: true, "avatar.png", avatar, ProfileVisibility.ContactsOnly);
                var saved = vault.ReadLocalProfile();
                try
                {
                    Assert.Equal("Nadia Benali", saved.DisplayNameOverride);
                    Assert.Equal(ProfileVisibility.ContactsOnly, saved.Visibility);
                    Assert.NotNull(saved.AvatarImage);
                }
                finally
                {
                    if (saved.AvatarImage is { } img) CryptographicOperations.ZeroMemory(img);
                }

                vault.SetLocalProfileBatch("Nadia B.", updateAvatar: false, null, null, ProfileVisibility.Nobody);
                var updated = vault.ReadLocalProfile();
                try
                {
                    Assert.Equal("Nadia B.", updated.DisplayNameOverride);
                    Assert.Equal(ProfileVisibility.Nobody, updated.Visibility);
                    Assert.NotNull(updated.AvatarImage);
                }
                finally
                {
                    if (updated.AvatarImage is { } img) CryptographicOperations.ZeroMemory(img);
                }

                Assert.Throws<LocalProfileException>(() =>
                    vault.SetLocalProfileBatch("admin", updateAvatar: true, "avatar.png", null, ProfileVisibility.Everyone));
                Assert.Throws<ArgumentOutOfRangeException>(() =>
                    vault.SetLocalProfileBatch("Valid Name", updateAvatar: false, null, null, (ProfileVisibility)99));

                var afterReject = vault.ReadLocalProfile();
                try
                {
                    Assert.Equal("Nadia B.", afterReject.DisplayNameOverride);
                    Assert.Equal(ProfileVisibility.Nobody, afterReject.Visibility);
                    Assert.NotNull(afterReject.AvatarImage);
                }
                finally
                {
                    if (afterReject.AvatarImage is { } img) CryptographicOperations.ZeroMemory(img);
                }
            }

            using (var reopened = EncryptedVault.OpenOrCreate(vaultPath, key))
            {
                var persisted = reopened.ReadLocalProfile();
                try
                {
                    Assert.Equal("Nadia B.", persisted.DisplayNameOverride);
                    Assert.Equal(ProfileVisibility.Nobody, persisted.Visibility);
                    Assert.NotNull(persisted.AvatarImage);
                }
                finally
                {
                    if (persisted.AvatarImage is { } img) CryptographicOperations.ZeroMemory(img);
                }
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(avatar);
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    private static byte[] JpegWithMetadataSegments()
    {
        using var stream = new MemoryStream();
        stream.Write([0xFF, 0xD8]);
        void Seg(byte marker, ReadOnlySpan<byte> payload)
        {
            stream.Write([0xFF, marker, (byte)((payload.Length + 2) >> 8), (byte)(payload.Length + 2)]);
            stream.Write(payload);
        }
        Seg(0xE0, [.. "JFIF\0"u8, 1, 1, 0, 0, 1, 0, 1, 1, 1, (byte)'J', (byte)'F', (byte)'I', (byte)'F', (byte)'-', (byte)'T', (byte)'H', (byte)'U', (byte)'M', (byte)'B', (byte)'-', (byte)'D', (byte)'A', (byte)'T', (byte)'A']);
        Seg(0xE0, [.. "JFXX\0"u8, (byte)'J', (byte)'F', (byte)'X', (byte)'X', (byte)'-', (byte)'T', (byte)'H', (byte)'U', (byte)'M', (byte)'B']);
        Seg(0xE1, [.. "Exif\0\0"u8, 0, 0, 0, 0, 0, 0, 0, 0]);
        Seg(0xE2, [.. "MPF-EXT"u8]);
        Seg(0xE2, [.. "ICC_PROFILE\0"u8, 1, 1, 0x11, 0x22]);
        Seg(0xED, [.. "IPTC-SECRET"u8]);
        Seg(0xFE, [.. "GPS:34.02"u8]);
        Seg(0xC0, [0x08, 0, 64, 0, 64, 0x01, 0x01, 0x11, 0x00]);
        Seg(0xDA, [0x01, 0x01, 0x00, 0x00, 0x3F, 0x00]);
        stream.Write([0x11, 0x22, 0xFF, 0xD9]);
        return stream.ToArray();
    }

    private static byte[] PngWithExtraChunks(string[] extraCriticalTypes)
    {
        using var stream = new MemoryStream();
        stream.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        byte[] header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), 16);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), 16);
        header[8] = 8;
        header[9] = 6;
        WritePngChunk(stream, "IHDR", header);
        WritePngChunk(stream, "IDAT", [0x78, 0x9C, 0x03, 0, 0, 0, 0, 1]);
        foreach (string type in extraCriticalTypes)
            WritePngChunk(stream, type, type == "IHDR" ? header : [1, 2, 3]);
        WritePngChunk(stream, "IEND", []);
        return stream.ToArray();
    }

    private static byte[] PngWithNonContiguousIdat()
    {
        using var stream = new MemoryStream();
        stream.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        byte[] header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), 16);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), 16);
        header[8] = 8;
        header[9] = 6;
        WritePngChunk(stream, "IHDR", header);
        WritePngChunk(stream, "IDAT", [0x78, 0x9C, 0x03, 0, 0, 0, 0, 1]);
        WritePngChunk(stream, "tEXt", "a\0b"u8);
        WritePngChunk(stream, "IDAT", [0x78, 0x9C, 0x03, 0, 0, 0, 0, 1]);
        WritePngChunk(stream, "IEND", []);
        return stream.ToArray();
    }

    private static byte[] MakeRiffWebP(params (string Type, byte[] Payload)[] chunks)
    {
        using var stream = new MemoryStream();
        stream.Write("RIFF"u8);
        stream.Write(new byte[4]);
        stream.Write("WEBP"u8);
        Span<byte> len = stackalloc byte[4];
        foreach (var (type, payload) in chunks)
        {
            stream.Write(System.Text.Encoding.ASCII.GetBytes(type));
            BinaryPrimitives.WriteUInt32LittleEndian(len, (uint)payload.Length);
            stream.Write(len);
            stream.Write(payload);
            if ((payload.Length & 1) != 0) stream.WriteByte(0);
        }
        byte[] bytes = stream.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(4, 4), (uint)(bytes.Length - 8));
        return bytes;
    }

    private static byte[] ValidVp8Payload() => [0x10, 0, 0, 0x9D, 0x01, 0x2A, 15, 0, 15, 0];
    private static byte[] Vp8xPayload(byte flags) => [flags, 0, 0, 0, 15, 0, 0, 15, 0, 0];

    private static byte[] WebPWithBadPadding()
    {
        byte[] riff = MakeRiffWebP(("EXIF", [1, 2, 3]), ("VP8 ", ValidVp8Payload()));
        // EXIF payload length 3 -> padding byte at index 12 + 8 + 3 = 23
        riff[23] = 0x55;
        return riff;
    }

    private static byte[] WebPWithReservedVp8xBit() =>
        MakeRiffWebP(("VP8X", [0x80, 0, 0, 0, 15, 0, 0, 15, 0, 0]), ("VP8 ", ValidVp8Payload()));

    private static byte[] WebPWithMismatchedAnimationFlag() =>
        MakeRiffWebP(("VP8X", Vp8xPayload(0x02)), ("VP8 ", ValidVp8Payload()));

    private static byte[] WebPWithExifWithoutVp8x() =>
        MakeRiffWebP(("VP8 ", ValidVp8Payload()), ("EXIF", "Exif\0\0"u8.ToArray()));

    private static byte[] WebPWithMalformedAnmf() =>
        MakeRiffWebP(("VP8X", Vp8xPayload(0x02)), ("ANIM", new byte[6]), ("ANMF", new byte[16]));

    private static bool ContainsSequence(ReadOnlySpan<byte> bytes, ReadOnlySpan<byte> sequence) =>
        bytes.IndexOf(sequence) >= 0;

    private static byte[] Png(int width, int height, bool metadata = false)
    {
        using var stream = new MemoryStream();
        stream.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        byte[] header = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(0, 4), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4, 4), (uint)height);
        header[8] = 8;
        header[9] = 6;
        WritePngChunk(stream, "IHDR", header);
        if (metadata)
        {
            WritePngChunk(stream, "eXIf", "Exif GPS"u8);
            WritePngChunk(stream, "tEXt", "Comment\0GPS:42,17"u8);
        }
        WritePngChunk(stream, "IDAT", [0x78, 0x9C, 0x03, 0, 0, 0, 0, 1]);
        WritePngChunk(stream, "IEND", []);
        return stream.ToArray();
    }

    private static void WritePngChunk(Stream stream, string type, ReadOnlySpan<byte> payload)
    {
        Span<byte> header = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(header, (uint)payload.Length);
        stream.Write(header);
        byte[] typeBytes = System.Text.Encoding.ASCII.GetBytes(type);
        stream.Write(typeBytes);
        stream.Write(payload);
        uint crc = PngCrc(typeBytes, payload);
        BinaryPrimitives.WriteUInt32BigEndian(header, crc);
        stream.Write(header);
    }

    private static uint PngCrc(ReadOnlySpan<byte> type, ReadOnlySpan<byte> payload)
    {
        uint crc = 0xFFFFFFFF;
        foreach (byte value in type)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        foreach (byte value in payload)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }
        return ~crc;
    }

    private static byte[] Jpeg(int width, int height, bool exif = false)
    {
        using var stream = new MemoryStream();
        stream.Write([0xFF, 0xD8]);
        if (exif)
        {
            stream.Write([0xFF, 0xE1, 0x00, 0x10]);
            stream.Write(System.Text.Encoding.ASCII.GetBytes("Exif\0\0"));
            stream.Write(new byte[8]);
        }
        stream.Write([0xFF, 0xC0, 0x00, 0x0B, 0x08]);
        stream.Write([(byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 0x01, 0x01, 0x11, 0x00]);
        stream.Write([0xFF, 0xDA, 0x00, 0x08, 0x01, 0x01, 0x00, 0x00, 0x3F, 0x00, 0xFF, 0xD9]);
        return stream.ToArray();
    }

    private static byte[] WebP(int width, int height, bool metadata = false)
    {
        using var stream = new MemoryStream();
        stream.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        stream.Write(new byte[4]);
        stream.Write(System.Text.Encoding.ASCII.GetBytes("WEBPVP8X"));
        stream.Write([0x0A, 0, 0, 0]);
        stream.Write([(byte)(metadata ? 0x0C : 0), 0, 0, 0]);
        int w = width - 1, h = height - 1;
        stream.Write([(byte)w, (byte)(w >> 8), (byte)(w >> 16)]);
        stream.Write([(byte)h, (byte)(h >> 8), (byte)(h >> 16)]);
        if (metadata)
        {
            WriteWebPChunk(stream, "EXIF", "Exif GPS"u8);
            WriteWebPChunk(stream, "XMP ", "GPS:42,17"u8);
        }
        WriteWebPChunk(stream, "VP8L", [0x2F, 0, 0, 0, 0]);
        byte[] data = stream.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), (uint)(data.Length - 8));
        return data;
    }

    private static void WriteWebPChunk(Stream stream, string type, ReadOnlySpan<byte> payload)
    {
        stream.Write(System.Text.Encoding.ASCII.GetBytes(type));
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(length, (uint)payload.Length);
        stream.Write(length);
        stream.Write(payload);
        if ((payload.Length & 1) != 0) stream.WriteByte(0);
    }

    private static byte[] Box(string type, byte[] payload)
    {
        byte[] box = new byte[8 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box.AsSpan(0, 4), (uint)box.Length);
        System.Text.Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        payload.CopyTo(box, 8);
        return box;
    }

    private static byte[] Join(params byte[][] parts)
    {
        using var stream = new MemoryStream();
        foreach (byte[] part in parts) stream.Write(part);
        return stream.ToArray();
    }

    private static byte[] Mp4(int width, int height, uint timescale, uint duration, bool video = true,
        bool audio = false, int tracks = 1, uint sampleTicks = 0, uint mediaTimescale = 1000)
    {
        byte[] ftyp = Box("ftyp", System.Text.Encoding.ASCII.GetBytes("isom\0\0\0\0isom"));
        byte[] mvhdPayload = new byte[100];
        BinaryPrimitives.WriteUInt32BigEndian(mvhdPayload.AsSpan(12, 4), timescale);
        BinaryPrimitives.WriteUInt32BigEndian(mvhdPayload.AsSpan(16, 4), duration);
        byte[] moovPayload = Box("mvhd", mvhdPayload);
        for (int i = 0; i < tracks; i++)
        {
            bool videoTrack = i == 0 && video;
            bool audioTrack = !videoTrack && (audio || i > 0);
            if (!videoTrack && !audioTrack) continue;
            byte[] tkhdPayload = new byte[84];
            if (videoTrack)
            {
                BinaryPrimitives.WriteUInt32BigEndian(tkhdPayload.AsSpan(76, 4), (uint)width << 16);
                BinaryPrimitives.WriteUInt32BigEndian(tkhdPayload.AsSpan(80, 4), (uint)height << 16);
            }
            byte[] hdlrPayload = new byte[24];
            System.Text.Encoding.ASCII.GetBytes(videoTrack ? "vide" : "soun").CopyTo(hdlrPayload, 8);
            byte[] mdiaPayload = Box("hdlr", hdlrPayload);
            if (sampleTicks > 0)
            {
                byte[] mdhdPayload = new byte[24];
                BinaryPrimitives.WriteUInt32BigEndian(mdhdPayload.AsSpan(12, 4), mediaTimescale);
                byte[] sttsPayload = new byte[16];
                BinaryPrimitives.WriteUInt32BigEndian(sttsPayload.AsSpan(4, 4), 1);
                BinaryPrimitives.WriteUInt32BigEndian(sttsPayload.AsSpan(8, 4), 1);
                BinaryPrimitives.WriteUInt32BigEndian(sttsPayload.AsSpan(12, 4), sampleTicks);
                mdiaPayload = Join(Box("mdhd", mdhdPayload), mdiaPayload,
                    Box("minf", Box("stbl", Box("stts", sttsPayload))));
            }
            byte[] trak = Box("trak", Join(Box("tkhd", tkhdPayload), Box("mdia", mdiaPayload)));
            moovPayload = Join(moovPayload, trak);
        }
        return Join(ftyp, Box("moov", moovPayload));
    }

    private static byte[] DeepMp4(int depth)
    {
        byte[] payload = Box("free", []);
        for (int i = 0; i < depth; i++) payload = Box("moov", payload);
        return Join(Box("ftyp", System.Text.Encoding.ASCII.GetBytes("isom\0\0\0\0isom")), payload);
    }

    private static byte[] ManyMp4Boxes(int count)
    {
        byte[] data = Mp4(640, 480, 1000, 1000);
        using var stream = new MemoryStream();
        stream.Write(data);
        for (int i = 0; i < count; i++) stream.Write(Box("free", []));
        return stream.ToArray();
    }

    private static byte[] Wav(int sampleRate, int channels, int bits, int dataBytes)
    {
        int blockAlign = channels * (bits / 8), byteRate = sampleRate * blockAlign;
        using var stream = new MemoryStream();
        stream.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        stream.Write(new byte[4]);
        stream.Write(System.Text.Encoding.ASCII.GetBytes("WAVEfmt "));
        stream.Write([0x10, 0, 0, 0, 1, 0]);
        stream.Write([(byte)channels, (byte)(channels >> 8)]);
        stream.Write(BitConverter.GetBytes(sampleRate));
        stream.Write(BitConverter.GetBytes(byteRate));
        stream.Write([(byte)blockAlign, (byte)(blockAlign >> 8), (byte)bits, (byte)(bits >> 8)]);
        stream.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        stream.Write(BitConverter.GetBytes(dataBytes));
        stream.Write(new byte[dataBytes]);
        byte[] data = stream.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4, 4), (uint)(data.Length - 8));
        return data;
    }

    private static byte[] Mp3(int frames)
    {
        const uint header = 0xFFFB9000;
        const int frameBytes = 417;
        byte[] data = new byte[frames * frameBytes];
        for (int i = 0; i < frames; i++)
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(i * frameBytes, 4), header);
        return data;
    }

    private static byte[] Flac(int sampleRate, int channels, int bits, int audioBytes, ulong? totalSamples = null)
    {
        ulong samples = totalSamples ?? checked((ulong)(audioBytes / (channels * (bits / 8))));
        byte[] streamInfo = new byte[34];
        ulong packed = (ulong)sampleRate << 44 | (ulong)(channels - 1) << 41 | (ulong)(bits - 1) << 36 | samples;
        BinaryPrimitives.WriteUInt64BigEndian(streamInfo.AsSpan(10, 8), packed);
        using var stream = new MemoryStream();
        stream.Write(System.Text.Encoding.ASCII.GetBytes("fLaC"));
        stream.Write([0x80, 0, 0, 34]);
        stream.Write(streamInfo);
        stream.Write(new byte[Math.Max(1, audioBytes)]);
        return stream.ToArray();
    }

    private static byte[] OggOpus(int pages, ulong lastGranule)
    {
        byte[] header = new byte[19];
        System.Text.Encoding.ASCII.GetBytes("OpusHead").CopyTo(header, 0);
        header[8] = 1;
        header[9] = 2;
        using var stream = new MemoryStream();
        stream.Write(OggPage(0x02, 0, header));
        for (int i = 1; i < Math.Max(1, pages); i++)
            stream.Write(OggPage((byte)(i == pages - 1 ? 0x04 : 0),
                i == pages - 1 ? lastGranule : (ulong)i * 1000, [0]));
        return stream.ToArray();
    }

    private static byte[] OggPage(byte headerType, ulong granule, byte[] payload)
    {
        byte[] page = new byte[27 + 1 + payload.Length];
        System.Text.Encoding.ASCII.GetBytes("OggS").CopyTo(page, 0);
        page[5] = headerType;
        BinaryPrimitives.WriteUInt64LittleEndian(page.AsSpan(6, 8), granule);
        BinaryPrimitives.WriteUInt32LittleEndian(page.AsSpan(14, 4), 1);
        page[26] = 1;
        page[27] = (byte)payload.Length;
        payload.CopyTo(page, 28);
        return page;
    }

    private static byte[] Ebml(uint id, byte[] payload)
    {
        using var stream = new MemoryStream();
        byte[] idBytes = id <= 0xFF ? [(byte)id]
            : id <= 0xFFFF ? [(byte)(id >> 8), (byte)id]
            : id <= 0xFFFFFF ? [(byte)(id >> 16), (byte)(id >> 8), (byte)id]
            : [(byte)(id >> 24), (byte)(id >> 16), (byte)(id >> 8), (byte)id];
        stream.Write(idBytes);
        int size = payload.Length;
        if (size < 127) stream.WriteByte((byte)(0x80 | size));
        else if (size < 16383) stream.Write([(byte)(0x40 | size >> 8), (byte)size]);
        else stream.Write([(byte)(0x20 | size >> 16), (byte)(size >> 8), (byte)size]);
        stream.Write(payload);
        return stream.ToArray();
    }

    private static byte[] WebM(double durationMs, int width, int height, bool docType = true, int trackCount = 1,
        ulong? rawWidth = null)
    {
        byte[] ebml = docType ? Ebml(0x1A45DFA3, Ebml(0x4282, System.Text.Encoding.ASCII.GetBytes("webm"))) : Ebml(0x1A45DFA3, []);
        byte[] scale = Ebml(0x2AD7B1, [0x0F, 0x42, 0x40]);
        byte[] duration = new byte[8];
        BinaryPrimitives.WriteDoubleBigEndian(duration, durationMs);
        byte[] info = Ebml(0x1549A966, Join(scale, Ebml(0x4489, duration)));
        byte[][] entries = new byte[Math.Max(1, trackCount)][];
        for (int i = 0; i < entries.Length; i++)
        {
            byte[] trackType = Ebml(0x83, [(byte)(i == 0 ? 1 : 2)]);
            byte[] pixelWidth = rawWidth is { } raw
                ? [(byte)(raw >> 56), (byte)(raw >> 48), (byte)(raw >> 40), (byte)(raw >> 32),
                    (byte)(raw >> 24), (byte)(raw >> 16), (byte)(raw >> 8), (byte)raw]
                : [(byte)(width >> 8), (byte)width];
            byte[] video = i == 0
                ? Ebml(0xE0, Join(Ebml(0xB0, pixelWidth),
                    Ebml(0xBA, [(byte)(height >> 8), (byte)height])))
                : [];
            entries[i] = Ebml(0xAE, Join(trackType, video));
        }
        byte[] tracks = Ebml(0x1654AE6B, Join(entries));
        return Join(ebml, Ebml(0x18538067, Join(info, tracks)));
    }
}
