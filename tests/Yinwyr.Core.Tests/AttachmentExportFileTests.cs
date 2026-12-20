using Yinwyr.Core.Messaging;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class AttachmentExportFileTests
{
    [Fact]
    public void UnsafeNamesBecomeOnePlainFileName()
    {
        Assert.Equal("passwd", AttachmentExportFile.SafeFileName("../../etc/passwd"));
        Assert.Equal("a_b_.txt", AttachmentExportFile.SafeFileName("a|b?.txt"));
        Assert.Equal("file", AttachmentExportFile.SafeFileName("  ...  "));
        Assert.Equal("_CON.txt", AttachmentExportFile.SafeFileName("CON.txt"));
    }

    [Fact]
    public void ExistingFilesGetNumberedNames()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-export-");
        try
        {
            File.WriteAllBytes(Path.Combine(directory.FullName, "photo.jpg"), [1]);
            File.WriteAllBytes(Path.Combine(directory.FullName, "photo (1).jpg"), [1]);
            Assert.Equal(Path.Combine(directory.FullName, "photo (2).jpg"),
                AttachmentExportFile.UniquePath(directory.FullName, "photo.jpg"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteDoesNotReplaceExistingCopy(bool cancel)
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-export-");
        try
        {
            string original = Path.Combine(directory.FullName, "photo.jpg");
            await File.WriteAllBytesAsync(original, new byte[] { 1 });
            using var cancellation = new CancellationTokenSource();
            if (cancel) cancellation.Cancel();
            var write = AttachmentExportFile.WriteAsync(directory.FullName, "photo.jpg", [2], cancellation.Token);
            if (cancel)
            {
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
                Assert.Single(directory.GetFiles());
            }
            else
            {
                string name = await write;
                Assert.Equal("photo (1).jpg", name);
                Assert.Equal(new byte[] { 2 }, await File.ReadAllBytesAsync(Path.Combine(directory.FullName, name)));
                Assert.Equal(2, directory.GetFiles().Length);
            }
            Assert.Equal(new byte[] { 1 }, await File.ReadAllBytesAsync(original));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Theory]
    [InlineData(AttachmentKind.Image, "Pictures")]
    [InlineData(AttachmentKind.Sticker, "Pictures")]
    [InlineData(AttachmentKind.Video, "Movies")]
    [InlineData(AttachmentKind.Audio, "Music")]
    [InlineData(AttachmentKind.Voice, "Music")]
    [InlineData(AttachmentKind.Text, "Download")]
    [InlineData(AttachmentKind.File, "Download")]
    public void AndroidFolderMatchesTheSavedCollection(AttachmentKind kind, string folder)
    {
        Assert.Equal(folder, AttachmentExportFile.AndroidFolderName(kind));
    }
}
