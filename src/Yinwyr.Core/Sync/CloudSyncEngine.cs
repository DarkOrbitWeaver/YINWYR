using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Storage;

namespace Yinwyr.Core.Sync;

public sealed record ArchiveManifestCommit(
    byte[] AccountId,
    byte[] WriterDeviceId,
    ulong Generation,
    ulong DeletionFloor,
    ulong WriterSequence,
    byte[] ParentDigest,
    byte[] WrappedManifestKey,
    byte[] ManifestNonce,
    byte[] EncryptedManifest,
    byte[] EncryptedManifestDigest,
    long TotalArchiveBytes,
    byte[] WriterSignature,
    byte[] ObjectId)
{
    public byte[] ComputeCommitDigest() => SHA384.HashData(Encode());

    public byte[] Encode()
    {
        using var w = new CborCanonicalWriter();
        w.WriteCanonicalMap([
            (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(AccountId)),
            (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeBytes(WriterDeviceId)),
            (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeUInt(Generation)),
            (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeUInt(DeletionFloor)),
            (CborCanonicalWriter.EncodeInt(5), CborCanonicalWriter.EncodeUInt(WriterSequence)),
            (CborCanonicalWriter.EncodeInt(6), CborCanonicalWriter.EncodeBytes(ParentDigest)),
            (CborCanonicalWriter.EncodeInt(7), CborCanonicalWriter.EncodeBytes(WrappedManifestKey)),
            (CborCanonicalWriter.EncodeInt(8), CborCanonicalWriter.EncodeBytes(ManifestNonce)),
            (CborCanonicalWriter.EncodeInt(9), CborCanonicalWriter.EncodeBytes(EncryptedManifest)),
            (CborCanonicalWriter.EncodeInt(10), CborCanonicalWriter.EncodeBytes(EncryptedManifestDigest)),
            (CborCanonicalWriter.EncodeInt(11), CborCanonicalWriter.EncodeInt(TotalArchiveBytes)),
            (CborCanonicalWriter.EncodeInt(12), CborCanonicalWriter.EncodeBytes(WriterSignature)),
            (CborCanonicalWriter.EncodeInt(13), CborCanonicalWriter.EncodeBytes(ObjectId)),
        ]);
        return w.ToArray();
    }

    public static ArchiveManifestCommit Decode(ReadOnlySpan<byte> encoded)
    {
        if (encoded.Length > 8192) throw new InvalidDataException("Oversized archive commit.");
        var r = new CborCanonicalReader(encoded);
        if (r.ReadMapHeader(13) != 13) throw new InvalidDataException("Incomplete archive commit.");
        var commit = new ArchiveManifestCommit(
            Field(ref r, 1, 32), Field(ref r, 2, 16), Number(ref r, 3), Number(ref r, 4),
            Number(ref r, 5), Field(ref r, 6, 48, emptyAllowed: true), Field(ref r, 7, 40),
            Field(ref r, 8, 12), Field(ref r, 9, 137), Field(ref r, 10, 48),
            checked((long)Number(ref r, 11)), Field(ref r, 12, 2420), Field(ref r, 13, 16));
        r.EnsureConsumed();
        if (commit.WriterSequence == 0 || commit.Generation <= commit.DeletionFloor ||
            (commit.WriterSequence == 1) != (commit.ParentDigest.Length == 0) ||
            commit.TotalArchiveBytes is < 16 or > CloudArchiveCrypto.AccountQuotaBytes)
            throw new InvalidDataException("Invalid archive sequence or size.");
        return commit;
    }

    private static byte[] Field(ref CborCanonicalReader reader, int key, int size, bool emptyAllowed = false)
    {
        if (reader.ReadInt32() != key) throw new InvalidDataException("Unexpected archive field.");
        var value = reader.ReadBytes(size);
        if (value.Length != size && !(emptyAllowed && value.IsEmpty))
            throw new InvalidDataException("Invalid archive field length.");
        return value.ToArray();
    }

    private static ulong Number(ref CborCanonicalReader reader, int key)
    {
        if (reader.ReadInt32() != key) throw new InvalidDataException("Unexpected archive field.");
        return reader.ReadUInt64();
    }

    public byte[] EncodeTbs()
    {
        using var w = new TlsWriter(4096);
        w.WriteBytes("YINWYR-ARCHIVE-COMMIT-V1"u8);
        w.WriteBytes(AccountId);
        w.WriteBytes(WriterDeviceId);
        w.WriteBytes(ObjectId);
        w.WriteUint64(Generation);
        w.WriteUint64(DeletionFloor);
        w.WriteUint64(WriterSequence);
        w.WriteVector(ParentDigest);
        w.WriteVector(WrappedManifestKey);
        w.WriteBytes(ManifestNonce);
        w.WriteVector(EncryptedManifestDigest);
        w.WriteUint64(checked((ulong)TotalArchiveBytes));
        return w.ToArray();
    }
}

public interface ICloudArchiveTransport
{
    Task<bool> StageObjectAsync(byte[] accountId, byte[] objectId, ulong generation, byte[] ciphertext, byte[] digest, CancellationToken ct = default);
    Task<(bool Accepted, byte[]? WinningHeadDigest)> PublishManifestAsync(ArchiveManifestCommit commit, CancellationToken ct = default);
    Task<byte[]?> FetchObjectAsync(byte[] accountId, byte[] objectId, CancellationToken ct = default);
    Task<ArchiveManifestCommit?> FetchHeadAsync(byte[] accountId, CancellationToken ct = default);
    Task<bool> RetireArchiveAsync(byte[] accountId, ulong newDeletionFloor, byte[] controlCoseBytes, CancellationToken ct = default);
}

public static class CloudArchiveCrypto
{
    public const int ChunkSize = 256 * 1024;
    public const long AccountQuotaBytes = 32L * 1024 * 1024;

    public static byte[] GenerateHistoryWrappingKey() => RandomNumberGenerator.GetBytes(32);

    public static byte[] WrapDataKey(ReadOnlySpan<byte> historyWrappingKey, ReadOnlySpan<byte> dataKey)
    {
        if (historyWrappingKey.Length != 32 || dataKey.Length != 32)
            throw new ArgumentException("Both keys must be 256-bit.");

        var engine = new AesWrapEngine();
        byte[] kek = historyWrappingKey.ToArray();
        byte[] dk = dataKey.ToArray();
        try
        {
            engine.Init(forWrapping: true, new KeyParameter(kek));
            return engine.Wrap(dk, 0, dk.Length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
            CryptographicOperations.ZeroMemory(dk);
        }
    }

    public static byte[] UnwrapDataKey(ReadOnlySpan<byte> historyWrappingKey, ReadOnlySpan<byte> wrappedKey)
    {
        if (historyWrappingKey.Length != 32 || wrappedKey.Length != 40)
            throw new CryptographicException("Invalid wrapped key parameters.");

        var engine = new AesWrapEngine();
        byte[] kek = historyWrappingKey.ToArray();
        try
        {
            engine.Init(forWrapping: false, new KeyParameter(kek));
            return engine.Unwrap(wrappedKey.ToArray(), 0, wrappedKey.Length);
        }
        // A wrong or retired archive key is a refusal like any other. Callers handle
        // CryptographicException; the library's own exception type would escape them.
        catch (Org.BouncyCastle.Crypto.InvalidCipherTextException)
        {
            throw new CryptographicException("Wrapped key rejected.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
        }
    }

    public static (byte[] Ciphertext, byte[] WrappedDataKey, byte[] Nonce, byte[] Digest) SealChunk(
        ReadOnlySpan<byte> historyWrappingKey,
        ReadOnlySpan<byte> accountId,
        ulong generation,
        ReadOnlySpan<byte> objectId,
        int chunkIndex,
        int totalChunks,
        ReadOnlySpan<byte> plaintext)
    {
        byte[] dataKey = RandomNumberGenerator.GetBytes(32);
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] aad = BuildChunkAad(accountId, generation, objectId, chunkIndex, totalChunks, plaintext.Length);
        byte[] ciphertext = new byte[checked(plaintext.Length + 16)];
        try
        {
            using (var aes = new AesGcm(dataKey, 16))
                aes.Encrypt(nonce, plaintext, ciphertext.AsSpan(0, plaintext.Length), ciphertext.AsSpan(plaintext.Length), aad);

            byte[] wrapped = WrapDataKey(historyWrappingKey, dataKey);
            byte[] digest = SHA384.HashData(ciphertext);
            return (ciphertext, wrapped, nonce, digest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    public static byte[] OpenChunk(
        ReadOnlySpan<byte> historyWrappingKey,
        ReadOnlySpan<byte> accountId,
        ulong generation,
        ReadOnlySpan<byte> objectId,
        int chunkIndex,
        int totalChunks,
        ReadOnlySpan<byte> wrappedDataKey,
        ReadOnlySpan<byte> nonce,
        ReadOnlySpan<byte> ciphertext)
    {
        if (ciphertext.Length < 16 || nonce.Length != 12)
            throw new CryptographicException("Invalid encrypted chunk.");

        int plainLen = ciphertext.Length - 16;
        byte[] dataKey = UnwrapDataKey(historyWrappingKey, wrappedDataKey);
        byte[] aad = BuildChunkAad(accountId, generation, objectId, chunkIndex, totalChunks, plainLen);
        byte[] plaintext = new byte[plainLen];
        try
        {
            using var aes = new AesGcm(dataKey, 16);
            aes.Decrypt(nonce, ciphertext[..plainLen], ciphertext[plainLen..], plaintext, aad);
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    private static byte[] BuildChunkAad(
        ReadOnlySpan<byte> accountId,
        ulong generation,
        ReadOnlySpan<byte> objectId,
        int chunkIndex,
        int totalChunks,
        int plaintextLength)
    {
        using var w = new TlsWriter(128);
        w.WriteBytes("YINWYR-SYNC-CHUNK-V1"u8);
        w.WriteBytes(accountId);
        w.WriteUint64(generation);
        w.WriteBytes(objectId);
        w.WriteUint32(checked((uint)chunkIndex));
        w.WriteUint32(checked((uint)totalChunks));
        w.WriteUint32(checked((uint)plaintextLength));
        return w.ToArray();
    }
}

public sealed class CloudSyncEngine
{
    private readonly EncryptedVault vault;
    private readonly ICloudArchiveTransport archiveTransport;

    public CloudSyncEngine(EncryptedVault vault, ICloudArchiveTransport archiveTransport)
    {
        this.vault = vault;
        this.archiveTransport = archiveTransport;
    }

    public StoredSyncState EnableSyncWithConsent(
        bool userCheckedUnderstand,
        ControlChainState chain,
        byte[] adminPrivateSeed,
        long nowUnixSeconds,
        out byte[] controlRecordBytes)
    {
        if (!userCheckedUnderstand)
            throw new InvalidOperationException("Explicit informed consent checkbox required before enabling cloud sync.");

        var acct = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
        if (!acct.IsApprovingDevice)
            throw new InvalidOperationException("Only the approving device can enable account-wide cloud sync.");

        if (!acct.AccountId.AsSpan().SequenceEqual(chain.AccountId) || chain.SyncEnabled ||
            LoadSyncState(acct.AccountId)?.Enabled == true || PendingRetirement(acct.AccountId) is not null)
            throw new InvalidOperationException("Check the account and complete any pending retirement before enabling sync.");

        ulong nextGen = Math.Max(chain.SyncGeneration, chain.DeletionFloor) + 1;
        var payload = new ControlPayload(
            ControlRecordCodec.CurrentSchemaVersion,
            ControlRecordType.SetSyncPolicy,
            acct.AccountId,
            chain.RecoveryGeneration,
            chain.Sequence + 1,
            chain.HeadDigest,
            chain.ProtocolFloor,
            chain.RecoveryPublicKey,
            chain.AdminPublicKey,
            chain.Handle,
            null, null, null, null,
            SyncEnabled: true,
            SyncGeneration: nextGen,
            DeletionFloor: chain.DeletionFloor,
            nowUnixSeconds,
            NoRecovery: chain.NoRecovery ? true : null);

        controlRecordBytes = ControlRecordCodec.SignAdminAction(adminPrivateSeed, payload);
        chain.ApplySuccessor(controlRecordBytes);

        byte[] wrappingKey = CloudArchiveCrypto.GenerateHistoryWrappingKey();
        var state = new StoredSyncState(
            acct.AccountId,
            Enabled: true,
            CurrentGeneration: nextGen,
            DeletionFloor: chain.DeletionFloor,
            WriterSequence: 0,
            HeadDigest: null,
            HistoryWrappingKey: wrappingKey,
            LastCheckpointUnixSeconds: nowUnixSeconds,
            BytesUsed: 0);

        SaveSyncState(state);
        return state;
    }

    public async Task<(bool Success, string? Error)> UploadBatchAsync(
        ControlChainState chain,
        FreshnessDecision freshness,
        ReadOnlyMemory<byte> innerManifestPlaintext,
        long nowUnixSeconds,
        CancellationToken ct = default)
    {
        if (!freshness.IsCurrentFor(chain, nowUnixSeconds))
            return (false, "Current account proof required.");

        var acct = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
        var sync = LoadSyncState(acct.AccountId);
        if (sync is null || !sync.Enabled || sync.HistoryWrappingKey is null)
            return (false, "Cloud sync is off.");

        if (!chain.AccountId.AsSpan().SequenceEqual(acct.AccountId) || !freshness.ConfirmsArchive(chain, sync.HeadDigest ?? [], nowUnixSeconds) ||
            acct.IsFrozenEquivocation || acct.IsRetired || !chain.SyncEnabled || sync.CurrentGeneration != chain.SyncGeneration || sync.CurrentGeneration <= chain.DeletionFloor || sync.CurrentGeneration <= acct.HighWaterDeletionFloor)
            return (false, "Sync generation retired by deletion floor; upload refused.");

        if (sync.BytesUsed + innerManifestPlaintext.Length + 64 > CloudArchiveCrypto.AccountQuotaBytes)
            return (false, "Cloud storage full (32 MiB limit).");

        byte[] objectId = RandomNumberGenerator.GetBytes(16);
        var (ciphertext, wrappedDataKey, nonce, digest) = CloudArchiveCrypto.SealChunk(
            sync.HistoryWrappingKey,
            acct.AccountId,
            sync.CurrentGeneration,
            objectId,
            chunkIndex: 0,
            totalChunks: 1,
            innerManifestPlaintext.Span);

        bool staged = await archiveTransport.StageObjectAsync(
            acct.AccountId, objectId, sync.CurrentGeneration, ciphertext, digest, ct).ConfigureAwait(false);
        if (!staged)
            return (false, "Staging upload failed.");

        byte[] manifestKey = RandomNumberGenerator.GetBytes(32);
        byte[] manifestNonce = RandomNumberGenerator.GetBytes(12);
        byte[] wrappedManifestKey;
        byte[] encManifest;
        try
        {
            using var innerWriter = new TlsWriter(256);
            innerWriter.WriteBytes(objectId);
            innerWriter.WriteVector(wrappedDataKey);
            innerWriter.WriteBytes(nonce);
            innerWriter.WriteBytes(digest);
            innerWriter.WriteUint32(checked((uint)ciphertext.Length));

            encManifest = new byte[innerWriter.Length + 16];
            using (var aes = new AesGcm(manifestKey, 16))
                aes.Encrypt(manifestNonce, innerWriter.WrittenSpan, encManifest.AsSpan(0, innerWriter.Length), encManifest.AsSpan(innerWriter.Length));

            wrappedManifestKey = CloudArchiveCrypto.WrapDataKey(sync.HistoryWrappingKey, manifestKey);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(manifestKey);
        }

        byte[] encManifestDigest = SHA384.HashData(encManifest);
        var commitUnsigned = new ArchiveManifestCommit(
            acct.AccountId,
            acct.OwnDeviceId,
            sync.CurrentGeneration,
            chain.DeletionFloor,
            sync.WriterSequence + 1,
            sync.HeadDigest ?? [],
            wrappedManifestKey,
            manifestNonce,
            encManifest,
            encManifestDigest,
            sync.BytesUsed + ciphertext.Length,
            [], objectId);

        byte[] sig = SignaturePrimitives.Sign(
            SignatureAlgorithmKind.MlDsa44, acct.ArchiveWriterPrivateSeed, commitUnsigned.EncodeTbs());
        var commit = commitUnsigned with { WriterSignature = sig };

        var (accepted, winner) = await archiveTransport.PublishManifestAsync(commit, ct).ConfigureAwait(false);
        if (!accepted || winner is null || !winner.AsSpan().SequenceEqual(commit.ComputeCommitDigest()))
            return (false, "Manifest compare-and-swap conflict; refresh head before retry.");

        bool updated = vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                UPDATE sync_state SET writer_sequence=$next, head_digest=$digest,
                    last_checkpoint_at=$ts, bytes_used=$bytes
                WHERE account_id=$id AND enabled=1 AND current_generation=$generation
                    AND deletion_floor=$floor AND writer_sequence=$previous AND head_digest IS $parent;
                """;
            cmd.Parameters.AddWithValue("$id", sync.AccountId);
            cmd.Parameters.AddWithValue("$generation", checked((long)sync.CurrentGeneration));
            cmd.Parameters.AddWithValue("$floor", checked((long)sync.DeletionFloor));
            cmd.Parameters.AddWithValue("$previous", checked((long)sync.WriterSequence));
            cmd.Parameters.AddWithValue("$parent", (object?)sync.HeadDigest ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$next", checked((long)commit.WriterSequence));
            cmd.Parameters.AddWithValue("$digest", winner);
            cmd.Parameters.AddWithValue("$ts", nowUnixSeconds);
            cmd.Parameters.AddWithValue("$bytes", commit.TotalArchiveBytes);
            return cmd.ExecuteNonQuery() == 1;
        });
        if (!updated) return (false, "Archive changed during upload. Refresh before retrying.");

        return (true, null);
    }

    // Returns the plaintext of the archive head, or throws. Checks run cheapest first, and nothing is
    // fetched or decrypted for a head this device may not open:
    //   1. This device is on the witnessed roster and holds the key of the generation the signed policy
    //      names. A device linked after the archive was written holds no key, and a key from a retired
    //      generation does not count, so neither asks the service for anything.
    //   2. The head is the one the witness confirmed, for the current generation and deletion floor, and
    //      a device on the current roster signed it. A head signed by a removed device is refused.
    //   3. The head is the one this device last saw, or its direct successor. Only then is its object fetched.
    //   4. The account, the archive state and the proof are checked again after the download.
    public async Task<byte[]> DownloadVerifiedHeadAsync(
        ControlChainState chain, FreshnessDecision proof, long nowUnixSeconds, CancellationToken ct = default)
    {
        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("No local account.");
        if (!account.AccountId.AsSpan().SequenceEqual(chain.AccountId) || account.IsRetired ||
            account.IsFrozenEquivocation || !chain.SyncEnabled || !proof.IsCurrentFor(chain, nowUnixSeconds) ||
            !chain.IsAuthorizedMlsLeaf(account.MlsSigningPublicKey, account.OwnDeviceId))
            throw new CryptographicException("Current device authority required.");
        ForgetKey(RequireArchiveKey(LoadSyncState(account.AccountId), chain));

        var head = await archiveTransport.FetchHeadAsync(account.AccountId, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("No archive head available.");
        var digest = head.ComputeCommitDigest();
        if (!proof.ConfirmsArchive(chain, digest, nowUnixSeconds) ||
            !account.AccountId.AsSpan().SequenceEqual(head.AccountId) || head.Generation != chain.SyncGeneration ||
            head.Generation <= account.HighWaterDeletionFloor || head.DeletionFloor != chain.DeletionFloor ||
            !SHA384.HashData(head.EncryptedManifest).AsSpan().SequenceEqual(head.EncryptedManifestDigest))
            throw new CryptographicException("Unconfirmed or retired archive head.");

        var writer = chain.ActiveDevices.SingleOrDefault(d => d.DeviceId.AsSpan().SequenceEqual(head.WriterDeviceId));
        if (writer is null || !SignaturePrimitives.Verify(SignatureAlgorithmKind.MlDsa44,
                writer.ArchiveWriterMlDsa44PublicKey, head.EncodeTbs(), head.WriterSignature))
            throw new CryptographicException("Invalid archive writer signature.");

        var seen = RequireArchiveKey(LoadSyncState(account.AccountId), chain);
        ForgetKey(seen);
        if (!ContinuesFrom(seen, head, digest, objectLength: null))
            throw new CryptographicException("Archive requires reconciliation.");

        var ciphertext = await archiveTransport.FetchObjectAsync(account.AccountId, head.ObjectId, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException("Missing archive object.");
        ct.ThrowIfCancellationRequested();

        var current = vault.LoadAccountState() ?? throw new InvalidOperationException("No local account.");
        var local = RequireArchiveKey(LoadSyncState(account.AccountId), chain);
        byte[] key = local.HistoryWrappingKey!;
        try
        {
            if (current.IsRetired || current.IsFrozenEquivocation || head.Generation <= current.HighWaterDeletionFloor ||
                !proof.ConfirmsArchive(chain, digest, nowUnixSeconds) || !ContinuesFrom(local, head, digest, ciphertext.Length))
                throw new CryptographicException("Archive requires reconciliation.");

            return OpenManifestObject(head, key, ciphertext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    // The archive key this device holds must belong to the generation and floor the signed policy names.
    private static StoredSyncState RequireArchiveKey(StoredSyncState? state, ControlChainState chain)
    {
        if (state is null) throw new InvalidOperationException("No sync state.");
        if (state.HistoryWrappingKey is null) throw new InvalidOperationException("No history key.");
        if (state.Enabled && state.CurrentGeneration == chain.SyncGeneration && state.DeletionFloor == chain.DeletionFloor)
            return state;

        ForgetKey(state);
        throw new CryptographicException("Archive requires reconciliation.");
    }

    private static void ForgetKey(StoredSyncState state)
    {
        if (state.HistoryWrappingKey is { } key) CryptographicOperations.ZeroMemory(key);
    }

    // True when the head is the one this device last recorded, or the next commit after it.
    // The byte total of a successor can only be checked once the length of its object is known.
    private static bool ContinuesFrom(StoredSyncState state, ArchiveManifestCommit head, byte[] digest, int? objectLength)
    {
        if (state.HeadDigest is not null && state.HeadDigest.AsSpan().SequenceEqual(digest)) return true;
        return head.WriterSequence == state.WriterSequence + 1 &&
            head.ParentDigest.AsSpan().SequenceEqual(state.HeadDigest ?? []) &&
            (objectLength is not int length || head.TotalArchiveBytes == state.BytesUsed + length);
    }

    private static byte[] OpenManifestObject(ArchiveManifestCommit head, byte[] key, byte[] ciphertext)
    {
        if (head.EncryptedManifest.Length != 137 || ciphertext.Length is < 16 or > CloudArchiveCrypto.ChunkSize + 16)
            throw new InvalidDataException("Archive object length out of range.");
        byte[] manifestKey = CloudArchiveCrypto.UnwrapDataKey(key, head.WrappedManifestKey);
        byte[] plain = new byte[121];
        try
        {
            using var aes = new AesGcm(manifestKey, 16);
            aes.Decrypt(head.ManifestNonce, head.EncryptedManifest.AsSpan(0, 121), head.EncryptedManifest.AsSpan(121), plain);
            var reader = new TlsReader(plain);
            var id = reader.ReadOpaque(16);
            var wrapped = reader.ReadVector(40);
            var nonce = reader.ReadOpaque(12);
            var digest = reader.ReadOpaque(48);
            uint length = reader.ReadUint32();
            reader.EnsureConsumed();
            if (!id.SequenceEqual(head.ObjectId) || length != ciphertext.Length ||
                !digest.SequenceEqual(SHA384.HashData(ciphertext)))
                throw new CryptographicException("Archive object mismatch.");
            return CloudArchiveCrypto.OpenChunk(key, head.AccountId, head.Generation, id, 0, 1, wrapped, nonce, ciphertext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(manifestKey);
        }
    }

    public async Task<byte[]> DeleteCloudSavedDataAsync(
        ControlChainState chain,
        byte[] adminPrivateSeed,
        long nowUnixSeconds,
        CancellationToken ct = default)
    {
        var acct = vault.LoadAccountState() ?? throw new InvalidOperationException("Account not initialized.");
        if (!acct.IsApprovingDevice)
            throw new InvalidOperationException("Only the approving device can delete cloud saved data.");

        if (!acct.AccountId.AsSpan().SequenceEqual(chain.AccountId) || PendingRetirement(acct.AccountId) is not null)
            throw new InvalidOperationException("Check the account and retry any pending retirement first.");

        ulong newFloor = Math.Max(chain.DeletionFloor, chain.SyncGeneration) + 1;
        var payload = new ControlPayload(
            ControlRecordCodec.CurrentSchemaVersion,
            ControlRecordType.AdvanceDeletionFloor,
            acct.AccountId,
            chain.RecoveryGeneration,
            chain.Sequence + 1,
            chain.HeadDigest,
            chain.ProtocolFloor,
            chain.RecoveryPublicKey,
            chain.AdminPublicKey,
            chain.Handle,
            null, null, null, null,
            SyncEnabled: false,
            SyncGeneration: newFloor,
            DeletionFloor: newFloor,
            nowUnixSeconds,
            NoRecovery: chain.NoRecovery ? true : null);

        byte[] controlBytes = ControlRecordCodec.SignAdminAction(adminPrivateSeed, payload);
        chain.ApplySuccessor(controlBytes);

        // Local conversations and ordinary local media remain untouched; only archive keys are erased.
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = """
                INSERT INTO sync_state(account_id, enabled, current_generation, deletion_floor, writer_sequence, head_digest, history_key, last_checkpoint_at, bytes_used)
                VALUES($aid, 0, $fl, $fl, 0, NULL, NULL, $ts, 0)
                ON CONFLICT(account_id) DO UPDATE SET
                    enabled = 0,
                    current_generation = $fl,
                    deletion_floor = $fl,
                    head_digest = NULL,
                    history_key = NULL,
                    last_checkpoint_at = $ts,
                    writer_sequence = 0,
                    bytes_used = 0 WHERE sync_state.current_generation < $fl AND sync_state.deletion_floor < $fl;
                """;
            upd.Parameters.AddWithValue("$aid", acct.AccountId);
            upd.Parameters.AddWithValue("$fl", (long)newFloor);
            upd.Parameters.AddWithValue("$ts", nowUnixSeconds);
            if (upd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Stale retirement.");
            using var pending = conn.CreateCommand();
            pending.Transaction = tx;
            pending.CommandText = "INSERT INTO pending_retirement VALUES($id, $floor, $record)";
            pending.Parameters.AddWithValue("$id", acct.AccountId);
            pending.Parameters.AddWithValue("$floor", checked((long)newFloor));
            pending.Parameters.AddWithValue("$record", controlBytes);
            pending.ExecuteNonQuery();
        });

        // The transaction above preserves the local deletion floor and signed pending intent.
        // It is not a witnessed directory update; never replace the durable control head here.
        if (!await RetryRetirementAsync(ct).ConfigureAwait(false))
            throw new IOException("Local sync is disabled. Remote archive deletion is unconfirmed.");
        return controlBytes;
    }

    private (ulong Floor, byte[] Record)? PendingRetirement(byte[] id) =>
        vault.RunRead<(ulong, byte[])?>(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT floor, signed_control FROM pending_retirement WHERE account_id=$id";
            cmd.Parameters.AddWithValue("$id", id);
            using var reader = cmd.ExecuteReader();
            return reader.Read() ? (checked((ulong)reader.GetInt64(0)), (byte[])reader[1]) : null;
        });

    public async Task<bool> RetryRetirementAsync(CancellationToken ct = default)
    {
        var account = vault.LoadAccountState() ?? throw new InvalidOperationException("No account.");
        if (!account.IsApprovingDevice) throw new InvalidOperationException("Approving device required.");
        if (PendingRetirement(account.AccountId) is not { } pending) return true;
        if (!await archiveTransport.RetireArchiveAsync(account.AccountId, pending.Floor, pending.Record, ct)
            .ConfigureAwait(false)) return false;
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM pending_retirement WHERE account_id=$id AND floor=$floor AND signed_control=$record";
            cmd.Parameters.AddWithValue("$id", account.AccountId);
            cmd.Parameters.AddWithValue("$floor", checked((long)pending.Floor));
            cmd.Parameters.AddWithValue("$record", pending.Record);
            cmd.ExecuteNonQuery();
        });
        return true;
    }

    public StoredSyncState? LoadSyncState(byte[] accountId)
    {
        return vault.RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT * FROM sync_state WHERE account_id = $aid;";
            cmd.Parameters.AddWithValue("$aid", accountId);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;
            return new StoredSyncState(
                (byte[])r["account_id"],
                Convert.ToInt32(r["enabled"]) != 0,
                (ulong)Convert.ToInt64(r["current_generation"]),
                (ulong)Convert.ToInt64(r["deletion_floor"]),
                (ulong)Convert.ToInt64(r["writer_sequence"]),
                r["head_digest"] == DBNull.Value ? null : (byte[])r["head_digest"],
                r["history_key"] == DBNull.Value ? null : (byte[])r["history_key"],
                Convert.ToInt64(r["last_checkpoint_at"]),
                Convert.ToInt64(r["bytes_used"]));
        });
    }

    private void SaveSyncState(StoredSyncState s)
    {
        vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO sync_state(account_id, enabled, current_generation, deletion_floor, writer_sequence, head_digest, history_key, last_checkpoint_at, bytes_used)
                VALUES($aid, $en, $gen, $fl, $wseq, $head, $hk, $ts, $used)
                ON CONFLICT(account_id) DO UPDATE SET
                    enabled = excluded.enabled,
                    current_generation = excluded.current_generation,
                    deletion_floor = MAX(sync_state.deletion_floor, excluded.deletion_floor),
                    writer_sequence = excluded.writer_sequence,
                    head_digest = excluded.head_digest,
                    history_key = excluded.history_key,
                    last_checkpoint_at = excluded.last_checkpoint_at,
                    bytes_used = excluded.bytes_used
                    WHERE sync_state.enabled=0 AND sync_state.current_generation < excluded.current_generation
                        AND sync_state.deletion_floor = excluded.deletion_floor;
                """;
            cmd.Parameters.AddWithValue("$aid", s.AccountId);
            cmd.Parameters.AddWithValue("$en", s.Enabled ? 1 : 0);
            cmd.Parameters.AddWithValue("$gen", (long)s.CurrentGeneration);
            cmd.Parameters.AddWithValue("$fl", (long)s.DeletionFloor);
            cmd.Parameters.AddWithValue("$wseq", (long)s.WriterSequence);
            cmd.Parameters.AddWithValue("$head", (object?)s.HeadDigest ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$hk", (object?)s.HistoryWrappingKey ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$ts", s.LastCheckpointUnixSeconds);
            cmd.Parameters.AddWithValue("$used", s.BytesUsed);
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("Archive state changed.");
        });
    }
}
