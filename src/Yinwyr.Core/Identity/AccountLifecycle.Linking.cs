using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    public Task<byte[]> BeginDeviceLinkAsync(byte[] accountId, string deviceLabel, CancellationToken ct=default)
    {
        byte[] target=accountId.ToArray();
        return RunAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            if (target.Length!=32 || vault.HasAccount() || vault.HasPendingDeviceLink())
                throw new InvalidOperationException("A new installation and exact account ID are required.");
            if (witness is null) throw new InvalidOperationException("Independent directory witness unavailable.");
            string label=HandleRules.SanitizeDisplayText(deviceLabel,64);
            if (label.Length==0) throw new ArgumentException("A device label is required.",nameof(deviceLabel));
            byte[] servicePrivate=[],mls=[],archive=[],capability=[],init=[],leaf=[];
            try
            {
                byte[] id=RandomNumberGenerator.GetBytes(16);
                using var service=ECDsa.Create(ECCurve.NamedCurves.nistP256);
                servicePrivate=service.ExportPkcs8PrivateKey();
                byte[] mlsPub,archivePub;
                (mls,mlsPub)=SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
                (archive,archivePub)=SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
                capability=RandomNumberGenerator.GetBytes(32);
                long now=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                using var package=MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                    MlsCredential.Basic(id),mls,mlsPub,(ulong)now,(ulong)(now+86400));
                init=package.InitPrivateKey.ToArray();
                leaf=package.EncryptionPrivateKey.ToArray();
                byte[] request=PairingCeremony.EncodeLinkRequest(new LinkRequestPayload(
                    RandomNumberGenerator.GetBytes(16),target,label,id,service.ExportSubjectPublicKeyInfo(),mlsPub,archivePub,
                    package.KeyPackage.EncodeMlsMessage(),RandomNumberGenerator.GetBytes(16),
                    now+PairingCeremony.LinkRequestValiditySeconds,SHA256.HashData(capability)));
                token.ThrowIfCancellationRequested();
                using var pending=new PendingDeviceLink(serviceOrigin,request,servicePrivate,mls,archive,capability,init,leaf,null);
                vault.SavePendingDeviceLink(pending);
                return Task.FromResult(request);
            }
            finally
            {
                foreach (byte[] secret in new[]{servicePrivate,mls,archive,capability,init,leaf})
                    CryptographicOperations.ZeroMemory(secret);
            }
        },ct);
    }

    public Task<byte[]?> ReadPendingLinkRequestAsync(CancellationToken ct=default)=>RunAsync(token=>
    {
        token.ThrowIfCancellationRequested();
        using var pending=vault.LoadPendingDeviceLink();
        return Task.FromResult(pending?.Request);
    },ct);

    // The caller authenticates the return directly with the approving device.
    // A return fetched from the service is not an acceptable source of trust.
    public Task<bool> CompleteDeviceLinkAsync(byte[]? authenticatedApprovalReturn, CancellationToken ct=default)
    {
        byte[]? supplied=authenticatedApprovalReturn?.ToArray();
        return RunAsync(async token=>
        {
            using var pending=vault.LoadPendingDeviceLink() ?? throw new InvalidOperationException("No pending device request.");
            if (pending.ServiceOrigin!=serviceOrigin) throw new CryptographicException("Link belongs to another service.");
            byte[] approval=supplied ?? pending.ApprovalReturn ?? throw new InvalidOperationException("Authenticated approval required.");
            if (pending.ApprovalReturn is not null && !pending.ApprovalReturn.AsSpan().SequenceEqual(approval))
                throw new CryptographicException("Approval return changed.");
            // The account ID in the stored request is a locator only. The return
            // and historical signatures establish the independently compared root.
            if (pending.Request.Length<49 || pending.Request[0]!=2)
                throw new InvalidDataException("Invalid pending link request.");
            byte[] accountId=pending.Request.AsSpan(17,32).ToArray();
            var first=await FetchLinkDirectoryAsync(pending.Request,approval,accountId,token).ConfigureAwait(false);
            vault.SaveVerifiedLinkReturn(pending.Request,approval);
            var request=PairingCeremony.DecodeLinkRequest(pending.Request,first.Admission.IssuedAtUnixSeconds);
            var creation=vault.LoadPendingLinkCreation();
            if (creation is null)
            {
                var initial=await wire.BeginLinkEnrollmentAsync(accountId,request.DeviceId,first.Digest,token).ConfigureAwait(false);
                var created=await passkeys.CreateAsync(rpId,accountId,first.Chain.Handle,initial.Nonce,token).ConfigureAwait(false);
                creation=new StoredEnrollmentCreation(initial.Id,created);
                // Persist native creation before another network call or cancellation.
                vault.SavePendingLinkCreation(pending.Request,creation);
            }
            var latest=await FetchLinkDirectoryAsync(pending.Request,approval,accountId,token).ConfigureAwait(false);
            var confirmedPending=pending with { ApprovalReturn=approval };
            vault.SavePendingLinkedAccount(confirmedPending,approval,latest.Log,latest.Proof,
                creation,DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var credential=creation.Credential;
            var challenge=await wire.BeginLinkEnrollmentAsync(accountId,request.DeviceId,latest.Digest,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            using var device=ECDsa.Create();
            device.ImportPkcs8PrivateKey(pending.ServicePrivate,out int read);
            if (read!=pending.ServicePrivate.Length) throw new CryptographicException("Invalid device key.");
            var binding=LinkEnrollmentBinding.Compute(accountId,request.DeviceId,latest.Digest);
            var assertion=await passkeys.AssertAsync(rpId,credential.CredentialId,
                LinkEnrollmentBinding.AssertionChallenge(challenge,binding,credential.CredentialId),token).ConfigureAwait(false);
            var fresh=await RefreshDirectoryCoreAsync(token).ConfigureAwait(false);
            if (!fresh.OwnDeviceActive) throw new CryptographicException("Device admission was revoked.");
            var session=await wire.CompleteLinkEnrollmentAsync(challenge,accountId,request.DeviceId,latest.Digest,credential,assertion,device,creation.ChallengeId,ct:token)
                .ConfigureAwait(false);
            var stored=vault.LoadAccountState() ?? throw new InvalidDataException("Linked account missing.");
            var enrollment=vault.LoadEnrollment() ?? throw new InvalidDataException("Linked credential missing.");
            try { Activate(stored,enrollment,session,true,token); }
            finally { ClearAccountSecrets(stored); CryptographicOperations.ZeroMemory(enrollment.InboxWriteCapability); }
            return true;
        },ct);
    }

    private sealed record LinkDirectory(IReadOnlyList<byte[]> Log,ControlChainState Chain,ControlPayload Admission,
        byte[] Digest,FreshnessDecision Proof);

    private async Task<LinkDirectory> FetchLinkDirectoryAsync(byte[] request,byte[] approval,byte[] accountId,CancellationToken ct)
    {
        var verifier=witness ?? throw new InvalidOperationException("Independent directory witness unavailable.");
        var log=await wire.LookupControlLogAsync(accountId,null,ct).ConfigureAwait(false);
        var verified=PairingCeremony.VerifyAdmission(request,approval,log);
        if (!verified.Chain.AccountId.AsSpan().SequenceEqual(accountId))
            throw new CryptographicException("Wrong directory account.");
        byte[] nonce=RandomNumberGenerator.GetBytes(16);
        var commitment=await verifier.FetchFreshCommitmentAsync(accountId,verified.Chain.HeadDigest,nonce,ct).ConfigureAwait(false);
        var proof=FreshnessEvaluator.Evaluate(verified.Chain,commitment,nonce,verifier.WitnessPublicKey,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(),0,0);
        if (!proof.AllowsSensitiveOperations) throw new CryptographicException(proof.Reason);
        return new LinkDirectory(log,verified.Chain,verified.Admission,verified.AdmissionDigest,proof);
    }
}
