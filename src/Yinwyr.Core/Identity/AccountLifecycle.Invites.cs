using System.Security.Cryptography;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    // Creates an invite ID (1 to 7 days, bounded uses) and returns the
    // shareable text carrying this account's recovery fingerprint.
    public Task<string> CreateInviteCodeAsync(int days = 7, int maxUses = 1, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            var own = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            if (!own.OwnDeviceActive)
                throw new CryptographicException("Own device authority unavailable.");
            var (code, _) = await wire.CreateInviteAsync(days, maxUses, token).ConfigureAwait(false);
            return InviteCodeCodec.Encode(code, RecoveryKeyCodec.ComputeRootFingerprint(own.Chain.RootIdentityMaterial));
        }, ct);

    public Task<bool> RevokeInviteCodeAsync(string codeText, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            if (!InviteCodeCodec.TryDecode(codeText, out byte[] code, out _))
                throw new ArgumentException("Invalid invite code.", nameof(codeText));
            await wire.RevokeInviteAsync(code, token).ConfigureAwait(false);
            return true;
        }, ct);

    // Spends one use and returns the account ID, or null for an expired or used-up
    // invite. The caller pins the fingerprint carried by the code, never this ID.
    public Task<byte[]?> ResolveInviteCodeAsync(string codeText, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            if (!InviteCodeCodec.TryDecode(codeText, out byte[] code, out _))
                throw new ArgumentException("Invalid invite code.", nameof(codeText));
            return await wire.ResolveInviteAsync(code, token).ConfigureAwait(false);
        }, ct);
}
