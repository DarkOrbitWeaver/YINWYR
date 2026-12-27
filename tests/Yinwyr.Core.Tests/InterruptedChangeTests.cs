using Yinwyr.Core.Identity;
using Yinwyr.Core.Transport;
using Xunit;
using static Yinwyr.Core.Tests.ContactServiceFixture;

namespace Yinwyr.Core.Tests;

public sealed class InterruptedChangeTests
{
    private const string Password = "correct horse battery staple";

    [Fact]
    public async Task AClosedAccountIsRecognisedAfterARestart()
    {
        using var service = new ContactServiceFixture();
        await using var mira = await service.CreateAccountAsync("mira");
        // The service closed the account, then the connection and the witness went away before the app heard back.
        service.FailPath = "/v1/control";
        service.FailAfterStore = true;
        service.WitnessRefusesAfterControl = true;
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => mira.Lifecycle.RetireAccountAsync(new PlainKeyProtector()));
        Assert.False(mira.Vault.LoadAccountState()!.IsRetired);
        service.FailPath = null;
        service.WitnessRefusesAfterControl = false;

        await mira.Lifecycle.DisposeAsync();
        await using var restarted = service.Reopen(mira);
        var error = await Assert.ThrowsAsync<DeviceRemovedException>(() => restarted.RenewSessionAsync());
        Assert.Equal("This account was closed.", error.Message);
    }

    [Fact]
    public async Task AnInterruptedDeletionCanBeFinishedAfterARestart()
    {
        using var service = new ContactServiceFixture();
        await using var mira = await service.CreateAccountAsync("mira");
        service.FailPath = "/v1/control";
        service.FailAfterStore = true;
        service.WitnessRefusesAfterControl = true;
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => mira.Lifecycle.RetireAccountAsync(new PlainKeyProtector()));
        service.FailPath = null;
        service.WitnessRefusesAfterControl = false;

        await mira.Lifecycle.DisposeAsync();
        await using var restarted = service.Reopen(mira);
        Assert.True(await restarted.RetireAccountAsync(new PlainKeyProtector(), Password));
    }

    [Fact]
    public async Task ApprovingALinkCodeDeliversWhatTheNewDeviceNeeds()
    {
        using var service = new ContactServiceFixture();
        await using var pc = await service.CreateAccountAsync("mira");
        var folder = Directory.CreateTempSubdirectory("yinwyr-link-code-");
        try
        {
            await using var phone = service.Install(Path.Combine(folder.FullName, "vault.db"));
            var offer = await pc.Lifecycle.CreateDeviceLinkOfferAsync(useShortCode: false);
            byte[] request = await phone.BeginDeviceLinkAsync(pc.Id, "Phone");

            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            Assert.True(await pc.Lifecycle.ApproveAndDeliverDeviceLinkAsync(offer, request, new PlainKeyProtector(), limit.Token));

            var reply = LinkDropProtocol.DecryptReplyEnvelope(offer.PairingSecret, offer.BoxId, pc.Id,
                PairingCeremony.ComputeRequestCommitment(request), service.LinkReply!);
            Assert.True(await phone.CompleteDeviceLinkAsync(reply.ApprovalReturn));
            await phone.CompleteOwnerGroupAdmissionAsync(reply.OwnerGroupWelcome);
            Assert.Equal(2, ControlChainState.ReplayLog(pc.Vault.LoadControlLog()).ActiveDevices.Count);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task EarlyRenewalKeepsTheCurrentSessionUntilReplacementSucceeds()
    {
        using var service = new ContactServiceFixture { RenewalLifetimeSeconds = 20 };
        await using var account = await service.CreateAccountAsync("mira");
        await account.Lifecycle.DisposeAsync();
        await using var restarted = service.Reopen(account);
        Assert.True(await restarted.RenewSessionAsync());
        long expiry = restarted.SessionExpiresAtUnixSeconds;
        Assert.True(restarted.SessionApproachingExpiry);
        Assert.True(expiry > DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        service.Offline = true;
        await Assert.ThrowsAsync<HttpRequestException>(() => restarted.RenewSessionAsync());
        Assert.Equal(expiry, restarted.SessionExpiresAtUnixSeconds);
        service.Offline = false;
        service.RenewalLifetimeSeconds = 900;
        Assert.True(await restarted.RenewSessionAsync());
        Assert.True(restarted.SessionExpiresAtUnixSeconds > expiry);
        Assert.False(restarted.SessionApproachingExpiry);
    }
}
