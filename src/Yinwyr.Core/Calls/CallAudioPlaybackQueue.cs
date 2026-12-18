namespace Yinwyr.Core.Calls;

// Bounded queue that turns decoded PCM into fixed 20 ms playback frames.
public sealed class CallAudioPlaybackQueue
{
    private const int MaxQueuedFrames = 50;
    private readonly object gate = new();
    private readonly Queue<short[]> frames = new();
    private readonly short[] partial = new short[CallAudioFormat.FrameSamples];
    private int partialCount;

    public void Enqueue(ReadOnlySpan<short> samples)
    {
        if (samples.IsEmpty) return;
        lock (gate)
        {
            int offset = 0;
            if (partialCount > 0)
            {
                int take = Math.Min(CallAudioFormat.FrameSamples - partialCount, samples.Length);
                samples[..take].CopyTo(partial.AsSpan(partialCount));
                partialCount += take;
                offset += take;
                if (partialCount == CallAudioFormat.FrameSamples)
                {
                    EnqueueLocked(partial);
                    partialCount = 0;
                }
            }
            while (offset + CallAudioFormat.FrameSamples <= samples.Length)
            {
                EnqueueLocked(samples.Slice(offset, CallAudioFormat.FrameSamples));
                offset += CallAudioFormat.FrameSamples;
            }
            if (offset < samples.Length)
            {
                int rest = samples.Length - offset;
                samples[offset..].CopyTo(partial.AsSpan(0, rest));
                partialCount = rest;
            }
        }
    }

    public bool TryDequeue(Span<short> destination)
    {
        if (destination.Length != CallAudioFormat.FrameSamples)
            throw new ArgumentException("Playback buffer must hold one complete call frame.", nameof(destination));
        lock (gate)
        {
            if (frames.Count == 0) return false;
            frames.Dequeue().CopyTo(destination);
            return true;
        }
    }

    public void Clear()
    {
        lock (gate)
        {
            frames.Clear();
            Array.Clear(partial);
            partialCount = 0;
        }
    }

    private void EnqueueLocked(ReadOnlySpan<short> frame)
    {
        if (frames.Count >= MaxQueuedFrames) frames.Dequeue();
        frames.Enqueue(frame.ToArray());
    }
}
