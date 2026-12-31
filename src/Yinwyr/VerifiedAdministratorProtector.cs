using Yinwyr.Core.Platform;

namespace Yinwyr;

// One instance belongs to one administrator action. Linking may use it twice
// to sign the admission and the welcome after the same confirmation.
internal sealed class VerifiedAdministratorProtector(
    IVaultKeyProtector deviceProtector, Func<CancellationToken, Task> verify) : IVaultKeyProtector
{
    private bool verified;

    public PlatformQualificationReport ProbeQualification() => deviceProtector.ProbeQualification();

    public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct) =>
        deviceProtector.WrapAsync(secretKey, purposeContext, ct);

    public async Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!verified)
        {
            await verify(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            verified = true;
        }

        return await deviceProtector.UnwrapAsync(wrappedBlob, purposeContext, ct).ConfigureAwait(false);
    }
}
