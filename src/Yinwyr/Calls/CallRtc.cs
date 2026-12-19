using System.Diagnostics;
using SIPSorcery.Net;

namespace Yinwyr.Calls;

internal static class CallRtc
{
    internal static async Task WaitForConnectionAsync(RTCPeerConnection peer, string role, CancellationToken ct)
    {
        var timeout = Stopwatch.StartNew();
        while (peer.connectionState is not (RTCPeerConnectionState.connected or
               RTCPeerConnectionState.failed or RTCPeerConnectionState.closed))
        {
            if (timeout.Elapsed > TimeSpan.FromSeconds(15))
                throw new IOException($"The call {role} connection timed out.");
            await Task.Delay(50, ct).ConfigureAwait(false);
        }
        if (peer.connectionState != RTCPeerConnectionState.connected)
            throw new IOException($"The call {role} connection failed.");
    }

    internal static string ExtractMid(string sdp, string mediaPrefix)
    {
        bool inSection = false;
        foreach (string line in sdp.Split('\n'))
        {
            string trimmed = line.Trim();
            if (trimmed.StartsWith("m=", StringComparison.Ordinal))
            {
                if (inSection) break;
                inSection = trimmed.StartsWith("m=" + mediaPrefix + " ", StringComparison.Ordinal);
                continue;
            }
            if (inSection && trimmed.StartsWith("a=mid:", StringComparison.Ordinal))
            {
                string mid = trimmed[6..].Trim();
                if (mid.Length is > 0 and <= 32) return mid;
                break;
            }
        }
        throw new InvalidDataException($"The call offer has no {mediaPrefix} media ID.");
    }
}