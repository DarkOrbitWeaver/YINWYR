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
        for (int i = 0; i < count; i++)
        {
            long key = r.ReadInt64();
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
        return new ProfileUpdatePayload(rev, name, (ProfileVisibility)vis, avatar, hash);
    }
}

public sealed record GroupMetaPayload(
    string Title,
    long Revision,
    IReadOnlyList<byte[]> MemberIds,
    IReadOnlyList<byte[]> AdminIds,
    long UpdatedAtUnixSeconds)
{
    public byte[] Encode()
    {
        using var w = new CborCanonicalWriter(256 + (MemberIds.Count + AdminIds.Count) * 36);
        w.WriteMapHeader(5);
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
        return w.ToArray();
    }

    public static GroupMetaPayload Decode(ReadOnlySpan<byte> bytes)
    {
        var r = new CborCanonicalReader(bytes);
        int count = r.ReadMapHeader(8);
        string? title = null;
        long rev = 0, updated = 0;
        var members = new List<byte[]>();
        var admins = new List<byte[]>();
        for (int i = 0; i < count; i++)
        {
            long key = r.ReadInt64();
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
                case 5: updated = r.ReadInt64(); break;
                default: throw new InvalidDataException("Unknown field in group metadata.");
            }
        }
        r.EnsureConsumed();
        if (string.IsNullOrWhiteSpace(title) || rev <= 0)
            throw new InvalidDataException("Invalid group metadata payload.");
        return new GroupMetaPayload(title, rev, members, admins, updated);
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
            lastActiveByAccount.Clear();
        }
    }
}
