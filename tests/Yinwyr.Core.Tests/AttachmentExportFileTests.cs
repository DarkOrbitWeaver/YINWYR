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
}
