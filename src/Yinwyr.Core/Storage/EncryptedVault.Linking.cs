using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Mls;
using Yinwyr.Core.Transport;

namespace Yinwyr.Core.Storage;

internal sealed record PendingApproval(byte[] SignedRecord, byte[] ApprovalReturn);

internal sealed record PendingDeviceLink(string ServiceOrigin, byte[] Request, byte[] ServicePrivate,
    byte[] MlsPrivate, byte[] ArchivePrivate, byte[] Capability, byte[] PackageInitPrivate,
    byte[] PackageLeafPrivate, byte[]? ApprovalReturn) : IDisposable
{
    public void Dispose()
    {
        foreach (byte[] secret in new[] { ServicePrivate, MlsPrivate, ArchivePrivate, Capability, PackageInitPrivate, PackageLeafPrivate })
            CryptographicOperations.ZeroMemory(secret);
    }
}

internal sealed record PendingLinkedCredential(byte[] AdmissionDigest, StoredEnrollmentCreation Creation);

public sealed partial class EncryptedVault
{
    internal void SavePendingApproval(byte[] requestHash, byte[] signedRecord, byte[] approvalReturn)
    {
        if (requestHash.Length != 48 || signedRecord.Length is < 1 or > MaxControlRecordBytes ||
            approvalReturn.Length is < 1 or > 4096)
            throw new InvalidDataException("Invalid pending approval.");
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO pending_approvals(request_hash,signed_record,approval_return)
                SELECT $hash,$record,$approval WHERE (SELECT COUNT(*) FROM pending_approvals)<128;
                """;
            cmd.Parameters.AddWithValue("$hash", requestHash);
            cmd.Parameters.AddWithValue("$record", signedRecord);
            cmd.Parameters.AddWithValue("$approval", approvalReturn);
            if (cmd.ExecuteNonQuery() != 1)
                throw new InvalidOperationException("Pending approval storage is full.");
        });
    }

    internal PendingApproval? LoadPendingApproval(byte[] requestHash) => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT signed_record,approval_return FROM pending_approvals WHERE request_hash=$hash;";
        cmd.Parameters.AddWithValue("$hash", requestHash);
        using var r = cmd.ExecuteReader();
        return r.Read() ? new PendingApproval((byte[])r[0], (byte[])r[1]) : null;
    });

    public bool HasPendingDeviceLink() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM pending_link WHERE id=1);";
        return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
    });

    internal void SavePendingDeviceLink(PendingDeviceLink pending)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO pending_link VALUES(1,$origin,$request,$service,$mls,$archive,$cap,$init,$leaf,NULL)
                """;
            // Do not replace a candidate whose signed admission might already exist.
            cmd.CommandText += " ON CONFLICT(id) DO NOTHING;";
            using var check = conn.CreateCommand();
            check.Transaction = tx;
            check.CommandText = "SELECT EXISTS(SELECT 1 FROM account_meta);";
            if (Convert.ToInt64(check.ExecuteScalar()) != 0)
                throw new InvalidOperationException("An account already exists.");
            cmd.Parameters.AddWithValue("$origin",pending.ServiceOrigin);
            cmd.Parameters.AddWithValue("$request",pending.Request);
            cmd.Parameters.AddWithValue("$service",pending.ServicePrivate);
            cmd.Parameters.AddWithValue("$mls",pending.MlsPrivate);
            cmd.Parameters.AddWithValue("$archive",pending.ArchivePrivate);
            cmd.Parameters.AddWithValue("$cap",pending.Capability);
            cmd.Parameters.AddWithValue("$init",pending.PackageInitPrivate);
            cmd.Parameters.AddWithValue("$leaf",pending.PackageLeafPrivate);
            if (cmd.ExecuteNonQuery()!=1) throw new InvalidOperationException("A device link is already pending.");
        });
    }

    internal PendingDeviceLink? LoadPendingDeviceLink() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT service_origin,request_bytes,service_private,mls_private,archive_private,mailbox_capability,
                   package_init_private,package_leaf_private,approval_return FROM pending_link WHERE id=1;
            """;
        using var r=cmd.ExecuteReader();
        return r.Read() ? new PendingDeviceLink(r.GetString(0),(byte[])r[1],(byte[])r[2],(byte[])r[3],
            (byte[])r[4],(byte[])r[5],(byte[])r[6],(byte[])r[7],r.IsDBNull(8)?null:(byte[])r[8]) : null;
    });

    internal void SaveVerifiedLinkReturn(byte[] request,byte[] approval) => RunWriteTransaction((conn,tx)=>
    {
        using var cmd=conn.CreateCommand();
        cmd.Transaction=tx;
        cmd.CommandText="""
            UPDATE pending_link SET approval_return=$approval WHERE id=1 AND request_bytes=$request
              AND (approval_return IS NULL OR approval_return=$approval);
            """;
        cmd.Parameters.AddWithValue("$request",request);
        cmd.Parameters.AddWithValue("$approval",approval);
        if(cmd.ExecuteNonQuery()!=1) throw new InvalidDataException("Pending link changed.");
    });

    internal void SavePendingLinkCreation(byte[] request, StoredEnrollmentCreation creation)
    {
        var credential=creation.Credential;
        if (!Guid.TryParseExact(creation.ChallengeId,"D",out _) || credential.CredentialId.Length is <1 or >1023 ||
            credential.PublicKey.Length!=65 || credential.PublicKey[0]!=4 ||
            credential.AttestationObject.Length is <1 or >8192 || credential.ClientData.Length is <1 or >4096)
            throw new InvalidDataException("Invalid linked credential creation.");
        RunWriteTransaction((conn,tx)=>
        {
            using var cmd=conn.CreateCommand();
            cmd.Transaction=tx;
            cmd.CommandText="""
                INSERT INTO pending_link_creation
                SELECT 1,$challenge,$id,$pub,$att,$data FROM pending_link WHERE id=1 AND request_bytes=$request
                AND approval_return IS NOT NULL;
                """;
            cmd.Parameters.AddWithValue("$challenge",creation.ChallengeId);
            cmd.Parameters.AddWithValue("$id",credential.CredentialId);
            cmd.Parameters.AddWithValue("$pub",credential.PublicKey);
            cmd.Parameters.AddWithValue("$att",credential.AttestationObject);
            cmd.Parameters.AddWithValue("$data",credential.ClientData);
            cmd.Parameters.AddWithValue("$request",request);
            if(cmd.ExecuteNonQuery()!=1) throw new InvalidDataException("Pending device link changed.");
        });
    }

    internal StoredEnrollmentCreation? LoadPendingLinkCreation()=>RunRead(conn=>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="SELECT challenge_id,credential_id,credential_public,attestation,client_data FROM pending_link_creation WHERE id=1;";
        using var r=cmd.ExecuteReader();
        return r.Read()?new StoredEnrollmentCreation(r.GetString(0),
            new PasskeyCreation((byte[])r[1],(byte[])r[2],(byte[])r[3],(byte[])r[4])):null;
    });

    internal void SavePendingLinkedAccount(PendingDeviceLink pending, byte[] approvalReturn,
        IReadOnlyList<byte[]> log, FreshnessDecision proof, StoredEnrollmentCreation creation, long now)
    {
        if (pending.ApprovalReturn is null || !pending.ApprovalReturn.AsSpan().SequenceEqual(approvalReturn) ||
            log.Count is <2 or >MaxControlRecords || log.Sum(r=>(long)r.Length)>MaxControlLogBytes ||
            log.Any(r=>r.Length is <1 or >MaxControlRecordBytes))
            throw new InvalidDataException("Invalid linked account proof.");
        var verified=PairingCeremony.VerifyAdmission(pending.Request,approvalReturn,log);
        var chain=verified.Chain;
        if (!proof.IsCurrentFor(chain,now)) throw new CryptographicException("Fresh directory proof required.");
        var request=PairingCeremony.DecodeLinkRequest(pending.Request,verified.Admission.IssuedAtUnixSeconds);
        using var service=ECDsa.Create();
        service.ImportPkcs8PrivateKey(pending.ServicePrivate,out int read);
        var package=MlsKeyPackage.DecodeMlsMessage(request.OneUseKeyPackageMlsMessage);
        var hpke=MlsCipherSuite.PqHybrid0x0020.Hpke;
        if (read!=pending.ServicePrivate.Length ||
            !service.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(request.ServiceP256PublicKey) ||
            !SignaturePrimitives.DerivePublicKey(SignatureAlgorithmKind.MlDsa44,pending.MlsPrivate).AsSpan().SequenceEqual(request.MlsSigningMlDsa44PublicKey) ||
            !SignaturePrimitives.DerivePublicKey(SignatureAlgorithmKind.MlDsa44,pending.ArchivePrivate).AsSpan().SequenceEqual(request.ArchiveWriterMlDsa44PublicKey) ||
            !SHA256.HashData(pending.Capability).AsSpan().SequenceEqual(request.MailboxCapabilityHash) ||
            !hpke.DerivePublicKey(pending.PackageInitPrivate).AsSpan().SequenceEqual(package.InitKey) ||
            !hpke.DerivePublicKey(pending.PackageLeafPrivate).AsSpan().SequenceEqual(package.LeafNode.EncryptionKey))
            throw new CryptographicException("Pending link private keys do not match admission.");
        var account=new StoredAccountState(chain.AccountId,chain.Handle,chain.Handle,request.DeviceId,false,
            pending.ServicePrivate,request.ServiceP256PublicKey,pending.MlsPrivate,request.MlsSigningMlDsa44PublicKey,
            pending.ArchivePrivate,request.ArchiveWriterMlDsa44PublicKey,null,chain.HeadDigest,chain.RecoveryGeneration,
            chain.Sequence,chain.DeletionFloor,proof.WitnessTimestamp,false,false);
        var credential=creation.Credential;
        if (!Guid.TryParseExact(creation.ChallengeId,"D",out _) || credential.CredentialId.Length is <1 or >1023 ||
            credential.PublicKey.Length!=65 || credential.PublicKey[0]!=4 ||
            credential.AttestationObject.Length is <1 or >8192 || credential.ClientData.Length is <1 or >4096)
            throw new InvalidDataException("Invalid linked credential.");
        var enrollment=new StoredEnrollment(pending.ServiceOrigin,credential.CredentialId,pending.Capability,false,true);
        SaveInitialAccountCore(account,log,chain,enrollment,creation,pending,verified.AdmissionDigest,request.OneUseKeyPackageMlsMessage);
    }

    internal PendingLinkedCredential? LoadPendingLinkedCredential() => RunRead(conn =>
    {
        using var cmd=conn.CreateCommand();
        cmd.CommandText="""
            SELECT l.admission_digest,p.challenge_id,e.credential_id,p.credential_public_key,p.attestation,p.client_data
              FROM linked_enrollment l JOIN enrollment_creation p ON p.id=l.id
              JOIN account_enrollment e ON e.id=l.id JOIN account_meta a ON a.id=l.id
              WHERE l.id=1 AND e.is_confirmed=0 AND a.is_retired=0 AND a.is_frozen=0;
            """;
        using var r=cmd.ExecuteReader();
        return r.Read()?new PendingLinkedCredential((byte[])r[0],new StoredEnrollmentCreation(r.GetString(1),
            new PasskeyCreation((byte[])r[2],(byte[])r[3],(byte[])r[4],(byte[])r[5]))):null;
    });
}
