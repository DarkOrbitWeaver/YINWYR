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

    [Fact]
    public async Task WriteRollsBackNewFileWhenAuthorizationIsLostDuringCommit()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-export-");
        try
        {
            int checks = 0;
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                AttachmentExportFile.WriteAsync(directory.FullName, "photo.jpg", [2], CancellationToken.None,
                    () => Interlocked.Increment(ref checks) == 1));
            Assert.Empty(directory.GetFiles());
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task CommitGateSerializesCancellationAndCommit()
    {
        var gate = new AttachmentExportGate();
        gate.Cancel();
        int commits = 0;
        Assert.False(gate.TryCommit(() => true, () => commits++));
        Assert.Equal(0, commits);

        var active = new AttachmentExportGate();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var commit = Task.Run(() => active.TryCommit(() => true, () =>
        {
            entered.Set();
            release.Wait();
            commits++;
        }));
        Assert.True(entered.Wait(1000));
        var cancel = Task.Run(active.Cancel);
        _ = await Task.WhenAny(cancel, Task.Delay(50));
        Assert.False(cancel.IsCompleted);
        release.Set();
        Assert.True(await commit);
        await cancel.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(active.TryCommit(() => true, () => commits++));
        Assert.Equal(1, commits);

        var directory = Directory.CreateTempSubdirectory("yinwyr-export-");
        try
        {
            var cancelled = new AttachmentExportGate();
            cancelled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                AttachmentExportFile.WriteAsync(directory.FullName, "photo.jpg", [1], CancellationToken.None,
                    () => true, cancelled));
            Assert.Empty(directory.GetFiles());

            var committed = new AttachmentExportGate();
            string name = await AttachmentExportFile.WriteAsync(directory.FullName, "kept.jpg", [3],
                CancellationToken.None, () => true, committed);
            committed.Cancel();
            Assert.Equal("kept.jpg", name);
            Assert.Equal(new byte[] { 3 }, await File.ReadAllBytesAsync(Path.Combine(directory.FullName, name)));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void PendingMediaNamesUseTheOwnedNamespace()
    {
        string ns = new('a', 32);
        Guid id = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        string name = AttachmentExportFile.PendingMediaName(ns, id);
        Assert.StartsWith(".yinwyr-" + ns + "-", name);
        Assert.EndsWith(".partial", name);
        Assert.Equal(".yinwyr-" + ns + "-%.partial", AttachmentExportFile.PendingMediaPattern(ns));
        Assert.Throws<ArgumentException>(() => AttachmentExportFile.PendingMediaName("NOT-HEX", id));
    }

    [Fact]
    public void CleanupRemovesOnlyOwnedPartialExports()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-export-");
        try
        {
            File.WriteAllBytes(Path.Combine(directory.FullName, ".yinwyr-stale.partial"), [1]);
            File.WriteAllBytes(Path.Combine(directory.FullName, "keep.txt"), [2]);
            Assert.Equal(1, AttachmentExportFile.CleanupStalePartials(directory.FullName));
            Assert.False(File.Exists(Path.Combine(directory.FullName, ".yinwyr-stale.partial")));
            Assert.True(File.Exists(Path.Combine(directory.FullName, "keep.txt")));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public void DownloadDestinationAndSavedSummaryUseResolvedFolders()
    {
        string profile = Path.Combine(Path.GetTempPath(), "profile");
        string documents = Path.Combine(Path.GetTempPath(), "documents");
        Assert.Equal(Path.Combine(profile, "Downloads", "YINWYR"),
            AttachmentExportFile.WindowsDownloadDirectory(profile, documents));
        Assert.Equal(Path.Combine(documents, "Downloads", "YINWYR"),
            AttachmentExportFile.WindowsDownloadDirectory("", documents));
        Assert.Equal("Saved to Pictures/YINWYR/a.jpg",
            AttachmentExportFile.FormatSavedSummary(["Pictures/YINWYR/a.jpg"]));
        string mixed = AttachmentExportFile.FormatSavedSummary(
            ["Pictures/YINWYR/a.jpg", "Music/YINWYR/song.m4a", "Pictures/YINWYR/b.jpg"]);
        Assert.Contains("2 in Pictures/YINWYR", mixed);
        Assert.Contains("1 in Music/YINWYR", mixed);
    }

}
