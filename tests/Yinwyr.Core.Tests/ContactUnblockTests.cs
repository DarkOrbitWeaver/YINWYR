using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class ContactUnblockTests
{
    private sealed class OfflineHandler : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized));
        }
    }

    [Fact]
    public async Task UnblockWithoutALiveSessionLeavesTheContactBlocked()
    {
        string directory = Directory.CreateTempSubdirectory("yinwyr-unblock-").FullName;
        byte[] key = RandomNumberGenerator.GetBytes(32), peer = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory, "vault.db"), key);
            vault.UpsertContact(new StoredContact(peer, RandomNumberGenerator.GetBytes(32), "mira", "Mira",
                FriendTrustState.Blocked, null, null, "FP-MIRA", null, 1));
            var handler = new OfflineHandler();
            using var wire = new YinwyrWireClient(new Uri("https://api.yinwyr.example"), handler);
            await using var lifecycle = new AccountLifecycle(vault, wire, "https://api.yinwyr.example");
            await Assert.ThrowsAsync<SessionExpiredException>(() => lifecycle.UnblockContactAsync(peer));
            Assert.Equal(FriendTrustState.Blocked, vault.FindContact(peer)!.Trust);
            Assert.Equal(0, handler.Requests);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void ReauthorizationReplacesARevokedCapabilityWithTheNextActiveGeneration()
    {
        string directory = Directory.CreateTempSubdirectory("yinwyr-reauthorize-").FullName;
        byte[] key = RandomNumberGenerator.GetBytes(32), peer = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var vault = EncryptedVault.OpenOrCreate(Path.Combine(directory, "vault.db"), key);
            vault.UpsertContact(new StoredContact(peer, RandomNumberGenerator.GetBytes(32), "mira", "Mira",
                FriendTrustState.Blocked, null, null, "FP-MIRA", null, 1));
            byte[] id = RandomNumberGenerator.GetBytes(16);
            using var first = new IssuedMailboxCapability(id, 1, RandomNumberGenerator.GetBytes(32), true, false);
            vault.StageIssuedCapability(peer, null, first);
            vault.ConfirmIssuedCapability(peer, first);
            using var revoked = new IssuedMailboxCapability(id, 2, first.Secret.ToArray(), false, false);
            vault.StageIssuedCapability(peer, first with { Confirmed = true }, revoked);
            vault.ConfirmIssuedCapability(peer, revoked);
            using (var blocked = vault.LoadIssuedCapability(peer)!)
            {
                Assert.False(blocked.Active);
                Assert.Equal(2UL, blocked.Generation);
            }
            using var renewed = new IssuedMailboxCapability(id, 3, RandomNumberGenerator.GetBytes(32), true, false);
            vault.StageIssuedCapability(peer, revoked with { Confirmed = true }, renewed);
            vault.ConfirmIssuedCapability(peer, renewed);
            using var loaded = vault.LoadIssuedCapability(peer)!;
            Assert.Equal(3UL, loaded.Generation);
            Assert.True(loaded.Active);
            Assert.True(loaded.Confirmed);
            Assert.False(loaded.Secret.AsSpan().SequenceEqual(first.Secret));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Directory.Delete(directory, recursive: true);
        }
    }
}
