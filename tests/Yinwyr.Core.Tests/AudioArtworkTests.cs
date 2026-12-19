using System.Buffers.Binary;
using Yinwyr.Core.Media;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class AudioArtworkTests
{
    [Fact]
    public void ExtractsBoundedEmbeddedMp4Cover()
    {
        byte[] jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0xFF, 0xD9];
        byte[] dataPayload = [0, 0, 0, 13, 0, 0, 0, 0, .. jpeg];
        byte[] cover = Box("covr", Box("data", dataPayload));
        byte[] meta = Box("meta", [0, 0, 0, 0, .. Box("ilst", cover)]);
        byte[] file = [.. Box("ftyp", System.Text.Encoding.ASCII.GetBytes("M4A 0000")), .. Box("moov", Box("udta", meta))];

        byte[]? extracted = AudioArtwork.TryExtract(file);

        Assert.Equal(jpeg, extracted);
    }

    [Fact]
    public void RejectsInvalidCoverPayloadAndBrokenBoxSizes()
    {
        byte[] dataPayload = [0, 0, 0, 13, 0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];
        byte[] invalid = Box("moov", Box("udta", Box("meta", [0, 0, 0, 0, .. Box("ilst", Box("covr", Box("data", dataPayload)))])));
        Assert.Null(AudioArtwork.TryExtract(invalid));

        byte[] broken = [0, 0, 1, 0, (byte)'m', (byte)'o', (byte)'o', (byte)'v', 0, 0, 0, 8];
        Assert.Null(AudioArtwork.TryExtract(broken));
    }

    private static byte[] Box(string type, byte[] payload)
    {
        byte[] result = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(result, result.Length);
        System.Text.Encoding.ASCII.GetBytes(type, result.AsSpan(4, 4));
        payload.CopyTo(result, 8);
        return result;
    }
}
