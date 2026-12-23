using System.Security.Cryptography;
using Yinwyr.Core.Storage;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class ContactAliasTests
{
    [Fact]
    public void NicknameStaysLocalToTheContactAndDoesNotChangeIdentity()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-alias-");
        byte[] key = RandomNumberGenerator.GetBytes(32), peer = RandomNumberGenerator.GetBytes(32);
        byte[] root = RandomNumberGenerator.GetBytes(32);
        string path = Path.Combine(directory.FullName, "vault.db");
        var contact = new StoredContact(peer, root, "handle", "Profile", FriendTrustState.Verified, null, null, "fingerprint", null, 1);
        try
        {
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                Assert.False(vault.SetContactAlias(peer, "Unknown"));
                vault.UpsertContact(contact);
                vault.EnsureConversation(new StoredConversation("chat", peer, RandomNumberGenerator.GetBytes(32), false, false, false, 1));
                Assert.True(vault.SetContactAlias(peer, "  Friend 🌙  "));
                Assert.False(vault.SetContactAlias(peer, "bad\u202Ename"));
                Assert.False(vault.SetContactAlias(peer, new string('x', 65)));
            }
            using (var vault = EncryptedVault.OpenOrCreate(path, key))
            {
                var stored = vault.FindContact(peer)!;
                Assert.Equal("Profile", stored.DisplayName);
                Assert.Equal(root, stored.RecoveryPublicKey);
                var snapshot = vault.BuildWorkspaceSnapshot(false, true);
                Assert.Equal("Friend 🌙", snapshot.Friends.Single().DisplayName);
                Assert.Equal("Profile", snapshot.Friends.Single().ProfileName);
                Assert.Equal("Friend 🌙", snapshot.Conversations.Single().DisplayName);
                vault.UpsertContact(contact with { DisplayName = "Updated" });
                Assert.Equal("Friend 🌙", vault.BuildWorkspaceSnapshot(false, true).Friends.Single().LocalAlias);
                Assert.True(vault.SetContactAlias(peer, null));
                Assert.Equal("Updated", vault.BuildWorkspaceSnapshot(false, true).Friends.Single().DisplayName);
                Assert.True(vault.SetContactAlias(peer, "Private"));
                vault.UpsertContact(contact with { RecoveryPublicKey = RandomNumberGenerator.GetBytes(32) });
                Assert.Null(vault.BuildWorkspaceSnapshot(false, true).Friends.Single().LocalAlias);
            }
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }

    [Fact]
    public void RemovingAFriendKeepsTheContactAndChat()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-friend-");
        byte[] key = RandomNumberGenerator.GetBytes(32), peer = RandomNumberGenerator.GetBytes(32);
        var contact = new StoredContact(peer, RandomNumberGenerator.GetBytes(32), "handle", "Profile", FriendTrustState.Verified, null, null, "fingerprint", null, 1);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            vault.UpsertContact(contact);
            vault.EnsureConversation(new StoredConversation("chat", peer, RandomNumberGenerator.GetBytes(32), false, false, false, 1));
            Assert.Single(vault.BuildWorkspaceSnapshot(false, true).Friends);
            Assert.False(vault.SetContactFriend(RandomNumberGenerator.GetBytes(32), false, 2));
            Assert.True(vault.SetContactFriend(peer, false, 2));
            Assert.Empty(vault.BuildWorkspaceSnapshot(false, true).Friends);
            Assert.NotNull(vault.FindContact(peer));
            Assert.Single(vault.BuildWorkspaceSnapshot(false, true).Conversations);
            Assert.True(vault.SetContactFriend(peer, true, 3));
            Assert.Single(vault.BuildWorkspaceSnapshot(false, true).Friends);
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }

    [Fact]
    public void PendingContactLinkRoundTripsAndClears()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-link-");
        byte[] key = RandomNumberGenerator.GetBytes(32), peer = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            Assert.Null(vault.ReadPendingContactLink(peer));
            vault.SavePendingContactLink(peer, replyReady: false, "invite-code", now);
            Assert.Equal(new PendingContactLink(false, "invite-code"), vault.ReadPendingContactLink(peer));
            vault.SavePendingContactLink(peer, replyReady: true, "reply-code", now + 1);
            Assert.Equal(new PendingContactLink(true, "reply-code"), vault.ReadPendingContactLink(peer));
            Assert.True(vault.ClearPendingContactLink(peer));
            Assert.Null(vault.ReadPendingContactLink(peer));
            Assert.False(vault.ClearPendingContactLink(peer));
            // A link older than a week is dead and reads as absent.
            vault.SavePendingContactLink(peer, replyReady: false, "stale-code", now - 8 * 24 * 3600);
            Assert.Null(vault.ReadPendingContactLink(peer));
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }

    [Fact]
    public void RemovingAFriendDropsTheHalfFinishedConnection()
    {
        var directory = Directory.CreateTempSubdirectory("yinwyr-link-");
        byte[] key = RandomNumberGenerator.GetBytes(32), peer = RandomNumberGenerator.GetBytes(32), other = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            vault.UpsertContact(new StoredContact(peer, RandomNumberGenerator.GetBytes(32), "handle", "Profile", FriendTrustState.Verified, null, null, "fingerprint", null, 1));
            vault.UpsertContact(new StoredContact(other, RandomNumberGenerator.GetBytes(32), "other", "Other", FriendTrustState.Verified, null, null, "fingerprint", null, 1));
            vault.SavePendingContactLink(peer, replyReady: false, "invite-code", now);
            vault.SavePendingContactLink(other, replyReady: true, "reply-code", now);
            Assert.True(vault.SetContactFriend(peer, true, 2));
            Assert.NotNull(vault.ReadPendingContactLink(peer));
            Assert.True(vault.SetContactFriend(peer, false, 3));
            Assert.Null(vault.ReadPendingContactLink(peer));
            Assert.Equal(new PendingContactLink(true, "reply-code"), vault.ReadPendingContactLink(other));
        }
        finally { CryptographicOperations.ZeroMemory(key); directory.Delete(true); }
    }
}
