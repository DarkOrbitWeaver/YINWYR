using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class VoiceNoteTests
{
    [Fact]
    public void CaptureProducesBoundedCanonicalWaveAndClearsOwnedSamples()
    {
        using var capture = new VoiceNoteCaptureBuffer();
        short[] input = [0, short.MinValue, 16384, 0];
        Assert.False(capture.Append(input));
        Assert.Equal(255, capture.Waveform(1)[0]);
        using var note = capture.Finish();
        var samples = note.Samples;
        Assert.Equal(input, samples.ToArray());
        byte[] wave = note.EncodeWave();
        try
        {
            using var decoded = VoiceNotePcm.DecodeWave(wave);
            Assert.Equal(input, decoded.Samples.ToArray());
            Assert.Equal(255, decoded.Waveform(1)[0]);
            wave[24] ^= 1;
            Assert.Throws<InvalidDataException>(() => VoiceNotePcm.DecodeWave(wave));
        }
        finally { CryptographicOperations.ZeroMemory(wave); }
        note.Dispose();
        Assert.All(samples.ToArray(), sample => Assert.Equal(0, sample));
        Assert.Throws<ObjectDisposedException>(() => note.EncodeWave());
        Assert.Throws<ObjectDisposedException>(() => capture.Append(input));
    }

    [Fact]
    public void StreamingWaveformFillsThenSlidesAtAFixedTimeWidth()
    {
        using var capture = new VoiceNoteCaptureBuffer();
        short[] quiet = Enumerable.Repeat((short)800, 400).ToArray();
        capture.Append(quiet);
        byte[] start = capture.StreamingWaveform(4);
        Assert.True(start[0] > 0);
        Assert.Equal(0, start[^1]);

        capture.Append(quiet);
        capture.Append(quiet);
        capture.Append(quiet);
        short[] loud = Enumerable.Repeat(short.MinValue, 400).ToArray();
        capture.Append(loud);
        byte[] sliding = capture.StreamingWaveform(4);
        Assert.All(sliding, bar => Assert.InRange(bar, (byte)1, (byte)255));
        Assert.Equal(255, sliding[^1]);
        Assert.True(sliding[0] < sliding[^1]);
    }

    [Fact]
    public void CaptureStopsAtTheLimitAndRejectsEmptyNotes()
    {
        using var empty = new VoiceNoteCaptureBuffer();
        Assert.Throws<InvalidOperationException>(() => empty.Finish());
        using var capture = new VoiceNoteCaptureBuffer();
        Assert.True(capture.Append(new short[VoiceNotePcm.MaxSamples + 1]));
        using var note = capture.Finish();
        Assert.Equal(VoiceNotePcm.MaxSamples, note.Samples.Length);
        Assert.Throws<InvalidDataException>(() => VoiceNotePcm.DecodeWave(new byte[44]));
    }

    [Fact]
    public void VoiceDraftUsesTheAttachmentVaultAndCannotReplaceAnotherDraft()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-voice-");
        byte[] key = RandomNumberGenerator.GetBytes(32), group = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "test.vault"), key);
            vault.EnsureConversation(new StoredConversation("chat", RandomNumberGenerator.GetBytes(32), group, false, false, false, 1));
            using var capture = new VoiceNoteCaptureBuffer();
            capture.Append([100, -200, 300]);
            using var note = capture.Finish();
            Guid id = vault.StageVoiceAttachment(group, "chat", note, default);
            var draft = Assert.Single(vault.ReadAttachmentDrafts("chat", group));
            Assert.Equal(id, draft.Id);
            Assert.Equal(AttachmentKind.Voice, draft.Info.Kind);
            Assert.False(draft.IsTextDraft);
            using (var staged = vault.ReadStagedAttachmentForTransfer(group, id))
            {
                byte[] wave = AttachmentManifest.Open(staged.Manifest, group, staged.Ciphertext);
                try
                {
                    using var decoded = VoiceNotePcm.DecodeWave(wave);
                    Assert.Equal(new short[] { 100, -200, 300 }, decoded.Samples.ToArray());
                }
                finally { CryptographicOperations.ZeroMemory(wave); }
            }
            Assert.Throws<InvalidOperationException>(() => vault.StageVoiceAttachment(group, "chat", note, default));
            Assert.Equal(id, Assert.Single(vault.ReadAttachmentDrafts("chat", group)).Id);
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }
}
