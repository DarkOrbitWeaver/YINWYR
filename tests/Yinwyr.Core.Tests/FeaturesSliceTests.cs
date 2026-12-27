using System.Security.Cryptography;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class FeaturesSliceTests
{
    [Fact]
    public void PresencePrivacyDefaultsAndTrackerTtlWork()
    {
        var dir = Directory.CreateTempSubdirectory("yinwyr-presence-");
        string path = Path.Combine(dir.FullName, "vault.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                var prefs = vault.ReadPrivacyPreferences();
                Assert.Equal(OnlineStatusVisibility.FriendsOnly, prefs.OnlineStatusVisibility);
                Assert.True(prefs.ShowTypingIndicators);

                vault.SetOnlineStatusVisibility(OnlineStatusVisibility.Nobody);
                vault.SetShowTypingIndicators(false);
                var updated = vault.ReadPrivacyPreferences();
                Assert.Equal(OnlineStatusVisibility.Nobody, updated.OnlineStatusVisibility);
                Assert.False(updated.ShowTypingIndicators);
            }

            Assert.True(PresenceTracker.MaySharePresence(OnlineStatusVisibility.FriendsOnly, FriendTrustState.Verified));
            Assert.False(PresenceTracker.MaySharePresence(OnlineStatusVisibility.FriendsOnly, FriendTrustState.Blocked));
            Assert.False(PresenceTracker.MaySharePresence(OnlineStatusVisibility.Nobody, FriendTrustState.Verified));
            Assert.True(PresenceTracker.MaySharePresence(OnlineStatusVisibility.Everyone, FriendTrustState.PendingVerification));
            Assert.False(PresenceTracker.MaySharePresence(OnlineStatusVisibility.Everyone, FriendTrustState.Blocked));

            var tracker = new PresenceTracker();
            var t0 = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);
            tracker.RecordTyping("chat-1", "alice", true, t0);
            Assert.True(tracker.IsAnyoneTyping("chat-1", t0.AddSeconds(2), out var who));
            Assert.Equal("alice", who);
            Assert.False(tracker.IsAnyoneTyping("chat-1", t0.AddSeconds(7), out _));

            tracker.RecordPresencePing("alice", t0);
            Assert.Equal("Online", tracker.DescribePresence("alice", t0.AddSeconds(90)));
            Assert.Equal("Last seen 5m ago", tracker.DescribePresence("alice", t0.AddMinutes(5)));
            Assert.Equal("Last seen 2h ago", tracker.DescribePresence("alice", t0.AddHours(2)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void GroupTypingCountsCurrentMembersAndExpiresEachSenderSeparately()
    {
        GroupMemberEntry[] members =
        [
            new("nadia", "Nadia", "nadia", false),
            new("tariq", "Tariq", "tariq", false),
            new("samira", "Samira", "samira", false)
        ];
        var tracker = new PresenceTracker();
        var now = DateTimeOffset.UnixEpoch.AddDays(10);
        tracker.RecordGroupTyping("trip", "outsider", now.AddSeconds(6), now);
        tracker.RecordGroupTyping("office", "tariq", now.AddSeconds(6), now);
        Assert.Null(tracker.DescribeGroupTyping("trip", members, now));

        tracker.RecordGroupTyping("trip", "nadia", now.AddSeconds(2), now);
        Assert.Equal("Nadia is typing…", tracker.DescribeGroupTyping("trip", members, now));
        tracker.RecordGroupTyping("trip", "tariq", now.AddSeconds(4), now);
        Assert.Equal("Nadia and Tariq are typing…", tracker.DescribeGroupTyping("trip", members, now));
        tracker.RecordGroupTyping("trip", "samira", now.AddSeconds(6), now);
        Assert.Equal("3 people are typing…", tracker.DescribeGroupTyping("trip", members, now));
        tracker.RecordGroupTyping("trip", "samira", now.AddSeconds(3), now);

        Assert.Equal("Tariq and Samira are typing…", tracker.DescribeGroupTyping("trip", members, now.AddSeconds(2)));
        Assert.Equal("Samira is typing…", tracker.DescribeGroupTyping("trip", members, now.AddSeconds(4)));
        Assert.Null(tracker.DescribeGroupTyping("trip", members[..2], now.AddSeconds(4)));
        Assert.Null(tracker.DescribeGroupTyping("trip", members, now.AddSeconds(6)));
        tracker.ClearGroupTyping();
        Assert.Null(tracker.DescribeGroupTyping("trip", members, now));
    }

    [Fact]
    public void GroupTypingFrameRequiresShortExpiryAndAnExactScope()
    {
        byte[] groupId = RandomNumberGenerator.GetBytes(32);
        var frame = new AuthenticatedAppEvent("typing", new byte[32], new byte[32], new byte[16], 100,
            ApplicationEventKind.GroupTypingIndicator, "", null, 100, 106, GroupTypingSignal.Encode(groupId, 3));
        var decoded = AuthenticatedAppEvent.DecodeForReceive(frame.Encode());
        Assert.True(GroupTypingSignal.TryDecode(decoded.BinaryPayload, out var scope));
        Assert.Equal(new GroupTypingSignal(Convert.ToHexString(groupId), 3), scope);
        Assert.True(GroupTypingSignal.IsCurrent(decoded, 100));
        Assert.False(GroupTypingSignal.IsCurrent(decoded, 98));
        Assert.False(GroupTypingSignal.IsCurrent(decoded, 106));
        Assert.Throws<InvalidDataException>(() => (frame with { ExpiresAtUnixSeconds = 107 }).Encode());
        Assert.Throws<InvalidDataException>(() => (frame with { ExpiresAtUnixSeconds = null }).Encode());
        Assert.Throws<InvalidDataException>(() => (frame with { BinaryPayload = new byte[40] }).Encode());
        Assert.Throws<InvalidDataException>(() => (frame with { BodyText = "draft" }).Encode());
    }

    [Fact]
    public void ProfileUpdateRoundTripAndMonotonicRevisionGuard()
    {
        byte[] avatar = RandomNumberGenerator.GetBytes(128);
        byte[] hash = SHA256.HashData(avatar);
        var encoded = new ProfileUpdatePayload(3, "Samira", ProfileVisibility.ContactsOnly, avatar, hash).Encode();
        var decoded = ProfileUpdatePayload.Decode(encoded);
        Assert.Equal(3, decoded.Revision);
        Assert.Equal("Samira", decoded.DisplayName);
        Assert.Equal(ProfileVisibility.ContactsOnly, decoded.Visibility);
        Assert.Equal(avatar, decoded.AvatarBytes);

        byte[] bad = encoded.ToArray();
        bad[^1] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => ProfileUpdatePayload.Decode(bad));

        var dir = Directory.CreateTempSubdirectory("yinwyr-profile-");
        string path = Path.Combine(dir.FullName, "vault.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] peerId = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(path, key);
            SeedOwnAccount(vault);
            SeedContact(vault, peerId, "Old Name", "samira");

            Assert.True(vault.UpsertPeerProfile(peerId, 2, "Samira", avatar, hash, ProfileVisibility.Everyone, 100));
            Assert.False(vault.UpsertPeerProfile(peerId, 2, "Stale", null, null, ProfileVisibility.Everyone, 101));
            Assert.False(vault.UpsertPeerProfile(peerId, 1, "Older", null, null, ProfileVisibility.Everyone, 102));

            var saved = vault.ReadPeerProfile(peerId);
            Assert.NotNull(saved);
            Assert.Equal(2, saved!.Revision);
            Assert.Equal("Samira", saved.DisplayName);
            Assert.Equal(avatar, saved.AvatarBytes);
            Assert.Equal("Samira", vault.FindContact(peerId)!.DisplayName);

            vault.SetLocalProfileDisplayName("Me");
            long r1 = vault.ReadLocalProfileRevision();
            vault.SetLocalProfileVisibility(ProfileVisibility.ContactsOnly);
            long r2 = vault.ReadLocalProfileRevision();
            Assert.True(r2 > r1 && r1 >= 1);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void GroupLifecycleAndPayloadRoundTripWork()
    {
        byte[] m1 = RandomNumberGenerator.GetBytes(32);
        byte[] m2 = RandomNumberGenerator.GetBytes(32);
        var encoded = new GroupMetaPayload("Design Crew", 4, [m1, m2], [m1], 5000).Encode();
        var decoded = GroupMetaPayload.Decode(encoded);
        Assert.Equal("Design Crew", decoded.Title);
        Assert.Equal(4, decoded.Revision);
        Assert.Equal(2, decoded.MemberIds.Count);
        Assert.Single(decoded.AdminIds);

        var dir = Directory.CreateTempSubdirectory("yinwyr-groups-");
        string path = Path.Combine(dir.FullName, "vault.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(path, key);
            SeedOwnAccount(vault);
            SeedContact(vault, m1, "Nadia", "nadia");
            SeedContact(vault, m2, "Tariq", "tariq");
            byte[] avatar = RandomNumberGenerator.GetBytes(64);
            vault.UpsertPeerProfile(m1, 5, "Nadia", avatar, SHA256.HashData(avatar), ProfileVisibility.Everyone, 100);

            string chatId = vault.CreateLocalGroup("Weekend Trip", [m1], 1000);
            Assert.Equal("Weekend Trip", vault.LoadGroupMeta(chatId)!.Title);
            Assert.Equal(2, vault.LoadGroupMembers(chatId).Count);

            Assert.True(vault.RenameLocalGroup(chatId, "Atlas Trip", 1010));
            Assert.Equal(1, vault.AddLocalGroupMembers(chatId, [m2], 1020));
            Assert.Equal(3, vault.LoadGroupMembers(chatId).Count);

            vault.AppendLocalGroupTextMessage(chatId, m1, "Packing snacks!", null, 1030, isOwn: false);
            var snap = vault.BuildWorkspaceSnapshot(isOnline: true, hasMissingProof: false, summariesOnly: false, activeChatId: chatId);
            var conv = Assert.Single(snap.Conversations, c => c.Id == chatId);
            Assert.True(conv.IsGroup);
            Assert.Equal("Atlas Trip", conv.DisplayName);
            Assert.Equal(3, conv.MemberCount);
            var msg = Assert.Single(conv.Messages);
            Assert.Equal("Nadia", msg.Author);
            Assert.Equal(Convert.ToHexString(m1), msg.SenderAccountId);
            Assert.Equal(5, msg.SenderAvatarRevision);

            Assert.True(vault.RemoveLocalGroupMember(chatId, m2, 1040));
            Assert.Equal(2, vault.LoadGroupMembers(chatId).Count);
            Assert.True(vault.LeaveLocalGroup(chatId, 1050));
            Assert.Null(vault.LoadGroupMeta(chatId));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public void RemoteGroupMetaMonotonicGuardAndGroupMessagePayloadWork()
    {
        byte[] groupId = RandomNumberGenerator.GetBytes(32);
        byte[] alice = RandomNumberGenerator.GetBytes(32);
        byte[] bob = RandomNumberGenerator.GetBytes(32);
        byte[] outsider = RandomNumberGenerator.GetBytes(32);

        var metaEncoded = new GroupMetaPayload("Field Ops", 2, [alice, bob], [alice], 2000, groupId).Encode();
        var metaDecoded = GroupMetaPayload.Decode(metaEncoded);
        Assert.Equal(groupId, metaDecoded.GroupId);

        var msgEncoded = new GroupMessagePayload(groupId, "evt-1", "On my way", null, 2010).Encode();
        var msgDecoded = GroupMessagePayload.Decode(msgEncoded);
        Assert.Equal(groupId, msgDecoded.GroupId);
        Assert.Equal("evt-1", msgDecoded.EventId);
        Assert.Equal("On my way", msgDecoded.BodyText);

        byte[] tampered = msgEncoded.ToArray();
        tampered[0] ^= 0xFF;
        Assert.Throws<InvalidDataException>(() => GroupMessagePayload.Decode(tampered));

        var dir = Directory.CreateTempSubdirectory("yinwyr-group-sync-");
        string path = Path.Combine(dir.FullName, "vault.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(path, key);
            SeedOwnAccount(vault);
            SeedContact(vault, alice, "Alice", "alice");
            SeedContact(vault, bob, "Bob", "bob");
            string chatId = Convert.ToHexString(groupId);

            Assert.True(vault.UpsertRemoteGroupMeta(groupId, "Field Ops", 2, [alice, bob], [alice], alice, 2000));
            Assert.False(vault.UpsertRemoteGroupMeta(groupId, "Stale", 2, [alice], [alice], alice, 2001));
            Assert.False(vault.UpsertRemoteGroupMeta(groupId, "Older", 1, [alice], [alice], alice, 2002));
            Assert.True(vault.IsGroupMember(chatId, alice));
            Assert.True(vault.IsGroupMember(chatId, bob));
            Assert.False(vault.IsGroupMember(chatId, outsider));

            // Higher revision reconciles removed member cleanly.
            Assert.True(vault.UpsertRemoteGroupMeta(groupId, "Field Ops v2", 3, [alice], [alice], alice, 2005));
            Assert.Equal("Field Ops v2", vault.LoadGroupMeta(chatId)!.Title);
            Assert.False(vault.IsGroupMember(chatId, bob));

            // Duplicate event IDs from retransmits stay single-copy.
            vault.AppendLocalGroupTextMessage(chatId, alice, "On my way", null, 2010, isOwn: false, explicitEventId: "evt-1");
            vault.AppendLocalGroupTextMessage(chatId, alice, "On my way", null, 2010, isOwn: false, explicitEventId: "evt-1");
            var snap = vault.BuildWorkspaceSnapshot(isOnline: true, hasMissingProof: false, summariesOnly: false, activeChatId: chatId);
            Assert.Single(Assert.Single(snap.Conversations, c => c.Id == chatId).Messages);

            // Profile Nobody tombstone clears previously synced avatar.
            byte[] avatar = RandomNumberGenerator.GetBytes(64);
            Assert.True(vault.UpsertPeerProfile(alice, 1, "Alice", avatar, SHA256.HashData(avatar), ProfileVisibility.Everyone, 3000));
            Assert.NotNull(vault.ReadPeerAvatar(alice));
            Assert.True(vault.UpsertPeerProfile(alice, 2, null, null, null, ProfileVisibility.Nobody, 3010));
            Assert.Null(vault.ReadPeerAvatar(alice));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            dir.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HiddenPeerProfileClearsPreviouslySharedDetails(bool upgrade)
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-hidden-profile-");
        string path = Path.Combine(directory.FullName, "vault.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] peer = RandomNumberGenerator.GetBytes(32);
        byte[] avatar = RandomNumberGenerator.GetBytes(64);
        string peerId = Convert.ToHexString(peer);
        const string sharedName = "Samira Chen";
        const string handle = "samira";
        string group;
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                SeedOwnAccount(vault);
                SeedContact(vault, peer, handle, handle);
                var groupId = RandomNumberGenerator.GetBytes(32);
                vault.EnsureConversation(new StoredConversation("direct", peer, groupId, false, false, false, 100));
                Assert.True(vault.UpsertPeerProfile(peer, 1, sharedName, avatar, null, ProfileVisibility.Everyone, 100));
                Assert.True(vault.SetContactAlias(peer, "Private nickname"));
                group = vault.CreateLocalGroup("Trip", [peer], 101);
                vault.AppendLocalGroupTextMessage(group, peer, "Ready", null, 102, isOwn: false);
                Assert.Equal(sharedName, Assert.Single(vault.LoadGroupMembers(group), member => member.AccountId.SequenceEqual(peer)).DisplayName);
                if (upgrade)
                {
                    vault.RunWriteTransaction((conn, tx) =>
                    {
                        using var cmd = conn.CreateCommand();
                        cmd.Transaction = tx;
                        cmd.CommandText = """
                            UPDATE peer_profiles SET visibility = $hidden, revision = 2 WHERE account_id = $peer;
                            PRAGMA user_version = 8;
                            """;
                        cmd.Parameters.AddWithValue("$hidden", (int)ProfileVisibility.Nobody);
                        cmd.Parameters.AddWithValue("$peer", peer);
                        cmd.ExecuteNonQuery();
                    });
                }
                else
                {
                    Assert.True(vault.UpsertPeerProfile(peer, 2, null, null, null, ProfileVisibility.Nobody, 103));
                    AssertHiddenProfile(vault);
                }
            }

            using var reopened = EncryptedVault.OpenExisting(path, key);
            AssertHiddenProfile(reopened);

            void AssertHiddenProfile(EncryptedVault vault)
            {
                Assert.False(vault.UpsertPeerProfile(peer, 1, sharedName, avatar, null, ProfileVisibility.Everyone, 104));
                var profile = Assert.IsType<PeerProfileRecord>(vault.ReadPeerProfile(peer));
                Assert.Equal(ProfileVisibility.Nobody, profile.Visibility);
                Assert.Null(profile.DisplayName);
                Assert.Null(vault.ReadPeerAvatar(peer));
                Assert.Equal(handle, vault.FindContact(peer)!.DisplayName);
                var snapshot = vault.BuildWorkspaceSnapshot(isOnline: false, hasMissingProof: false);
                var friend = Assert.Single(snapshot.Friends, entry => entry.Id == peerId);
                Assert.Equal("Private nickname", friend.DisplayName);
                Assert.Equal(handle, friend.ProfileName);
                var direct = Assert.Single(snapshot.Conversations, chat => chat.Id == "direct");
                Assert.Equal("Private nickname", direct.DisplayName);
                var groupChat = Assert.Single(snapshot.Conversations, chat => chat.Id == group);
                Assert.Equal(handle, Assert.Single(groupChat.Messages).Author);
                Assert.Equal(handle, Assert.Single(vault.LoadGroupMembers(group), member => member.AccountId.SequenceEqual(peer)).DisplayName);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void PendingGroupSendsPersistRetryAndClear()
    {
        var dir = Directory.CreateTempSubdirectory("yinwyr-pending-group-");
        string path = Path.Combine(dir.FullName, "vault.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        byte[] peer = RandomNumberGenerator.GetBytes(32);
        byte[] payload = RandomNumberGenerator.GetBytes(64);
        string queueId;
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                queueId = vault.EnqueuePendingGroupSend("GRP1", peer, (int)ApplicationEventKind.GroupMessage, payload, 1000);
                Assert.Empty(vault.LoadDuePendingGroupSends(1010));
                var due = vault.LoadDuePendingGroupSends(1015);
                Assert.Single(due);
                Assert.Equal(queueId, due[0].QueueId);
                Assert.Equal(payload, due[0].Payload);

                vault.ReschedulePendingGroupSend(queueId, due[0].Attempts, 1015);
                Assert.Empty(vault.LoadDuePendingGroupSends(1030));
            }
            using (var reopened = EncryptedVault.OpenExisting(path, key))
            {
                var due = reopened.LoadDuePendingGroupSends(1060);
                Assert.Single(due);
                reopened.DeletePendingGroupSend(queueId);
                Assert.Empty(reopened.LoadDuePendingGroupSends(2000));
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            dir.Delete(recursive: true);
        }
    }

    private static void SeedOwnAccount(EncryptedVault vault)
    {
        byte[] aid = RandomNumberGenerator.GetBytes(32);
        byte[] dev = RandomNumberGenerator.GetBytes(16);
        byte[] z32 = new byte[32];
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT OR REPLACE INTO account_meta(
                    id, account_id, handle, display_name, own_device_id, is_approving_device,
                    service_p256_priv, service_p256_pub, mls_sig_priv, mls_sig_pub,
                    archive_writer_priv, archive_writer_pub, head_digest,
                    hw_recovery_gen, hw_sequence, hw_deletion_floor, hw_witness_ts,
                    is_retired, is_frozen
                ) VALUES (
                    1, $aid, 'owner', 'Owner', $dev, 1,
                    $z, $z, $z, $z,
                    $z, $z, $z,
                    1, 1, 0, 0,
                    0, 0
                );
                """;
            cmd.Parameters.AddWithValue("$aid", aid);
            cmd.Parameters.AddWithValue("$dev", dev);
            cmd.Parameters.AddWithValue("$z", z32);
            cmd.ExecuteNonQuery();
        });
    }

    private static void SeedContact(EncryptedVault vault, byte[] accountId, string displayName, string handle)
    {
        byte[] z32 = new byte[32];
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO contacts(
                    account_id, recovery_pub, handle, display_name, trust_state,
                    fingerprint, added_note, is_friend, is_new_person, updated_at
                ) VALUES (
                    $aid, $z, $handle, $name, $trust,
                    '0000', '', 1, 0, 100
                );
                """;
            cmd.Parameters.AddWithValue("$aid", accountId);
            cmd.Parameters.AddWithValue("$handle", handle);
            cmd.Parameters.AddWithValue("$name", displayName);
            cmd.Parameters.AddWithValue("$z", z32);
            cmd.Parameters.AddWithValue("$trust", (int)FriendTrustState.Verified);
            cmd.ExecuteNonQuery();
        });
    }

    [Fact]
    public void GroupMessageEditDeleteAndAuthorGuardWork()
    {
        byte[] gid = SHA256.HashData("group-edit-delete"u8);
        var edit = new GroupMessagePayload(gid, "mut-1", "Updated text", null, 1_700_000_010,
            GroupMessageAction.Edit, "orig-1", 1_700_000_010);
        var decodedEdit = GroupMessagePayload.Decode(edit.Encode());
        Assert.Equal(GroupMessageAction.Edit, decodedEdit.Action);
        Assert.Equal("orig-1", decodedEdit.TargetEventId);
        Assert.Equal(1_700_000_010, decodedEdit.EditRevision);
        Assert.Equal("Updated text", decodedEdit.BodyText);

        var del = new GroupMessagePayload(gid, "mut-2", "", null, 1_700_000_020,
            GroupMessageAction.Delete, "orig-1", 1_700_000_020);
        var decodedDel = GroupMessagePayload.Decode(del.Encode());
        Assert.Equal(GroupMessageAction.Delete, decodedDel.Action);
        Assert.Equal("orig-1", decodedDel.TargetEventId);

        var badEdit = new GroupMessagePayload(gid, "mut-3", "x", null, 1_700_000_030, GroupMessageAction.Edit, null, 1);
        Assert.Throws<InvalidDataException>(() => GroupMessagePayload.Decode(badEdit.Encode()));

        string path = Path.Combine(Path.GetTempPath(), $"yinwyr-grp-ctrl-{Guid.NewGuid():N}.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(path, key);
            SeedOwnAccount(vault);
            byte[] bobId = RandomNumberGenerator.GetBytes(32);
            byte[] otherId = RandomNumberGenerator.GetBytes(32);
            SeedContact(vault, bobId, "Bob", "bob");
            SeedContact(vault, otherId, "Eve", "eve");
            string chatId = vault.CreateLocalGroup("Trip", [bobId, otherId], 1_700_000_000);
            string origId = vault.AppendLocalGroupTextMessage(chatId, bobId, "Hello group", null, 1_700_000_001, isOwn: false, "bob-msg-1");

            // Non-author (otherId) MUST NOT edit or delete Bob's message.
            Assert.False(vault.ApplyRemoteGroupMessageControl(chatId, otherId, origId, GroupMessageAction.Edit, "Hijack", 1_700_000_050, "hijack-1", 1_700_000_050));
            Assert.False(vault.ApplyRemoteGroupMessageControl(chatId, otherId, origId, GroupMessageAction.Delete, "", 1_700_000_051, "hijack-2", 1_700_000_051));

            // Original author (bobId) CAN edit and then delete their own message.
            Assert.True(vault.ApplyRemoteGroupMessageControl(chatId, bobId, origId, GroupMessageAction.Edit, "Hello edited", 1_700_000_060, "edit-1", 1_700_000_060));
            Assert.True(vault.ApplyRemoteGroupMessageControl(chatId, bobId, origId, GroupMessageAction.Delete, "", 1_700_000_070, "del-1", 1_700_000_070));
            Assert.True(vault.IsGroupConversation(chatId));
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            try { if (File.Exists(path + "-wal")) File.Delete(path + "-wal"); } catch { }
            try { if (File.Exists(path + "-shm")) File.Delete(path + "-shm"); } catch { }
        }
    }

    [Fact]
    public void SoundPreferencesPersistAcrossReads()
    {
        string path = Path.Combine(Path.GetTempPath(), $"yinwyr-sounds-{Guid.NewGuid():N}.db");
        byte[] key = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(path, key);
            var initial = vault.ReadSoundPreferences();
            Assert.True(initial.CallRingtone);
            Assert.True(initial.CallCues);

            vault.SaveSoundPreferences(new SoundPreferences(CallRingtone: false, CallCues: true));
            var updated = vault.ReadSoundPreferences();
            Assert.False(updated.CallRingtone);
            Assert.True(updated.CallCues);

            vault.SaveSoundPreferences(new SoundPreferences(CallRingtone: false, CallCues: false));
            var bothOff = vault.ReadSoundPreferences();
            Assert.False(bothOff.CallRingtone);
            Assert.False(bothOff.CallCues);
        }
        finally
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
            try { if (File.Exists(path + "-wal")) File.Delete(path + "-wal"); } catch { }
            try { if (File.Exists(path + "-shm")) File.Delete(path + "-shm"); } catch { }
        }
    }
}
