using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    public Task<byte[]> BeginDeviceLinkAsync(byte[] accountId, string deviceLabel, CancellationToken ct = default)
    {
        byte[] target = accountId.ToArray();
        return RunAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            if (target.Length != 32 || vault.HasAccount() || vault.HasPendingDeviceLink())
                throw new InvalidOperationException("A new installation and exact account ID are required.");
            if (witness is null) throw new InvalidOperationException("Independent directory witness unavailable.");
            string label = HandleRules.SanitizeDisplayText(deviceLabel, 64);
            if (label.Length == 0) throw new ArgumentException("A device label is required.", nameof(deviceLabel));
            byte[] servicePrivate = [], mls = [], archive = [], capability = [], init = [], leaf = [];
            try
            {
                byte[] id = RandomNumberGenerator.GetBytes(16);
                using var service = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                servicePrivate = service.ExportPkcs8PrivateKey();
                byte[] mlsPub, archivePub;
                (mls, mlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
                (archive, archivePub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
                capability = RandomNumberGenerator.GetBytes(32);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                using var package = MlsGroupSession.CreateKeyPackage(MlsCipherSuite.PqHybrid0x0020,
                    MlsCredential.Basic(id), mls, mlsPub, (ulong)now, (ulong)(now + 86400));
                init = package.InitPrivateKey.ToArray();
                leaf = package.EncryptionPrivateKey.ToArray();
                byte[] request = PairingCeremony.EncodeLinkRequest(new LinkRequestPayload(
                    RandomNumberGenerator.GetBytes(16), target, label, id, service.ExportSubjectPublicKeyInfo(), mlsPub, archivePub,
                    package.KeyPackage.EncodeMlsMessage(), RandomNumberGenerator.GetBytes(16),
                    now + PairingCeremony.LinkRequestValiditySeconds, SHA256.HashData(capability)));
                token.ThrowIfCancellationRequested();
                using var pending = new PendingDeviceLink(serviceOrigin, request, servicePrivate, mls, archive, capability, init, leaf, null);
                vault.SavePendingDeviceLink(pending);
                return Task.FromResult(request);
            }
            finally
            {
                foreach (byte[] secret in new[] { servicePrivate, mls, archive, capability, init, leaf })
                    CryptographicOperations.ZeroMemory(secret);
            }
        }, ct);
    }

    public Task<byte[]?> ReadPendingLinkRequestAsync(CancellationToken ct = default) => RunAsync(token =>
    {
        token.ThrowIfCancellationRequested();
        using var pending = vault.LoadPendingDeviceLink();
        return Task.FromResult(pending?.Request);
    }, ct);

    // The caller authenticates the return directly with the approving device.
    // A return fetched from the service is not an acceptable source of trust.
    public Task<bool> CompleteDeviceLinkAsync(byte[]? authenticatedApprovalReturn, CancellationToken ct = default)
    {
        byte[]? supplied = authenticatedApprovalReturn?.ToArray();
        return RunAsync(async token =>
        {
            using var pending = vault.LoadPendingDeviceLink() ?? throw new InvalidOperationException("No pending device request.");
            if (pending.ServiceOrigin != serviceOrigin) throw new CryptographicException("Link belongs to another service.");
            byte[] approval = supplied ?? pending.ApprovalReturn ?? throw new InvalidOperationException("Authenticated approval required.");
            if (pending.ApprovalReturn is not null && !pending.ApprovalReturn.AsSpan().SequenceEqual(approval))
                throw new CryptographicException("Approval return changed.");
            if (pending.Request.Length < 49 || pending.Request[0] != 2)
                throw new InvalidDataException("Invalid pending link request.");
            byte[] accountId = pending.Request.AsSpan(17, 32).ToArray();
            var first = await FetchLinkDirectoryAsync(pending.Request, approval, accountId, token).ConfigureAwait(false);
            vault.SaveVerifiedLinkReturn(pending.Request, approval);
            var request = PairingCeremony.DecodeLinkRequest(pending.Request, first.Admission.IssuedAtUnixSeconds);
            var latest = await FetchLinkDirectoryAsync(pending.Request, approval, accountId, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();

            using var device = ECDsa.Create();
            device.ImportPkcs8PrivateKey(pending.ServicePrivate, out int read);
            if (read != pending.ServicePrivate.Length) throw new CryptographicException("Invalid device key.");
            var challenge = await wire.BeginLinkEnrollmentAsync(accountId, request.DeviceId, latest.Digest, token).ConfigureAwait(false);
            var linked = await wire.CompleteLinkEnrollmentAsync(challenge, accountId, request.DeviceId, latest.Digest, device, token)
                .ConfigureAwait(false);
            var confirmedPending = pending with { ApprovalReturn = approval };
            vault.SavePendingLinkedAccount(confirmedPending, approval, latest.Log, latest.Proof,
                linked.PasswordSalt, linked.PasswordIterations, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            var stored = vault.LoadAccountState() ?? throw new InvalidDataException("Linked account missing.");
            var enrollment = vault.LoadEnrollment() ?? throw new InvalidDataException("Linked enrollment missing.");
            try { Activate(stored, enrollment, linked.Session, true, token); }
            finally { ClearAccountSecrets(stored); CryptographicOperations.ZeroMemory(enrollment.InboxWriteCapability); }
            // A linked device starts from the restrictive defaults, before any
            // presence or typing is shared. The privacy chooser runs only at
            // account creation and no category crosses the link, so each control
            // stays a local Settings choice on this device.
            vault.SetEnrollmentPrivacy(true);
            return true;
        }, ct);
    }

    private sealed record LinkDirectory(IReadOnlyList<byte[]> Log, ControlChainState Chain, ControlPayload Admission,
        byte[] Digest, FreshnessDecision Proof);

    public sealed record PendingIncomingDeviceLink(
        string DeviceLabel,
        string SafetyCode,
        byte[] Request,
        byte[] RequestCommitment,
        long ExpiresAtUnixSeconds);

    public sealed record ClaimedJoinDropInfo(
        byte[] AccountId,
        LinkDropInitPayload Init,
        long ExpiresAtUnixSeconds);

    public sealed record NewDeviceDropSession(
        LinkDropCredentials Credentials,
        string? QrText,
        long ExpiresAtUnixSeconds);

    public sealed record NewDeviceDropPollOutcome(
        NewDeviceDropPollState State,
        byte[]? AccountId,
        LinkDropReplyEnvelopePayload? Reply);

    // 5-minute encrypted link-drop helpers

    public Task<LinkDropCredentials> CreateDeviceLinkOfferAsync(bool useShortCode, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account unavailable.");
            try
            {
                if (!account.IsApprovingDevice || account.IsRetired)
                    throw new InvalidOperationException("Only the approving device can link another device.");
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var creds = LinkDropProtocol.CreateOfferCredentials(serviceOrigin, account.AccountId, now, useShortCode);
                try
                {
                    byte[] authHash = LinkDropProtocol.HashAuthToken(creds.BoxAuthToken);
                    var created = await wire.CreateLinkDropOfferAsync(creds.BoxId, authHash, token).ConfigureAwait(false);
                    return creds with { ExpiresAtUnixSeconds = created.ExpiresAtUnixSeconds };
                }
                catch
                {
                    creds.Zero();
                    throw;
                }
            }
            finally { ClearAccountSecrets(account); }
        }, ct);

    public Task<ClaimedJoinDropInfo> ClaimDeviceLinkJoinAsync(LinkDropCredentials creds, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            if (creds.Mode != LinkDropMode.Join)
                throw new ArgumentException("Expected a new-device join code.", nameof(creds));
            var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account unavailable.");
            try
            {
                if (!account.IsApprovingDevice || account.IsRetired)
                    throw new InvalidOperationException("Only the approving device can link another device.");
                var claimed = await wire.ClaimLinkDropJoinAsync(creds.BoxId, creds.BoxAuthToken, token).ConfigureAwait(false);
                if (!claimed.AccountId.AsSpan().SequenceEqual(account.AccountId))
                    throw new CryptographicException("Link code belongs to another account.");
                if (claimed.InitEnvelope is null)
                    throw new CryptographicException("Link drop init payload missing.");
                var init = LinkDropProtocol.DecryptInitEnvelope(creds.PairingSecret, creds.BoxId, claimed.InitEnvelope);
                return new ClaimedJoinDropInfo(account.AccountId.ToArray(), init, claimed.ExpiresAtUnixSeconds);
            }
            finally { ClearAccountSecrets(account); }
        }, ct);

    public Task<PendingIncomingDeviceLink?> PollIncomingDeviceLinkAsync(LinkDropCredentials creds, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            var status = await wire.PollLinkDropAsApproverAsync(creds.BoxId, creds.BoxAuthToken, token).ConfigureAwait(false);
            if (status.State == 0 || status.RequestEnvelope is null) return null;
            if (status.State == 2) return null;
            var account = vault.LoadAccountState() ?? throw new InvalidOperationException("Account unavailable.");
            try
            {
                var decrypted = LinkDropProtocol.DecryptRequestEnvelope(
                    creds.PairingSecret, creds.BoxId, account.AccountId, status.RequestEnvelope);
                long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var parsed = PairingCeremony.DecodeLinkRequest(decrypted.Request, now);
                if (!parsed.AccountId.AsSpan().SequenceEqual(account.AccountId))
                    throw new CryptographicException("Link request targets a different account.");
                string safetyCode = LinkDropProtocol.ComputeSafetyCode(creds.PairingSecret, creds.BoxId, decrypted.RequestCommitment);
                return new PendingIncomingDeviceLink(
                    parsed.DeviceLabel, safetyCode, decrypted.Request, decrypted.RequestCommitment, status.ExpiresAtUnixSeconds);
            }
            finally { ClearAccountSecrets(account); }
        }, ct);

    public Task<bool> ApproveAndDeliverDeviceLinkAsync(
        LinkDropCredentials creds, byte[] confirmedRequest, IVaultKeyProtector adminProtector, CancellationToken ct = default)
    {
        byte[] request = confirmedRequest.ToArray();
        return RunAsync<bool>(async token =>
        {
            var result = await ApproveDeviceRequestCoreAsync(request, adminProtector, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            byte[] welcome = await CreateOwnerGroupWelcomeCoreAsync(request, adminProtector, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            try
            {
                byte[] commitment = PairingCeremony.ComputeRequestCommitment(request);
                byte[] replyEnvelope = LinkDropProtocol.EncryptReplyEnvelope(
                    creds.PairingSecret, creds.BoxId, result.Directory.Chain.AccountId,
                    commitment, result.ApprovalReturn, welcome, result.AdmissionDigest);
                await wire.SubmitLinkDropReplyAsync(creds.BoxId, creds.BoxAuthToken, replyEnvelope, token).ConfigureAwait(false);
                return true;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(welcome);
                CryptographicOperations.ZeroMemory(request);
            }
        }, ct);
    }

    public Task CancelDeviceLinkDropAsync(LinkDropCredentials creds, CancellationToken ct = default)
    {
        byte[] boxId = creds.BoxId.ToArray();
        byte[] authToken = creds.BoxAuthToken.ToArray();
        return RunAsync<object?>(async token =>
        {
            await wire.CancelLinkDropAsync(boxId, authToken, includeSession: true, token).ConfigureAwait(false);
            return null;
        }, ct);
    }

    // New-device side helpers (called before this device has an AccountLifecycle or active session).
    public static async Task<NewDeviceDropSession> CreateNewDeviceJoinDropAsync(
        YinwyrWireClient wire, string serviceOrigin, string deviceLabel, bool useShortCode, CancellationToken ct = default)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var creds = LinkDropProtocol.CreateJoinCredentials(serviceOrigin, now, useShortCode);
        try
        {
            var init = new LinkDropInitPayload(
                HandleRules.SanitizeDisplayText(deviceLabel, 64),
                RandomNumberGenerator.GetBytes(16),
                now);
            byte[] initEnvelope = LinkDropProtocol.EncryptInitEnvelope(creds, init);
            var created = await wire.CreateLinkDropJoinAsync(creds.BoxId, LinkDropProtocol.HashAuthToken(creds.BoxAuthToken), initEnvelope, ct).ConfigureAwait(false);
            creds = creds with { ExpiresAtUnixSeconds = created.ExpiresAtUnixSeconds };
            LinkDropProtocol.TryEncodeQr(creds, out string qrText);
            return new NewDeviceDropSession(creds, string.IsNullOrEmpty(qrText) ? null : qrText, created.ExpiresAtUnixSeconds);
        }
        catch
        {
            creds.Zero();
            throw;
        }
    }

    public static async Task<(string SafetyCode, byte[] RequestCommitment)> SubmitLinkRequestToDropAsync(
        YinwyrWireClient wire, LinkDropCredentials creds, byte[] accountId, byte[] encodedLinkRequest, string deviceLabel, CancellationToken ct = default)
    {
        byte[] commitment = PairingCeremony.ComputeRequestCommitment(encodedLinkRequest);
        byte[] envelope = LinkDropProtocol.EncryptRequestEnvelope(creds.PairingSecret, creds.BoxId, accountId, encodedLinkRequest, deviceLabel);
        await wire.SubmitLinkDropRequestAsync(creds.BoxId, creds.BoxAuthToken, envelope, ct).ConfigureAwait(false);
        string safetyCode = LinkDropProtocol.ComputeSafetyCode(creds.PairingSecret, creds.BoxId, commitment);
        return (safetyCode, commitment);
    }

    public static async Task<NewDeviceDropPollOutcome> PollLinkDropAsNewDeviceAsync(
        YinwyrWireClient wire, LinkDropCredentials creds, byte[]? knownAccountId, byte[]? expectedCommitment,
        bool consumeReply, CancellationToken ct = default)
    {
        var poll = await wire.PollLinkDropAsNewDeviceAsync(creds.BoxId, creds.BoxAuthToken, consumeReply, ct).ConfigureAwait(false);
        byte[]? acctId = knownAccountId ?? poll.AccountId;
        if (poll.State == 0)
            return new NewDeviceDropPollOutcome(NewDeviceDropPollState.Waiting, acctId, null);
        if (poll.State == 1)
            return new NewDeviceDropPollOutcome(NewDeviceDropPollState.ClaimedReadyForRequest, acctId, null);
        if (poll.State == 2)
            return new NewDeviceDropPollOutcome(NewDeviceDropPollState.WaitingForApproval, acctId, null);
        if (poll.State == 3 && poll.ReplyEnvelope is not null && acctId is { Length: 32 } && expectedCommitment is { Length: 48 })
        {
            var reply = LinkDropProtocol.DecryptReplyEnvelope(
                creds.PairingSecret, creds.BoxId, acctId, expectedCommitment, poll.ReplyEnvelope);
            return new NewDeviceDropPollOutcome(NewDeviceDropPollState.ReplyReady, acctId, reply);
        }
        throw new CryptographicException("Link drop reply was incomplete.");
    }

    private async Task<LinkDirectory> FetchLinkDirectoryAsync(byte[] request, byte[] approval, byte[] accountId, CancellationToken ct)
    {
        var verifier = witness ?? throw new InvalidOperationException("Independent directory witness unavailable.");
        var log = await wire.LookupControlLogAsync(accountId, null, ct).ConfigureAwait(false);
        var verified = PairingCeremony.VerifyAdmission(request, approval, log);
        if (!verified.Chain.AccountId.AsSpan().SequenceEqual(accountId))
            throw new CryptographicException("Wrong directory account.");
        RequireConfirmedRecoveryGeneration(verified.Chain);
        byte[] nonce = RandomNumberGenerator.GetBytes(16);
        var commitment = await verifier.FetchFreshCommitmentAsync(accountId, verified.Chain.HeadDigest, nonce, ct).ConfigureAwait(false);
        var proof = FreshnessEvaluator.Evaluate(verified.Chain, commitment, nonce, verifier.WitnessPublicKey,
            DateTimeOffset.UtcNow.ToUnixTimeSeconds(), 0, 0);
        if (!proof.AllowsSensitiveOperations) throw new CryptographicException(proof.Reason);
        return new LinkDirectory(log, verified.Chain, verified.Admission, verified.AdmissionDigest, proof);
    }
}
