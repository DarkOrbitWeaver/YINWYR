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
            return InviteCodeCodec.Encode(code, RecoveryKeyCodec.ComputeRootFingerprint(own.Chain.RecoveryPublicKey));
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

    // Spends one use and returns the account ID with the fingerprint carried
    // by the code; the caller pins that fingerprint (never the account ID).
    // An invalid, expired or exhausted invite fails like an unknown account.
    public Task<(byte[] AccountId, byte[] RecoveryFingerprint)> ResolveInviteCodeAsync(string codeText, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            if (!InviteCodeCodec.TryDecode(codeText, out byte[] code, out byte[] fingerprint))
                throw new ArgumentException("Invalid invite code.", nameof(codeText));
            byte[]? accountId = await wire.ResolveInviteAsync(code, token).ConfigureAwait(false);
            if (accountId is null)
                throw new InvalidDataException("Invite is invalid, expired or out of uses.");
            return (accountId, fingerprint);
        }, ct);
}
