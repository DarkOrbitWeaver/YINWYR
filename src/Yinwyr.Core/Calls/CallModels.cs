using System.Security.Cryptography;

namespace Yinwyr.Core.Calls;

public enum CallPhase
{
    Ringing = 1,
    Active = 2,
    Ended = 3,
}

public enum CallConnectionState
{
    Ringing = 1,
    Connecting = 2,
    Connected = 3,
    Reconnecting = 4,
    Ended = 5,
    Failed = 6,
}

public sealed record PendingCall(
    byte[] CallId,
    byte[] ContextHash,
    byte[] CallerAccountId,
    byte[] CallerDeviceId,
    long CreatedAtUnixSeconds,
    long ExpiresAtUnixSeconds);

public sealed record CallTrackInfo(CallTrackKind Kind, string PublishSessionId);

public sealed record CallParticipant(
    byte[] AccountId,
    byte[] DeviceId,
    string SfuSessionId,
    IReadOnlyList<CallTrackInfo> Tracks);

public sealed record CallSnapshot(byte[] CallId, byte[] ContextHash, CallPhase Phase, IReadOnlyList<CallParticipant> Participants);

public sealed record SfuSessionInfo(string PublishSessionId, string ReceiveSessionId, long ExpiresAtUnixSeconds);
public sealed record SfuReceiveSessionInfo(string ReceiveSessionId, long ExpiresAtUnixSeconds);

public sealed record SfuCallDescription(string Type, string Sdp, bool RequiresImmediateRenegotiation, string? TrackName = null);

public sealed record DirectCallSession(
    string ChatId,
    byte[] CallId,
    byte[] ContextHash,
    byte[] GroupId,
    ulong GroupEpoch,
    byte[] PeerAccountId,
    CallSnapshot Snapshot,
    bool IsCaller);

public sealed record IncomingDirectCall(string ChatId, PendingCall Pending, byte[] GroupId);

public static class CallContextHash
{
    private const string Domain = "yinwyr-call-context-v1";

    public static byte[] Derive(ReadOnlySpan<byte> groupId)
    {
        if (groupId.Length != 32) throw new ArgumentException("Conversation group ID must be 32 bytes.", nameof(groupId));
        byte[] domain = System.Text.Encoding.ASCII.GetBytes(Domain);
        byte[] input = new byte[domain.Length + groupId.Length];
        domain.CopyTo(input, 0);
        groupId.CopyTo(input.AsSpan(domain.Length));
        try
        {
            return SHA256.HashData(input);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
        }
    }
}

public sealed record CallIceServer(IReadOnlyList<string> Urls, string? Username = null, string? Credential = null);
