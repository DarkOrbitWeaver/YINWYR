using System.Security.Cryptography;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Messaging;

public sealed record ProfileUpdatePayload(
    long Revision,
    string? DisplayName,
    ProfileVisibility Visibility,
    byte[]? AvatarBytes,
    byte[]? AvatarSha256)
{
    public byte[] Encode()
    {
        int count = 2;
        if (DisplayName is not null) count++;
        if (AvatarBytes is { Length: > 0 }) count += 2;
        using var w = new CborCanonicalWriter(256 + (AvatarBytes?.Length ?? 0));
        w.WriteMapHeader(count);
        w.WriteUInt(1);
        w.WriteInt(Revision);
        if (DisplayName is not null)
        {
            w.WriteUInt(2);
            w.WriteText(DisplayName);
        }
        w.WriteUInt(3);
        w.WriteInt((int)Visibility);
        if (AvatarBytes is { Length: > 0 })
        {
            byte[] hash = AvatarSha256 is { Length: 32 } ? AvatarSha256 : SHA256.HashData(AvatarBytes);
            w.WriteUInt(4);
            w.WriteBytes(hash);
            w.WriteUInt(5);
            w.WriteBytes(AvatarBytes);
        }
        return w.ToArray();
    }

    public static ProfileUpdatePayload Decode(ReadOnlySpan<byte> bytes)
    {
        var r = new CborCanonicalReader(bytes);
        int count = r.ReadMapHeader(8);
        long rev = 0;
        int vis = 0;
        string? name = null;
        byte[]? hash = null;
        byte[]? avatar = null;
        bool sawRev = false, sawVis = false;
        byte[]? prevKey = null;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> keyBytes = r.ReadEncodedMapKeyAndAdvance(out long key);
            if (prevKey is not null && CborCanonicalWriter.CompareCanonicalBytes(prevKey, keyBytes) >= 0)
                throw new InvalidDataException("Profile update map keys must be canonical and unique.");
            prevKey = keyBytes.ToArray();
            switch (key)
            {
                case 1: rev = r.ReadInt64(); sawRev = true; break;
                case 2: name = r.ReadText(64); break;
                case 3: vis = (int)r.ReadInt64(); sawVis = true; break;
                case 4: hash = r.ReadBytes(32).ToArray(); break;
                case 5: avatar = r.ReadBytes(EncryptedVault.MaxSyncedAvatarBytes).ToArray(); break;
                default: throw new InvalidDataException("Unknown field in profile update.");
            }
        }
        r.EnsureConsumed();
        if (!sawRev || !sawVis || rev <= 0 || !Enum.IsDefined(typeof(ProfileVisibility), vis))
            throw new InvalidDataException("Invalid profile update payload.");
        if (avatar is { Length: > 0 })
        {
            if (hash is not { Length: 32 } || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(avatar), hash))
                throw new InvalidDataException("Profile avatar digest mismatch.");
        }
        else if (hash is not null)
        {
            throw new InvalidDataException("Profile avatar hash present without avatar data.");
        }
        return new ProfileUpdatePayload(rev, name, (ProfileVisibility)vis, avatar, hash);
    }
}

public sealed record GroupMetaPayload(
    string Title,
    long Revision,
    IReadOnlyList<byte[]> MemberIds,
    IReadOnlyList<byte[]> AdminIds,
    long UpdatedAtUnixSeconds,
    byte[]? GroupId = null)
{
    public byte[] Encode()
    {
        bool hasGroupId = GroupId is { Length: 32 };
        using var w = new CborCanonicalWriter(288 + (MemberIds.Count + AdminIds.Count) * 36);
        w.WriteMapHeader(hasGroupId ? 6 : 5);
        w.WriteUInt(1);
        w.WriteText(Title);
        w.WriteUInt(2);
        w.WriteInt(Revision);
        w.WriteUInt(3);
        w.WriteArrayHeader(MemberIds.Count);
        foreach (byte[] id in MemberIds) w.WriteBytes(id);
        w.WriteUInt(4);
        w.WriteArrayHeader(AdminIds.Count);
        foreach (byte[] id in AdminIds) w.WriteBytes(id);
        w.WriteUInt(5);
        w.WriteInt(UpdatedAtUnixSeconds);
        if (hasGroupId)
        {
            w.WriteUInt(6);
            w.WriteBytes(GroupId!);
        }
        return w.ToArray();
    }

    public static GroupMetaPayload Decode(ReadOnlySpan<byte> bytes)
    {
        var r = new CborCanonicalReader(bytes);
        int count = r.ReadMapHeader(8);
        string? title = null;
        long rev = 0, updated = 0;
        bool sawUpdated = false;
        var members = new List<byte[]>();
        var admins = new List<byte[]>();
        byte[]? groupId = null;
        byte[]? prevKey = null;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> keyBytes = r.ReadEncodedMapKeyAndAdvance(out long key);
            if (prevKey is not null && CborCanonicalWriter.CompareCanonicalBytes(prevKey, keyBytes) >= 0)
                throw new InvalidDataException("Group metadata map keys must be canonical and unique.");
            prevKey = keyBytes.ToArray();
            switch (key)
            {
                case 1: title = r.ReadText(EncryptedVault.MaxGroupTitleLength); break;
                case 2: rev = r.ReadInt64(); break;
                case 3:
                {
                    int n = r.ReadArrayHeader(EncryptedVault.MaxGroupMembers);
                    for (int j = 0; j < n; j++) members.Add(r.ReadBytes(32).ToArray());
                    break;
                }
                case 4:
                {
                    int n = r.ReadArrayHeader(EncryptedVault.MaxGroupMembers);
                    for (int j = 0; j < n; j++) admins.Add(r.ReadBytes(32).ToArray());
                    break;
                }
                case 5: updated = r.ReadInt64(); sawUpdated = true; break;
                case 6: groupId = r.ReadBytes(32).ToArray(); break;
                default: throw new InvalidDataException("Unknown field in group metadata.");
            }
        }
        r.EnsureConsumed();
        if (string.IsNullOrWhiteSpace(title) || rev <= 0 || !sawUpdated || updated < 0)
            throw new InvalidDataException("Invalid group metadata payload.");
        if (members.Count == 0 || admins.Count == 0)
            throw new InvalidDataException("Group metadata requires at least one member and admin.");
        var memberSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (byte[] id in members)
            if (id.Length != 32 || !memberSet.Add(Convert.ToHexString(id)))
                throw new InvalidDataException("Group metadata contains invalid or duplicate member ID.");
        var adminSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (byte[] id in admins)
        {
            if (id.Length != 32) throw new InvalidDataException("Group metadata contains invalid admin ID.");
            string hex = Convert.ToHexString(id);
            if (!adminSet.Add(hex) || !memberSet.Contains(hex))
                throw new InvalidDataException("Group metadata admins must be unique members.");
        }
        return new GroupMetaPayload(title, rev, members, admins, updated, groupId);
    }
}

public enum GroupMessageAction : byte
{
    Text = 0,
    Edit = 1,
    Delete = 2
}

public sealed record GroupMessagePayload(
    byte[] GroupId,
    string EventId,
    string BodyText,
    string? ReplyToId,
    long SentAtUnixSeconds,
    GroupMessageAction Action = GroupMessageAction.Text,
    string? TargetEventId = null,
    long EditRevision = 0)
{
    public byte[] Encode()
    {
        if (GroupId.Length != 32) throw new ArgumentException("Group ID must be 32 bytes.", nameof(GroupId));
        if (string.IsNullOrWhiteSpace(EventId) || EventId.Length > 64) throw new ArgumentException("Invalid event ID.", nameof(EventId));
        using var w = new CborCanonicalWriter(256 + BodyText.Length * 4);
        int mapLen = 4 + (ReplyToId is not null ? 1 : 0) + (Action != GroupMessageAction.Text ? 1 : 0)
            + (TargetEventId is not null ? 1 : 0) + (EditRevision > 0 ? 1 : 0);
        w.WriteMapHeader(mapLen);
        w.WriteUInt(1);
        w.WriteBytes(GroupId);
        w.WriteUInt(2);
        w.WriteText(EventId);
        w.WriteUInt(3);
        w.WriteText(BodyText);
        if (ReplyToId is not null)
        {
            w.WriteUInt(4);
            w.WriteText(ReplyToId);
        }
        w.WriteUInt(5);
        w.WriteInt(SentAtUnixSeconds);
        if (Action != GroupMessageAction.Text)
        {
            w.WriteUInt(6);
            w.WriteUInt((ulong)Action);
        }
        if (TargetEventId is not null)
        {
            w.WriteUInt(7);
            w.WriteText(TargetEventId);
        }
        if (EditRevision > 0)
        {
            w.WriteUInt(8);
            w.WriteInt(EditRevision);
        }
        return w.ToArray();
    }

    public static GroupMessagePayload Decode(ReadOnlySpan<byte> bytes)
    {
        var r = new CborCanonicalReader(bytes);
        int count = r.ReadMapHeader(8);
        byte[]? groupId = null;
        string? eventId = null;
        string? body = null;
        string? replyTo = null;
        long sentAt = 0;
        var action = GroupMessageAction.Text;
        string? targetEventId = null;
        long editRevision = 0;
        byte[]? prevKey = null;
        for (int i = 0; i < count; i++)
        {
            ReadOnlySpan<byte> keyBytes = r.ReadEncodedMapKeyAndAdvance(out long key);
            if (prevKey is not null && CborCanonicalWriter.CompareCanonicalBytes(prevKey, keyBytes) >= 0)
                throw new InvalidDataException("Group message map keys must be canonical and unique.");
            prevKey = keyBytes.ToArray();
            switch (key)
            {
                case 1: groupId = r.ReadBytes(32).ToArray(); break;
                case 2: eventId = r.ReadText(64); break;
                case 3: body = r.ReadText(AuthenticatedAppEvent.MaxBodyUtf8Bytes); break;
                case 4: replyTo = r.ReadText(64); break;
                case 5: sentAt = r.ReadInt64(); break;
                case 6:
                    long rawAction = r.ReadInt64();
                    if (rawAction is < 0 or > 2) throw new InvalidDataException("Unknown group message action.");
                    action = (GroupMessageAction)rawAction;
                    break;
                case 7: targetEventId = r.ReadText(64); break;
                case 8: editRevision = r.ReadInt64(); break;
                default: throw new InvalidDataException("Unknown field in group message.");
            }
        }
        r.EnsureConsumed();
        if (groupId is not { Length: 32 } || string.IsNullOrWhiteSpace(eventId) || sentAt <= 0 || body is null)
            throw new InvalidDataException("Invalid group message payload.");
        if (editRevision < 0) throw new InvalidDataException("Invalid group edit revision.");
        if (action == GroupMessageAction.Text)
        {
            if (targetEventId is not null || editRevision != 0)
                throw new InvalidDataException("Group text message cannot set edit/delete fields.");
            if (string.IsNullOrWhiteSpace(MessageText.Normalize(body)))
                throw new InvalidDataException("Group text message body is empty.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(targetEventId) || string.Equals(eventId, targetEventId, StringComparison.Ordinal))
                throw new InvalidDataException("Group edit/delete requires a distinct target event ID.");
            if (action == GroupMessageAction.Edit && string.IsNullOrWhiteSpace(MessageText.Normalize(body)))
                throw new InvalidDataException("Group edit body is empty.");
            if (action == GroupMessageAction.Delete && body.Length != 0)
                throw new InvalidDataException("Group delete body must be empty.");
        }
        return new GroupMessagePayload(groupId, eventId, body, replyTo, sentAt, action, targetEventId, editRevision);
    }
}

// Tracks ephemeral typing indicators (6s TTL) and peer online/last-seen state (120s online window).
// Nothing here is written to disk or exposed to the server.
public sealed class PresenceTracker
{
    public static readonly TimeSpan TypingTtl = TimeSpan.FromSeconds(6);
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromSeconds(120);

    private readonly object gate = new();
    private readonly Dictionary<(string ChatId, string AccountId), DateTimeOffset> typingUntil = new();
    private readonly Dictionary<(string ChatId, string AccountId), DateTimeOffset> groupTypingUntil = new();
    private readonly Dictionary<string, DateTimeOffset> lastActiveByAccount = new(StringComparer.Ordinal);

    public static bool MaySharePresence(OnlineStatusVisibility policy, FriendTrustState? peerTrust) => policy switch
    {
        OnlineStatusVisibility.Nobody => false,
        OnlineStatusVisibility.Everyone => peerTrust != FriendTrustState.Blocked,
        _ => peerTrust is FriendTrustState.Verified or FriendTrustState.PendingVerification
    };

    public void RecordTyping(string chatId, string senderAccountId, bool isTyping, DateTimeOffset nowUtc)
    {
        lock (gate)
        {
            var key = (chatId, senderAccountId);
            if (!isTyping) { typingUntil.Remove(key); return; }
            typingUntil[key] = nowUtc + TypingTtl;
        }
    }

    public bool IsAnyoneTyping(string chatId, DateTimeOffset nowUtc, out string? firstAccountId)
    {
        lock (gate)
        {
            firstAccountId = null;
            List<(string, string)>? expired = null;
            foreach (var (key, until) in typingUntil)
            {
                if (until <= nowUtc)
                {
                    expired ??= [];
                    expired.Add(key);
                    continue;
                }
                if (firstAccountId is null && key.ChatId == chatId)
                    firstAccountId = key.AccountId;
            }
            if (expired is not null)
                foreach (var k in expired) typingUntil.Remove(k);
            return firstAccountId is not null;
        }
    }

    public void RecordGroupTyping(string chatId, string senderAccountId, DateTimeOffset expiresAt, DateTimeOffset now)
    {
        if (expiresAt <= now) return;
        lock (gate)
        {
            foreach (var entry in groupTypingUntil)
                if (entry.Value <= now) groupTypingUntil.Remove(entry.Key);
            var key = (chatId, senderAccountId);
            if (!groupTypingUntil.TryGetValue(key, out var previous) || previous < expiresAt)
                groupTypingUntil[key] = expiresAt;
        }
    }

    public string? DescribeGroupTyping(string chatId, IReadOnlyList<GroupMemberEntry>? members, DateTimeOffset now)
    {
        if (members is null) return null;
        lock (gate)
        {
            int count = 0;
            string? first = null;
            string? second = null;
            foreach (var member in members)
            {
                if (!groupTypingUntil.TryGetValue((chatId, member.AccountId), out var expiry) || expiry <= now)
                    continue;
                count++;
                if (count == 1) first = member.DisplayName;
                if (count == 2) second = member.DisplayName;
            }
            return count switch
            {
                0 => null,
                1 => $"{first} is typing…",
                2 => $"{first} and {second} are typing…",
                _ => $"{count} people are typing…"
            };
        }
    }

    public void ClearGroupTyping()
    {
        lock (gate) groupTypingUntil.Clear();
    }

    public void RecordPresencePing(string accountId, DateTimeOffset nowUtc)
    {
        lock (gate)
        {
            lastActiveByAccount[accountId] = nowUtc;
        }
    }

    public string? DescribePresence(string accountId, DateTimeOffset nowUtc)
    {
        DateTimeOffset seen;
        lock (gate)
        {
            if (!lastActiveByAccount.TryGetValue(accountId, out seen)) return null;
        }
        var age = nowUtc - seen;
        if (age <= OnlineWindow) return "Online";
        if (age < TimeSpan.FromHours(1)) return $"Last seen {Math.Max(1, (int)age.TotalMinutes)}m ago";
        if (age < TimeSpan.FromDays(1)) return $"Last seen {(int)age.TotalHours}h ago";
        return $"Last seen {seen.LocalDateTime:MMM d}";
    }

    public void Clear()
    {
        lock (gate)
        {
            typingUntil.Clear();
            groupTypingUntil.Clear();
            lastActiveByAccount.Clear();
        }
    }
}
