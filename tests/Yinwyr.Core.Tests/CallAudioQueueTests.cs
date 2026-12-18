using Yinwyr.Core.Calls;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class CallAudioQueueTests
{
    [Fact]
    public void Queue_Combines_Samples_Into_Fixed_Twenty_Millisecond_Frames()
    {
        var queue = new CallAudioPlaybackQueue();
        short[] first = Enumerable.Repeat((short)1, 1_000).ToArray();
        short[] second = Enumerable.Repeat((short)2, 920).ToArray();
        queue.Enqueue(first);
        queue.Enqueue(second);
        short[] frame = new short[CallAudioFormat.FrameSamples];
        Assert.True(queue.TryDequeue(frame));
        Assert.All(frame.AsSpan(0, 1_000).ToArray(), sample => Assert.Equal(1, sample));
        Assert.All(frame.AsSpan(1_000).ToArray(), sample => Assert.Equal(2, sample));
        Assert.False(queue.TryDequeue(frame));
    }

    [Fact]
    public void Queue_Drops_Oldest_Frames_And_Clear_Resets_Partial_Input()
    {
        var queue = new CallAudioPlaybackQueue();
        for (short value = 0; value < 60; value++)
            queue.Enqueue(Enumerable.Repeat(value, CallAudioFormat.FrameSamples).ToArray());
        short[] frame = new short[CallAudioFormat.FrameSamples];
        Assert.True(queue.TryDequeue(frame));
        Assert.Equal((short)10, frame[0]);
        Assert.Equal((short)10, frame[^1]);

        queue.Enqueue(Enumerable.Repeat((short)99, 500).ToArray());
        queue.Clear();
        Assert.False(queue.TryDequeue(frame));
        queue.Enqueue(Enumerable.Repeat((short)7, CallAudioFormat.FrameSamples).ToArray());
        Assert.True(queue.TryDequeue(frame));
        Assert.Equal((short)7, frame[0]);
    }
}
