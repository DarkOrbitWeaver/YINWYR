using System.Security.Cryptography;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    private async Task<byte[]> IssueSiblingGrantCoreAsync(WitnessedDirectory view,byte[] source,CancellationToken token)
    {
        var chain=view.Chain;
        var account=vault.LoadAccountState()??throw new InvalidOperationException("Account unavailable.");
        try
        {
            if(!view.OwnDeviceActive || !view.Freshness.IsCurrentFor(chain,DateTimeOffset.UtcNow.ToUnixTimeSeconds()) ||
                !chain.IsAuthorizedMlsLeaf(account.MlsSigningPublicKey,account.OwnDeviceId) ||
                source.AsSpan().SequenceEqual(account.OwnDeviceId)||!chain.ActiveDevices.Any(d=>d.DeviceId.AsSpan().SequenceEqual(source)))
                throw new CryptographicException("Active sibling device required.");
            using var prior=vault.LoadIssuedSiblingCapability(source,chain.RecoveryGeneration);
            using var next=prior is null?new IssuedMailboxCapability(RandomNumberGenerator.GetBytes(16),1,
                RandomNumberGenerator.GetBytes(32),true,false,chain.RecoveryGeneration):null;
            var chosen=prior??next!;
            if(next is not null)vault.StageSiblingCapability(chain,account.OwnDeviceId,source,next);
            if(!chosen.Confirmed)
            {
                await wire.UpdateMailboxCapabilityAsync(chosen.Id,chosen.Generation,SHA256.HashData(chosen.Secret),true,token,source).ConfigureAwait(false);
                vault.ConfirmSiblingCapability(chain,account.OwnDeviceId,source,chosen);
            }
            if(!view.Freshness.IsCurrentFor(chain,DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                throw new CryptographicException("Sibling authority expired.");
            using var grant=new SiblingMailboxGrant(account.OwnDeviceId,source,chosen.Id,chosen.Generation,chosen.Secret.ToArray());
            return grant.Sign(chain,account.MlsSigningPrivateSeed);
        }
        finally{ClearAccountSecrets(account);}
    }
}
