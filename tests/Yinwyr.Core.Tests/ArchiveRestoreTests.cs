using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Sync;
using Xunit;

namespace Yinwyr.Core.Tests;

// Restoring saved history: the archive head is verified, and this device's right to open it is
// checked, before anything is fetched or decrypted.
public sealed class ArchiveRestoreTests
{
    private sealed class CountingTransport : ICloudArchiveTransport
    {
        private readonly Dictionary<string, byte[]> objects = [];
        public ArchiveManifestCommit? Head { get; set; }
        public int HeadFetches { get; private set; }
        public int ObjectFetches { get; private set; }

        public Task<bool> StageObjectAsync(byte[] accountId, byte[] objectId, ulong generation, byte[] ciphertext, byte[] digest, CancellationToken ct = default)
        {
            objects[Convert.ToHexString(objectId)] = ciphertext.ToArray();
            return Task.FromResult(true);
        }

        public Task<(bool Accepted, byte[]? WinningHeadDigest)> PublishManifestAsync(ArchiveManifestCommit commit, CancellationToken ct = default)
        {
            Head = ArchiveManifestCommit.Decode(commit.Encode());
            return Task.FromResult<(bool, byte[]?)>((true, Head.ComputeCommitDigest()));
        }

        public Task<byte[]?> FetchObjectAsync(byte[] accountId, byte[] objectId, CancellationToken ct = default)
        {
            ObjectFetches++;
            objects.TryGetValue(Convert.ToHexString(objectId), out byte[]? data);
            return Task.FromResult(data);
        }

        public Task<ArchiveManifestCommit?> FetchHeadAsync(byte[] accountId, CancellationToken ct = default)
        {
            HeadFetches++;
            return Task.FromResult(Head);
        }

        public Task<bool> RetireArchiveAsync(byte[] accountId, ulong newDeletionFloor, byte[] controlCoseBytes, CancellationToken ct = default) =>
            Task.FromResult(true);
    }

    // One device that enabled saved history and uploaded one batch.
    private sealed class Archive : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("yinwyr-restore-");
        private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
        public EncryptedVault Vault { get; }
        public ControlChainState Chain { get; }
        public CountingTransport Transport { get; } = new();
        public CloudSyncEngine Engine { get; }
        public ArchiveManifestCommit Head { get; private set; } = null!;
        public (int Head, int Object) Fetches => (Transport.HeadFetches, Transport.ObjectFetches);

        private Archive()
        {
            byte[] accountId = RandomNumberGenerator.GetBytes(32);
            var (recoveryPriv, recoveryPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (adminPriv, adminPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (mlsPriv, mlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (archivePriv, archivePub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            byte[] servicePub = RandomNumberGenerator.GetBytes(65);
            servicePub[0] = 0x04;
            byte[] deviceId = RandomNumberGenerator.GetBytes(16);
            var device = new DeviceIdentityRecord(deviceId, "Desktop", servicePub, mlsPub, archivePub, 1_700_000_000);
            byte[] genesis = ControlRecordCodec.SignGenesis(recoveryPriv, recoveryPub, accountId, adminPub, "noor", device, 1_700_000_000);
            Chain = ControlChainState.FromGenesis(genesis);
            var stored = new StoredAccountState(
                accountId, "noor", "Noor", deviceId, true,
                RandomNumberGenerator.GetBytes(32), servicePub, mlsPriv, mlsPub, archivePriv, archivePub,
                null, Chain.HeadDigest, 1, 0, 0, 1_700_000_000, false, false);
            Vault = EncryptedVault.OpenOrCreate(Path.Combine(directory.FullName, "vault.db"), key);
            Vault.SaveInitialAccount(stored, [genesis], Chain);
            Engine = new CloudSyncEngine(Vault, Transport);
            Engine.EnableSyncWithConsent(true, Chain, adminPriv, 1_700_000_010, out _);
        }

        public static async Task<Archive> CreateAsync()
        {
            var archive = new Archive();
            var empty = IdentityAndFreshnessTests.SignedProof(archive.Chain, 1_700_000_020, FreshnessEvaluator.EmptyArchiveDigest.ToArray());
            var (ok, error) = await archive.Engine.UploadBatchAsync(archive.Chain, empty, "saved history"u8.ToArray(), 1_700_000_020);
            Assert.True(ok, error);
            archive.Head = archive.Transport.Head!;
            return archive;
        }

        // Restores with a witness proof that confirms whatever head the service currently returns.
        public Task<byte[]> RestoreAsync()
        {
            var proof = IdentityAndFreshnessTests.SignedProof(Chain, 1_700_000_021, Transport.Head!.ComputeCommitDigest());
            return Engine.DownloadVerifiedHeadAsync(Chain, proof, 1_700_000_021);
        }

        public void Sql(string sql) => Vault.RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.ExecuteNonQuery();
        });

        public void Dispose()
        {
            Vault.Dispose();
            CryptographicOperations.ZeroMemory(key);
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task RestoreReturnsTheUploadedBatchAfterOneHeadAndOneObjectFetch()
    {
        using var archive = await Archive.CreateAsync();

        Assert.Equal("saved history"u8.ToArray(), await archive.RestoreAsync());
        Assert.Equal((1, 1), archive.Fetches);
    }

    [Fact]
    public async Task DeviceWithoutTheArchiveKeyAsksTheServiceForNothing()
    {
        using var archive = await Archive.CreateAsync();
        // A newly linked device: on the roster, but it never received the archive key.
        archive.Sql("DELETE FROM sync_state;");

        await Assert.ThrowsAsync<InvalidOperationException>(archive.RestoreAsync);
        Assert.Equal((0, 0), archive.Fetches);
    }

    [Fact]
    public async Task KeyFromAnotherGenerationAsksTheServiceForNothing()
    {
        using var archive = await Archive.CreateAsync();
        // This device still holds a key, but for a generation the signed policy no longer names.
        archive.Sql("UPDATE sync_state SET current_generation = current_generation + 1;");

        await Assert.ThrowsAsync<CryptographicException>(archive.RestoreAsync);
        Assert.Equal((0, 0), archive.Fetches);
    }

    [Fact]
    public async Task HeadThatDoesNotContinueWhatThisDeviceSawIsRefusedBeforeItsObjectIsFetched()
    {
        using var archive = await Archive.CreateAsync();
        archive.Sql("UPDATE sync_state SET head_digest = randomblob(48), writer_sequence = 7;");

        await Assert.ThrowsAsync<CryptographicException>(archive.RestoreAsync);
        Assert.Equal((1, 0), archive.Fetches);
    }

    [Fact]
    public async Task HeadWrittenByADeviceOffTheRosterIsRefusedBeforeItsObjectIsFetched()
    {
        using var archive = await Archive.CreateAsync();
        // The witness confirms this head, but no device on the current roster signed it.
        archive.Transport.Head = archive.Head with { WriterDeviceId = RandomNumberGenerator.GetBytes(16) };

        await Assert.ThrowsAsync<CryptographicException>(archive.RestoreAsync);
        Assert.Equal((1, 0), archive.Fetches);
    }

    [Fact]
    public async Task WrongArchiveKeyIsAnOrdinaryRejection()
    {
        using var archive = await Archive.CreateAsync();
        archive.Sql("UPDATE sync_state SET history_key = randomblob(32);");

        // Callers treat CryptographicException as "this input was refused". Any other type would escape them.
        await Assert.ThrowsAsync<CryptographicException>(archive.RestoreAsync);

        byte[] wrapped = CloudArchiveCrypto.WrapDataKey(new byte[32], RandomNumberGenerator.GetBytes(32));
        Assert.Throws<CryptographicException>(() => CloudArchiveCrypto.UnwrapDataKey(RandomNumberGenerator.GetBytes(32), wrapped));
    }
}
