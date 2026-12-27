using System.Buffers.Binary;

namespace Yinwyr.Core.Messaging;

internal readonly record struct GroupTypingSignal(string ChatId, long Revision)
{
    internal const int LifetimeSeconds = 6;

    internal static byte[] Encode(byte[] groupId, long revision)
    {
        if (groupId.Length != 32 || revision <= 0) throw new ArgumentException("Invalid group typing scope.");
        byte[] payload = new byte[40];
        groupId.CopyTo(payload, 0);
        BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(32), revision);
        return payload;
    }

    internal static bool TryDecode(byte[]? payload, out GroupTypingSignal signal)
    {
        signal = default;
        if (payload is not { Length: 40 }) return false;
        long revision = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(32));
        if (revision <= 0) return false;
        signal = new GroupTypingSignal(Convert.ToHexString(payload.AsSpan(0, 32)), revision);
        return true;
    }

    internal static bool IsCurrent(AuthenticatedAppEvent appEvent, long now) =>
        appEvent.CreatedAtUnixSeconds <= now + 1 &&
        appEvent.ExpiresAtUnixSeconds is long expires && expires > now &&
        expires - appEvent.CreatedAtUnixSeconds == LifetimeSeconds;
}
