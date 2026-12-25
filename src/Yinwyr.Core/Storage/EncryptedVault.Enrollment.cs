using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Storage;

public sealed record StoredEnrollment(string ServiceOrigin, byte[] PasswordSalt, int PasswordIterations,
    byte[] InboxWriteCapability, bool IsConfirmed, bool StaySignedIn);

public sealed partial class EncryptedVault
{
    public void SavePendingEnrollment(StoredAccountState account, byte[] genesis, StoredEnrollment enrollment)
    {
        if (!Uri.TryCreate(enrollment.ServiceOrigin, UriKind.Absolute, out var origin) ||
            origin.Scheme != Uri.UriSchemeHttps || origin.UserInfo.Length != 0 ||
            enrollment.ServiceOrigin != origin.GetLeftPart(UriPartial.Authority) ||
            enrollment.PasswordSalt.Length != AccountPassword.SaltLength ||
            enrollment.PasswordIterations != AccountPassword.KdfIterations ||
            enrollment.InboxWriteCapability.Length != 32 ||
            enrollment.IsConfirmed || !enrollment.StaySignedIn)
            throw new InvalidDataException("Invalid pending enrollment.");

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

        // Save the identity and password KDF parameters before any network
        // registration can succeed. Neither the password nor a bearer token is stored.
        SaveInitialAccountCore(account, [genesis], chain, enrollment);
    }

    internal void SavePendingRecovery(StoredAccountState account, IReadOnlyList<byte[]> predecessorLog,
        byte[] reset, FreshnessDecision predecessorProof, StoredEnrollment enrollment)
    {
        var before = ControlChainState.ReplayLog(predecessorLog);
        if (!predecessorProof.MatchesVerifiedControlHead(before) || before.IsRetired)
            throw new CryptographicException("Recovery predecessor was not witnessed.");
        var candidate = ControlChainState.ReplayLog(predecessorLog);
        var payload = candidate.ApplySuccessor(reset);
        if (payload.Operation != ControlRecordType.RecoveryReset ||
            !candidate.AccountId.AsSpan().SequenceEqual(account.AccountId) ||
            !candidate.HeadDigest.AsSpan().SequenceEqual(account.ControlChainHeadDigest) ||
            !candidate.ActiveDevices.Single().DeviceId.AsSpan().SequenceEqual(account.OwnDeviceId) ||
            account.HighWaterRecoveryGeneration != candidate.RecoveryGeneration ||
            account.HighWaterSequence != 0 || account.HighWaterDeletionFloor != candidate.DeletionFloor ||
            account.WrappedAdminPrivateSeed is not { Length: > 0 } || !account.IsApprovingDevice ||
            account.HighWaterWitnessTimestamp != predecessorProof.WitnessTimestamp || enrollment.IsConfirmed ||
            !enrollment.StaySignedIn || enrollment.PasswordSalt.Length != AccountPassword.SaltLength ||
            enrollment.PasswordIterations != AccountPassword.KdfIterations)
            throw new InvalidDataException("Invalid pending recovery.");
        SaveInitialAccountCore(account, [.. predecessorLog, reset], candidate, enrollment);
    }

    public bool DiscardPendingEnrollment() => RunWriteTransaction((conn, tx) =>
    {
        using var check = conn.CreateCommand();
        check.Transaction = tx;
        check.CommandText = "SELECT EXISTS(SELECT 1 FROM account_enrollment WHERE id=1 AND is_confirmed=0);";
        if (Convert.ToInt64(check.ExecuteScalar()) != 1)
            return false;
        using var del = conn.CreateCommand();
        del.Transaction = tx;
        del.CommandText = """
            DELETE FROM account_enrollment WHERE id=1 AND is_confirmed=0;
            DELETE FROM devices;
            DELETE FROM control_log;
            DELETE FROM account_meta WHERE id=1;
            """;
        del.ExecuteNonQuery();
        return true;
    });

    public StoredEnrollment? LoadEnrollment()
    {
        return RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT service_origin, password_salt, password_iterations, inbox_write_capability, is_confirmed, stay_signed_in FROM account_enrollment WHERE id=1;";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return null;
            if (reader.IsDBNull(1) || reader.GetInt32(2) != AccountPassword.KdfIterations)
                throw new InvalidDataException("This local account predates password sign-in and must be enrolled again.");
            byte[] salt = (byte[])reader[1];
            if (salt.Length != AccountPassword.SaltLength)
                throw new InvalidDataException("Local password parameters are invalid.");
            return new StoredEnrollment(reader.GetString(0), salt, reader.GetInt32(2), (byte[])reader[3],
                reader.GetInt64(4) == 1, reader.GetInt64(5) == 1);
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
            return cmd.ExecuteNonQuery() == 1;
        });
    }

    public void UpdatePasswordParameters(byte[] passwordSalt, int passwordIterations)
    {
        if (passwordSalt.Length != AccountPassword.SaltLength || passwordIterations != AccountPassword.KdfIterations)
            throw new ArgumentException("Invalid password parameters.");
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "UPDATE account_enrollment SET password_salt=$salt, password_iterations=$iterations WHERE id=1 AND is_confirmed=1;";
            cmd.Parameters.AddWithValue("$salt", passwordSalt);
            cmd.Parameters.AddWithValue("$iterations", passwordIterations);
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Account enrollment is not confirmed.");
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