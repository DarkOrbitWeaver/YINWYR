using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    // A second transfer after service enrollment. Directory approval does not
    // give a new device an MLS epoch or an archive wrapping key.
    public Task<byte[]> CreateOwnerGroupWelcomeAsync(byte[] confirmedLinkRequest,
        IVaultKeyProtector administrator, CancellationToken ct = default)
    {
        byte[] request = confirmedLinkRequest.ToArray();
        return RunAsync(async token =>
        {
            RequireServiceSession();
            var pending = vault.LoadPendingApproval(PairingCeremony.ComputeRequestCommitment(request))
                ?? throw new InvalidOperationException("No locally approved link request.");
            var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account unavailable.");
            byte[] seed = [];
            try
            {
                if (!account.IsApprovingDevice || account.WrappedAdminPrivateSeed is not { Length: > 0 } ||
                    !administrator.ProbeQualification().CanProtectPrivateKeys)
                    throw new CryptographicException("Approving device authority unavailable.");
                seed = await administrator.UnwrapAsync(account.WrappedAdminPrivateSeed,
                    [.. "yinwyr-admin-v1"u8, .. account.AccountId, .. account.OwnDeviceId], token).ConfigureAwait(false);
                var view = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
                var chain = view.Chain;
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if (!view.OwnDeviceActive || !view.Freshness.IsCurrentFor(chain,now) || chain.ActiveDevices.Count is <2 or >3 ||
                    !SignaturePrimitives.DerivePublicKey(SignatureAlgorithmKind.MlDsa44,seed).AsSpan().SequenceEqual(chain.AdminPublicKey))
                    throw new CryptographicException("Owner-group admission requires current witnessed device authority.");
                var verified = PairingCeremony.VerifyAdmission(request,pending.ApprovalReturn,vault.LoadControlLog());
                if (!verified.Chain.HeadDigest.AsSpan().SequenceEqual(chain.HeadDigest))
                    throw new CryptographicException("Link approval is not current.");
                var link = PairingCeremony.DecodeLinkRequest(request,verified.Admission.IssuedAtUnixSeconds);
                if (link.DeviceId.AsSpan().SequenceEqual(account.OwnDeviceId))
                    throw new CryptographicException("Cannot admit this installation again.");
                var package = MlsKeyPackage.DecodeMlsMessage(link.OneUseKeyPackageMlsMessage);
                var suite = MlsCipherSuite.PqHybrid0x0020;
                byte[] reference = package.Reference(suite);
                byte[] group = OwnerGroupAdmission.GroupId(chain);
                var existing = vault.LoadOwnerWelcome(group);
                if (existing is not null && existing.Admission.AsSpan().SequenceEqual(verified.AdmissionDigest))
                {
                    using var persisted=vault.LoadMlsGroupSession(group);
                    if(persisted is null ||
                        !OwnerGroupAdmission.Verify(existing.Record,chain,verified.AdmissionDigest,link.DeviceId,reference).Matches(persisted) ||
                        !OwnerGroupAdmission.MatchesRoster(persisted,chain,account.OwnDeviceId))
                        throw new CryptographicException("Owner-group bootstrap is no longer current.");
                    return existing.Record;
                }

                using(var parent=vault.LoadMlsGroupSession(group))
                {
                    if(parent is not null)
                        return await AddOwnerDeviceAsync(group,view,account,link.DeviceId,verified.AdmissionDigest,
                            package,reference,seed,token).ConfigureAwait(false);
                    if(existing is not null || chain.ActiveDevices.Count!=2)
                        throw new InvalidOperationException("Existing owner-group state is unavailable; cannot recreate it.");
                }
                if (!package.Verify(suite,checked((ulong)now)))
                    throw new CryptographicException("Owner-group package expired.");
                using var initial = MlsGroupSession.CreateNewGroup(suite,group,MlsCredential.Basic(account.OwnDeviceId),
                    account.MlsSigningPrivateSeed,account.MlsSigningPublicKey);
                using var commit = initial.CreateCommit([new Proposal(ProposalType.Add,AddKeyPackage:package)],forcePath:true,
                    nowUnixSeconds:checked((ulong)now),rosterValidator:(leaf,_)=>chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity));
                byte[] record = OwnerGroupAdmission.Sign(chain,verified.AdmissionDigest,link.DeviceId,reference,
                    commit.WelcomeBytes??throw new CryptographicException("Owner-group Welcome missing."),seed,commit.NextSession);
                token.ThrowIfCancellationRequested();
                vault.CommitOwnerBootstrap(chain,view.Freshness,account.OwnDeviceId,verified.AdmissionDigest,link.DeviceId,
                    reference,record,commit.NextSession,true,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                return record;
            }
            finally { CryptographicOperations.ZeroMemory(seed); ClearAccountSecrets(account); }
        },ct);
    }

    private async Task<byte[]> AddOwnerDeviceAsync(byte[] group,WitnessedDirectory view,StoredAccountState account,
        byte[] target,byte[] admission,MlsKeyPackage package,byte[] reference,byte[] seed,CancellationToken ct)
    {
        var chain=view.Chain;
        await vault.MessagingGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var parent=vault.LoadMlsGroupSession(group)??throw new InvalidOperationException("Owner group unavailable.");
            var existing=vault.LoadOrderedWelcome(group,admission);
            if(existing is {Committed:true})
            {
                if(!OwnerGroupAdmission.Verify(existing.Record,chain,admission,target,reference).Matches(parent) ||
                    !OwnerGroupAdmission.MatchesRoster(parent,chain,account.OwnDeviceId))
                    throw new CryptographicException("Committed Welcome is no longer current.");
                return existing.Record;
            }
            using var pending=vault.LoadPendingGroupAdvance(group);
            if(existing is not null)
            {
                if(pending is null)throw new InvalidDataException("Pending admission has no staged Commit.");
                OwnerGroupAdmission.Verify(existing.Record,chain,admission,target,reference);
            }
            else
            {
                if(pending is not null || parent.HasPendingProposals)
                    throw new InvalidOperationException("Reconcile the pending group transition before admitting another device.");
                long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                if(!view.Freshness.IsCurrentFor(chain,now) ||
                    !package.Verify(MlsCipherSuite.PqHybrid0x0020,checked((ulong)now)) ||
                    !package.LeafNode.Credential.Identity.AsSpan().SequenceEqual(target) ||
                    !chain.IsAuthorizedMlsLeaf(package.LeafNode.SignatureKey,target))
                    throw new CryptographicException("Invalid fresh owner package.");
                var expected=chain.ActiveDevices.Select(d=>Convert.ToHexString(d.DeviceId)).ToHashSet(StringComparer.Ordinal);
                expected.Remove(Convert.ToHexString(target));
                var current=new HashSet<string>(StringComparer.Ordinal);
                for(int i=0;i<parent.Tree.LeafCount;i++)
                    if(parent.Tree.GetLeaf(i) is { } leaf &&
                        (!chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity) ||
                         !current.Add(Convert.ToHexString(leaf.Credential.Identity))))
                        throw new CryptographicException("Remove revoked or duplicate leaves before admission.");
                if(!current.SetEquals(expected) ||
                    parent.Tree.GetLeaf(checked((int)parent.OwnLeafIndex)) is not { } ownLeaf ||
                    !ownLeaf.Credential.Identity.AsSpan().SequenceEqual(account.OwnDeviceId))
                    throw new CryptographicException("Owner group does not match the existing active devices.");
                using var commit=parent.CreateCommit([new Proposal(ProposalType.Add,AddKeyPackage:package)],
                    forcePath:true,nowUnixSeconds:checked((ulong)now),
                    rosterValidator:(leaf,_)=>chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity));
                if(!OwnerGroupAdmission.MatchesRoster(commit.NextSession,chain,account.OwnDeviceId))
                    throw new CryptographicException("Tentative owner roster mismatch.");
                byte[] record=OwnerGroupAdmission.Sign(chain,admission,target,reference,
                    commit.WelcomeBytes??throw new CryptographicException("Owner-group Welcome missing."),seed,commit.NextSession);
                ct.ThrowIfCancellationRequested();
                vault.StageGroupAdvance(parent,commit.NextSession,chain,null,OrderedCommit.Create(commit.CommitPrivateMessageBytes),
                    new OrderedGroupWelcome(admission,reference,record));
            }
        }
        finally{vault.MessagingGate.Release();}

        // A Welcome is not released merely because a candidate was staged.
        // The exact winning Commit and Welcome become durable together.
        await AdvanceOrderedGroupAsync(group,view,null,true,ct).ConfigureAwait(false);
        var confirmed=vault.LoadOrderedWelcome(group,admission);
        using var joined=vault.LoadMlsGroupSession(group);
        if(confirmed is not {Committed:true} || joined is null ||
            !view.Freshness.IsCurrentFor(chain,DateTimeOffset.UtcNow.ToUnixTimeSeconds()) ||
            !OwnerGroupAdmission.Verify(confirmed.Record,chain,admission,target,reference).Matches(joined) ||
            !OwnerGroupAdmission.MatchesRoster(joined,chain,account.OwnDeviceId))
            throw new CryptographicException("Owner addition did not win the ordered transition.");
        return confirmed.Record;
    }

    public Task<bool> CompleteOwnerGroupAdmissionAsync(byte[] signedWelcome, CancellationToken ct = default)
    {
        byte[] record = signedWelcome.ToArray();
        return RunAsync(async token =>
        {
            RequireServiceSession();
            var view = await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            var chain = view.Chain;
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (!view.OwnDeviceActive || !view.Freshness.IsCurrentFor(chain,now) || chain.ActiveDevices.Count is <2 or >3)
                throw new CryptographicException("Current witnessed device authority required.");
            var account = vault.LoadAccountState()??throw new InvalidOperationException("Account unavailable.");
            try
            {
                if (account.IsApprovingDevice) throw new InvalidOperationException("Approving device cannot import its own Welcome.");
                byte[] group = OwnerGroupAdmission.GroupId(chain);
                var existing = vault.LoadOwnerWelcome(group);
                if (existing is not null)
                {
                    using var stored = vault.LoadMlsGroupSession(group);
                    if (!existing.Record.AsSpan().SequenceEqual(record) || stored is null ||
                        !OwnerGroupAdmission.Verify(record,chain,existing.Admission,account.OwnDeviceId,null).Matches(stored) ||
                        !OwnerGroupAdmission.MatchesRoster(stored,chain,account.OwnDeviceId))
                        throw new CryptographicException("Owner-group admission already completed or changed.");
                    return true;
                }
                using var pending = vault.LoadLinkedOwnerPackage()??throw new InvalidOperationException("No confirmed linked package.");
                var suite = MlsCipherSuite.PqHybrid0x0020;
                var kp = MlsKeyPackage.DecodeMlsMessage(pending.Package);
                byte[] reference = kp.Reference(suite);
                var welcome = OwnerGroupAdmission.Verify(record,chain,pending.Admission,account.OwnDeviceId,reference);
                using var bundle = new MlsKeyPackageBundle(kp,reference,pending.InitPrivate.ToArray(),pending.LeafPrivate.ToArray(),
                    account.MlsSigningPrivateSeed.ToArray());
                using var joined = MlsGroupSession.JoinFromWelcome(welcome.Welcome,bundle,nowUnixSeconds:checked((ulong)now),
                    rosterValidator:(leaf,_)=>chain.IsAuthorizedMlsLeaf(leaf.SignatureKey,leaf.Credential.Identity));
                token.ThrowIfCancellationRequested();
                vault.CommitOwnerBootstrap(chain,view.Freshness,account.OwnDeviceId,pending.Admission,account.OwnDeviceId,
                    reference,record,joined,false,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                return true;
            }
            finally { ClearAccountSecrets(account); }
        },ct);
    }
}
