using System.Net;
using System.Security.Cryptography;
using Xunit;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Tests;

public sealed class UsernameSearchTests
{
    private const long Now = 1_700_000_000;

    [Fact]
    public async Task OnlyASignedLogForTheSearchedNameIsAMatch()
    {
        var (log, accountId, retired) = Account("mira");
        var found = await Search(log, "mira", new byte[32]);
        Assert.Equal(UsernameSearchStatus.Found, found.Status);
        Assert.Equal(accountId, found.AccountId);
        Assert.Equal("mira", found.Handle);
        Assert.Equal(32, found.Fingerprint!.Length);

        // A directory that answers with another account's log must not become a match.
        Assert.Equal(UsernameSearchStatus.InvalidResponse, (await Search(log, "noah", new byte[32])).Status);
        Assert.Equal(UsernameSearchStatus.OwnAccount, (await Search(log, "mira", accountId)).Status);
        Assert.Equal(UsernameSearchStatus.NotFound, (await Search([], "mira", new byte[32])).Status);
        Assert.Equal(UsernameSearchStatus.Closed, (await Search(retired, "mira", new byte[32])).Status);
        Assert.Equal(UsernameSearchStatus.InvalidResponse, (await Search([new byte[] { 0xd2, 0x84 }], "mira", new byte[32])).Status);
    }

    [Fact]
    public async Task EveryFailureKeepsItsOwnStatus()
    {
        async Task<UsernameSearchResult> Fail(Exception error) => await UsernameSearch.RunAsync(
            _ => Task.FromException<IReadOnlyList<byte[]>>(error), "mira", new byte[32], CancellationToken.None);

        var limited = await Fail(new ServiceBusyException("slow down", HttpStatusCode.TooManyRequests, 60));
        Assert.Equal((UsernameSearchStatus.RateLimited, 60L), (limited.Status, limited.RetryAfterSeconds!.Value));
        Assert.Equal(UsernameSearchStatus.Busy,
            (await Fail(new ServiceBusyException("busy", HttpStatusCode.ServiceUnavailable, 3600))).Status);
        Assert.Equal(UsernameSearchStatus.Offline, (await Fail(new HttpRequestException("no route"))).Status);
        Assert.Equal(UsernameSearchStatus.Offline, (await Fail(new TaskCanceledException("timeout"))).Status);
        Assert.Equal(UsernameSearchStatus.InsecureConnection,
            (await Fail(new HttpRequestException(HttpRequestError.SecureConnectionError))).Status);
        Assert.Equal(UsernameSearchStatus.ServiceError,
            (await Fail(new HttpRequestException("boom", null, HttpStatusCode.InternalServerError))).Status);
        Assert.Equal(UsernameSearchStatus.InvalidResponse,
            (await Fail(new InvalidDataException("Response exceeds 524288 byte limit."))).Status);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => UsernameSearch.RunAsync(
            token => Task.FromCanceled<IReadOnlyList<byte[]>>(token), "mira", new byte[32], cancelled.Token));
    }

    private static Task<UsernameSearchResult> Search(IReadOnlyList<byte[]> log, string handle, byte[] own) =>
        UsernameSearch.RunAsync(_ => Task.FromResult(log), handle, own, CancellationToken.None);

    private static (IReadOnlyList<byte[]> Log, byte[] AccountId, IReadOnlyList<byte[]> Retired) Account(string handle)
    {
        var (recovery, recoveryPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (admin, adminPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (_, mlsPublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        var (_, archivePublic) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        using var service = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        byte[] accountId = RandomNumberGenerator.GetBytes(32);
        var device = new DeviceIdentityRecord(RandomNumberGenerator.GetBytes(16), "Windows",
            service.ExportSubjectPublicKeyInfo(), mlsPublic, archivePublic, Now);
        byte[] genesis = ControlRecordCodec.SignGenesis(recovery, recoveryPublic, accountId, adminPublic, handle, device, Now);
        byte[] retire = ControlRecordCodec.SignAdminAction(admin, new ControlPayload(ControlRecordCodec.CurrentSchemaVersion,
            ControlRecordType.RetireAccount, accountId, 1, 1, ControlRecordCodec.DigestOfRecord(genesis),
            ControlRecordCodec.CurrentProtocolFloor, recoveryPublic, adminPublic, handle,
            null, null, null, null, null, null, null, Now + 1));
        return ([genesis], accountId, [genesis, retire]);
    }
}
