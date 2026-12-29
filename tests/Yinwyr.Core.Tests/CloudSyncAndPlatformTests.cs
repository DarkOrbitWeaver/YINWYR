using System.Collections.Concurrent;
using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Sync;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class CloudSyncAndPlatformTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private sealed class FakeArchiveTransport : ICloudArchiveTransport
    {
        private readonly ConcurrentDictionary<string, byte[]> objects = new();
        private ulong deletionFloor;
        private byte[]? currentHead;
        public ArchiveManifestCommit? Head { get; set; }

        public Task<bool> StageObjectAsync(byte[] accountId, byte[] objectId, ulong generation, byte[] ciphertext, byte[] digest, CancellationToken ct = default)
        {
            if (generation <= deletionFloor) return Task.FromResult(false);
            objects[Convert.ToHexString(objectId)] = ciphertext.ToArray();
            return Task.FromResult(true);
        }

        public Task<(bool Accepted, byte[]? WinningHeadDigest)> PublishManifestAsync(ArchiveManifestCommit commit, CancellationToken ct = default)
        {
            if (commit.Generation <= deletionFloor) return Task.FromResult<(bool, byte[]?)>((false, currentHead));
            if (currentHead is null && commit.ParentDigest.Length != 0) return Task.FromResult<(bool, byte[]?)>((false, currentHead));
            if (currentHead is not null && !currentHead.AsSpan().SequenceEqual(commit.ParentDigest))
                return Task.FromResult<(bool, byte[]?)>((false, currentHead));

            Head = ArchiveManifestCommit.Decode(commit.Encode());
            currentHead = Head.ComputeCommitDigest();
            return Task.FromResult<(bool, byte[]?)>((true, currentHead));
        }

        public Task<byte[]?> FetchObjectAsync(byte[] accountId, byte[] objectId, CancellationToken ct = default)
        {
            objects.TryGetValue(Convert.ToHexString(objectId), out byte[]? data);
            return Task.FromResult(data);
        }

        public Task<ArchiveManifestCommit?> FetchHeadAsync(byte[] accountId, CancellationToken ct = default) =>
            Task.FromResult(Head);

        public bool Offline { get; set; }

        public Task<bool> RetireArchiveAsync(byte[] accountId, ulong newDeletionFloor, byte[] controlCoseBytes, CancellationToken ct = default)
        {
            if (Offline) return Task.FromResult(false);
            deletionFloor = Math.Max(deletionFloor, newDeletionFloor);
            objects.Clear();
            currentHead = null;
            Head = null;
            return Task.FromResult(true);
        }
    }

    [Fact]
    public async Task CloudSync_ChunkCrypto_Consent_DeletionFloor_And_PreservedLocalChats()
    {
        // Chunk AEAD + RFC 3394 AES-KW round-trip and AAD binding
        byte[] hwk = CloudArchiveCrypto.GenerateHistoryWrappingKey();
        byte[] acctId = RandomNumberGenerator.GetBytes(32);
        byte[] objId = RandomNumberGenerator.GetBytes(16);
        var (ct, wdk, nonce, _) = CloudArchiveCrypto.SealChunk(hwk, acctId, 1, objId, 0, 1, "archive-batch-plaintext"u8);
        byte[] pt = CloudArchiveCrypto.OpenChunk(hwk, acctId, 1, objId, 0, 1, wdk, nonce, ct);
        Assert.Equal("archive-batch-plaintext"u8.ToArray(), pt);
        Assert.ThrowsAny<CryptographicException>(() => CloudArchiveCrypto.OpenChunk(hwk, acctId, 2, objId, 0, 1, wdk, nonce, ct));

        string dir = Path.Combine(Path.GetTempPath(), "yinwyr-sync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        string dbPath = Path.Combine(dir, EncryptedVault.GenerateRandomVaultFileName());
        byte[] dbKey = RandomNumberGenerator.GetBytes(32);

        try
        {
            var (recPriv, recPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (adminPriv, adminPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (mlsPriv, mlsPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            var (archPriv, archPub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
            byte[] svcPub = RandomNumberGenerator.GetBytes(65);
            svcPub[0] = 0x04;
            byte[] devId = RandomNumberGenerator.GetBytes(16);
            var dev = new DeviceIdentityRecord(devId, "Desktop", svcPub, mlsPub, archPub, 1_700_000_000);
            byte[] genesis = ControlRecordCodec.SignGenesis(recPriv, recPub, acctId, adminPub, "noor", dev, 1_700_000_000);
            var chain = ControlChainState.FromGenesis(genesis);
            var stored = new StoredAccountState(
                acctId, "noor", "Noor", devId, true,
                RandomNumberGenerator.GetBytes(32), svcPub, mlsPriv, mlsPub, archPriv, archPub,
                null, chain.HeadDigest, 1, 0, 0, 1_700_000_000, false, false);

            using var vault = EncryptedVault.OpenOrCreate(dbPath, dbKey);
            vault.SaveInitialAccount(stored, [genesis], chain);
            vault.EnsureConversation(new StoredConversation("c1", RandomNumberGenerator.GetBytes(32), RandomNumberGenerator.GetBytes(32), false, false, false, 1_700_000_001));
            vault.SaveDraft("c1", "keep my local conversation", 1_700_000_002);

            var transport = new FakeArchiveTransport();
            var sync = new CloudSyncEngine(vault, transport);

            // Must refuse without explicit consent
            Assert.Throws<InvalidOperationException>(() =>
                sync.EnableSyncWithConsent(false, chain, adminPriv, 1_700_000_010, out _));

            var syncState = sync.EnableSyncWithConsent(true, chain, adminPriv, 1_700_000_010, out _);
            Assert.True(syncState.Enabled);
            Assert.Equal(1UL, syncState.CurrentGeneration);

            var controlOnly = IdentityAndFreshnessTests.SignedProof(chain, 1_700_000_020);
            Assert.False((await sync.UploadBatchAsync(chain, controlOnly, "batch-1"u8.ToArray(), 1_700_000_020)).Success);
            Assert.Null(transport.Head);
            var fresh = IdentityAndFreshnessTests.SignedProof(chain, 1_700_000_020, FreshnessEvaluator.EmptyArchiveDigest.ToArray());
            var (ok, err) = await sync.UploadBatchAsync(chain, fresh, "batch-1"u8.ToArray(), 1_700_000_020);
            Assert.True(ok, err);

            var head = transport.Head!;
            var confirmed = IdentityAndFreshnessTests.SignedProof(chain, 1_700_000_021, head.ComputeCommitDigest());
            Assert.Equal("batch-1"u8.ToArray(), await sync.DownloadVerifiedHeadAsync(chain, confirmed, 1_700_000_021));
            await Assert.ThrowsAsync<CryptographicException>(() => sync.DownloadVerifiedHeadAsync(chain, fresh, 1_700_000_021));
            transport.Head = head with { WriterSignature = new byte[2420] };
            var forged = IdentityAndFreshnessTests.SignedProof(chain, 1_700_000_022, transport.Head.ComputeCommitDigest());
            await Assert.ThrowsAsync<CryptographicException>(() => sync.DownloadVerifiedHeadAsync(chain, forged, 1_700_000_022));
            transport.Head = head;
            Assert.True((await sync.UploadBatchAsync(chain, confirmed, "batch-2"u8.ToArray(), 1_700_000_023)).Success);
            Assert.Equal(head.ComputeCommitDigest(), transport.Head!.ParentDigest);

            // Delete cloud saved data: wipes archive keys, advances floor, preserves local chats/drafts
            transport.Offline = true;
            await Assert.ThrowsAsync<IOException>(() => sync.DeleteCloudSavedDataAsync(chain, adminPriv, 1_700_000_030));
            var restarted = new CloudSyncEngine(vault, transport);
            Assert.False(await restarted.RetryRetirementAsync());
            Assert.Throws<InvalidOperationException>(() => restarted.EnableSyncWithConsent(true, chain, adminPriv, 1_700_000_031, out _));
            transport.Offline = false;
            Assert.True(await restarted.RetryRetirementAsync());
            var afterDel = sync.LoadSyncState(acctId)!;
            Assert.False(afterDel.Enabled);
            Assert.Null(afterDel.HistoryWrappingKey);
            Assert.Equal(2UL, afterDel.DeletionFloor);

            // Re-enable starts at generation 3 (cannot reuse generation 1) and local conversation stays intact
            var reenabled = sync.EnableSyncWithConsent(true, chain, adminPriv, 1_700_000_040, out _);
            Assert.Equal(3UL, reenabled.CurrentGeneration);
            Assert.Single(vault.BuildWorkspaceSnapshot(false, false).Conversations);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void PlatformQualification_And_CompileTimeAccountGates_StayFailClosed()
    {
        // In Release, the owner explicitly enabled the beta capability flags.
#if DEBUG
        // Other fixtures enable the override process-wide, so establish the
        // fail-closed default here instead of assuming ambient state, then restore.
        AccountAvailability.SetDebugOverride(false);
        try
        {
            Assert.False(AccountAvailability.CanSignIn);
            Assert.False(AccountAvailability.CanCreateAccount);
            Assert.False(AccountAvailability.CanSendMessages);
            Assert.False(AccountAvailability.CanInviteContacts);
            Assert.False(AccountAvailability.CanSyncHistory);
        }
        finally { AccountAvailability.SetDebugOverride(true); }
#else
        Assert.True(AccountAvailability.CanSignIn);
        Assert.True(AccountAvailability.CanCreateAccount);
        Assert.True(AccountAvailability.CanSendMessages);
        Assert.True(AccountAvailability.CanInviteContacts);
        Assert.False(AccountAvailability.CanSyncHistory);
#endif

        var protector = new ExternalSecretVaultKeyProtector(_ => throw new InvalidOperationException());
        var report = protector.ProbeQualification();
        output.WriteLine(report.DiagnosticSummary);
        Assert.Equal(KeyProtectionKind.ExternalSecret, report.ProtectionKind);
        Assert.False(report.IsHardwareKeyCustodyReady);
        Assert.False(report.CanProtectKeys);
        Assert.False(new PlatformQualificationReport(KeyProtectionKind.ExternalSecretAndHardware,
            false, false, "Test", true).CanProtectKeys);
        Assert.False(new PlatformQualificationReport(KeyProtectionKind.ExternalSecretAndHardware,
            true, true, "Test").CanProtectKeys);
        Assert.False(new PlatformQualificationReport(KeyProtectionKind.AndroidStrongBoxKeystore,
            true, true, "Test").CanProtectKeys);
    }
}
