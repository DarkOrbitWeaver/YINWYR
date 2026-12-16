using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Storage;

public sealed record StoredEnrollment(string ServiceOrigin, byte[] CredentialId, byte[] InboxWriteCapability,
    bool IsConfirmed, bool StaySignedIn);

public sealed record StoredEnrollmentCreation(string ChallengeId, PasskeyCreation Credential);
public sealed record PendingEnrollmentRetry(byte[] Genesis, StoredEnrollmentCreation Creation);

public sealed partial class EncryptedVault
{
    public void SavePendingEnrollment(StoredAccountState account, byte[] genesis, StoredEnrollment enrollment,
        StoredEnrollmentCreation? creation = null)
    {
        if (!Uri.TryCreate(enrollment.ServiceOrigin, UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 ||
            enrollment.ServiceOrigin != origin.GetLeftPart(UriPartial.Authority) ||
            enrollment.CredentialId.Length is < 1 or > 1023 || enrollment.InboxWriteCapability.Length != 32 ||
            enrollment.IsConfirmed || !enrollment.StaySignedIn)
            throw new InvalidDataException("Invalid pending enrollment.");

        if (creation is not null && (!Guid.TryParseExact(creation.ChallengeId, "D", out _) ||
            !creation.Credential.CredentialId.AsSpan().SequenceEqual(enrollment.CredentialId) ||
            creation.Credential.PublicKey.Length != 65 || creation.Credential.PublicKey[0] != 4 ||
            creation.Credential.AttestationObject.Length is < 1 or > 8192 ||
            creation.Credential.ClientData.Length is < 1 or > 4096))
            throw new InvalidDataException("Invalid pending credential creation proof.");

        var chain = ControlChainState.FromGenesis(genesis);
        var device = chain.ActiveDevices.Single();
        if (!account.AccountId.AsSpan().SequenceEqual(chain.AccountId) ||
            !account.ControlChainHeadDigest.AsSpan().SequenceEqual(chain.HeadDigest) ||
            !account.OwnDeviceId.AsSpan().SequenceEqual(device.DeviceId) ||
            !account.ServiceP256PublicKey.AsSpan().SequenceEqual(device.ServiceP256PublicKey) ||
            !account.MlsSigningPublicKey.AsSpan().SequenceEqual(device.MlsSigningMlDsa44PublicKey) ||
            !account.ArchiveWriterPublicKey.AsSpan().SequenceEqual(device.ArchiveWriterMlDsa44PublicKey) ||
            account.Handle != chain.Handle || !account.IsApprovingDevice || account.IsRetired || account.IsFrozenEquivocation ||
            account.HighWaterRecoveryGeneration != 1 || account.HighWaterSequence != 0 ||
            account.HighWaterDeletionFloor != 0 || account.HighWaterWitnessTimestamp != 0 ||
            account.WrappedAdminPrivateSeed is not { Length: > 0 })
            throw new InvalidDataException("Pending enrollment does not match the signed identity.");

        using var service = ECDsa.Create();
        service.ImportPkcs8PrivateKey(account.ServiceP256PrivateKey, out int read);
        if (read != account.ServiceP256PrivateKey.Length ||
            !service.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(device.ServiceP256PublicKey) ||
            !SignaturePrimitives.DerivePublicKey(SignatureAlgorithmKind.MlDsa44, account.MlsSigningPrivateSeed)
                .AsSpan().SequenceEqual(device.MlsSigningMlDsa44PublicKey) ||
            !SignaturePrimitives.DerivePublicKey(SignatureAlgorithmKind.MlDsa44, account.ArchiveWriterPrivateSeed)
                .AsSpan().SequenceEqual(device.ArchiveWriterMlDsa44PublicKey))
            throw new CryptographicException("Pending enrollment key mismatch.");

        // Save the identity and local resume information before any network registration can succeed.
        // Recovery seeds and bearer tokens are deliberately absent from this transaction.
        SaveInitialAccountCore(account, [genesis], chain, enrollment, creation);
    }

    internal void SavePendingRecovery(StoredAccountState account, IReadOnlyList<byte[]> predecessorLog,
        byte[] reset, FreshnessDecision predecessorProof, StoredEnrollment enrollment, StoredEnrollmentCreation creation)
    {
        var before=ControlChainState.ReplayLog(predecessorLog);
        if (!predecessorProof.MatchesVerifiedControlHead(before) || before.IsRetired)
            throw new CryptographicException("Recovery predecessor was not witnessed.");
        var candidate=ControlChainState.ReplayLog(predecessorLog);
        var payload=candidate.ApplySuccessor(reset);
        if(payload.Operation!=ControlRecordType.RecoveryReset ||
            !candidate.AccountId.AsSpan().SequenceEqual(account.AccountId) ||
            !candidate.HeadDigest.AsSpan().SequenceEqual(account.ControlChainHeadDigest) ||
            !candidate.ActiveDevices.Single().DeviceId.AsSpan().SequenceEqual(account.OwnDeviceId) ||
            account.HighWaterRecoveryGeneration!=candidate.RecoveryGeneration ||
            account.HighWaterSequence!=0 || account.HighWaterDeletionFloor!=candidate.DeletionFloor ||
            account.WrappedAdminPrivateSeed is not {Length:>0} || !account.IsApprovingDevice ||
            account.HighWaterWitnessTimestamp!=predecessorProof.WitnessTimestamp || enrollment.IsConfirmed ||
            !enrollment.StaySignedIn || !creation.Credential.CredentialId.AsSpan().SequenceEqual(enrollment.CredentialId))
            throw new InvalidDataException("Invalid pending recovery.");
        SaveInitialAccountCore(account,[..predecessorLog,reset],candidate,enrollment,creation);
    }

    internal PendingEnrollmentRetry? LoadPendingRecoveryRetry() => RunRead(conn =>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT l.cose_bytes,p.challenge_id,e.credential_id,p.credential_public_key,p.attestation,p.client_data
            FROM enrollment_creation p JOIN account_enrollment e ON p.id=e.id
            JOIN account_meta a ON a.id=e.id JOIN control_log l ON l.recovery_gen=a.hw_recovery_gen AND l.sequence=0
            WHERE p.id=1 AND e.is_confirmed=0 AND a.hw_recovery_gen>1 AND a.is_retired=0 AND a.is_frozen=0
              AND NOT EXISTS(SELECT 1 FROM linked_enrollment WHERE id=1);
            """;
        using var r=cmd.ExecuteReader();
        return !r.Read()?null:new PendingEnrollmentRetry((byte[])r[0],new StoredEnrollmentCreation(r.GetString(1),
            new PasskeyCreation((byte[])r[2],(byte[])r[3],(byte[])r[4],(byte[])r[5])));
    });

    public StoredEnrollment? LoadEnrollment()
    {
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT service_origin, credential_id, inbox_write_capability, is_confirmed, stay_signed_in FROM account_enrollment WHERE id=1;";
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? new StoredEnrollment(reader.GetString(0), (byte[])reader[1], (byte[])reader[2],
                reader.GetInt64(3) == 1, reader.GetInt64(4) == 1) : null;
        });
    }

    public PendingEnrollmentRetry? LoadPendingEnrollmentRetry()
    {
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT l.cose_bytes, p.challenge_id, e.credential_id, p.credential_public_key, p.attestation, p.client_data
                FROM enrollment_creation p JOIN account_enrollment e ON p.id=e.id
                JOIN account_meta a ON a.id=e.id
                JOIN control_log l ON l.recovery_gen=1 AND l.sequence=0 AND l.digest=a.head_digest
                WHERE p.id=1 AND e.is_confirmed=0 AND a.hw_recovery_gen=1 AND a.hw_sequence=0
                    AND a.is_retired=0 AND a.is_frozen=0
                    AND NOT EXISTS(SELECT 1 FROM linked_enrollment WHERE id=1);
                """;
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            return new PendingEnrollmentRetry((byte[])reader[0], new StoredEnrollmentCreation(reader.GetString(1),
                new PasskeyCreation((byte[])reader[2], (byte[])reader[3], (byte[])reader[4], (byte[])reader[5])));
        });
    }

    public bool ConfirmEnrollment(byte[] expectedAccountId, byte[] expectedGenesisDigest)
    {
        return RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE account_enrollment SET is_confirmed=1 WHERE id=1 AND EXISTS
                (SELECT 1 FROM account_meta WHERE id=1 AND account_id=$aid AND head_digest=$head AND is_retired=0 AND is_frozen=0);
                """;
            cmd.Parameters.AddWithValue("$aid", expectedAccountId);
            cmd.Parameters.AddWithValue("$head", expectedGenesisDigest);
            if (cmd.ExecuteNonQuery() != 1) return false;
            using var purge = conn.CreateCommand();
            purge.Transaction = tx;
            purge.CommandText = "DELETE FROM enrollment_creation WHERE id=1;";
            purge.ExecuteNonQuery();
            return true;
        });
    }

    public void SetStaySignedIn(bool value)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE account_enrollment SET stay_signed_in=$value WHERE id=1 AND is_confirmed=1;";
            cmd.Parameters.AddWithValue("$value", value ? 1 : 0);
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Account enrollment is not confirmed.");
        });
    }
}
