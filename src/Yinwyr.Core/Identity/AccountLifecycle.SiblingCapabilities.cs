using System.Security.Cryptography;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    public Task<byte[]> IssueSiblingGrantAsync(byte[] sourceDeviceId,bool rotate=false,CancellationToken ct=default)
    {
        byte[] source=sourceDeviceId.ToArray();
        return RunAsync(async token=>
        {
            RequireServiceSession();
            var view=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            return await IssueSiblingGrantCoreAsync(view,source,rotate,token).ConfigureAwait(false);
        },ct);
    }

    private async Task<byte[]> IssueSiblingGrantCoreAsync(WitnessedDirectory view,byte[] source,bool rotate,CancellationToken token)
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
            using var next=prior is null || (rotate&&prior.Confirmed)?
                new IssuedMailboxCapability(prior?.Id??RandomNumberGenerator.GetBytes(16),
                    prior is null?1:checked(prior.Generation+1),RandomNumberGenerator.GetBytes(32),true,false,chain.RecoveryGeneration):null;
            var chosen=next??prior??throw new InvalidOperationException("Sibling capability unavailable.");
            if(next is not null)vault.StageSiblingCapability(chain,account.OwnDeviceId,source,prior,next);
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

    public Task<bool> AcceptSiblingGrantAsync(byte[] signedGrant,CancellationToken ct=default)
    {
        byte[] record=signedGrant.ToArray();
        return RunAsync(async token=>
        {
            try
            {
                RequireServiceSession();
                var view=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
                if(!view.OwnDeviceActive)throw new CryptographicException("Own device authority unavailable.");
                var checkpoint=vault.ReadDirectoryCheckpoint();
                token.ThrowIfCancellationRequested();
                vault.ApplySiblingGrant(view.Chain,view.Freshness,checkpoint.DeviceId,record,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                return true;
            }
            finally{CryptographicOperations.ZeroMemory(record);}
        },ct);
    }
}
