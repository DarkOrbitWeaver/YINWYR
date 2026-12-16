using System.Buffers.Binary;
using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Mls;

public static class TranscriptHashes
{
    public static (byte[] Confirmed, byte[] Interim) Advance(
        MlsCipherSuite suite,
        ReadOnlySpan<byte> interimBefore,
        AuthenticatedContent commitContent)
    {
        byte[] input = commitContent.EncodeConfirmedTranscriptInput();
        byte[] confirmedBuf = new byte[interimBefore.Length + input.Length];
        interimBefore.CopyTo(confirmedBuf);
        input.CopyTo(confirmedBuf.AsSpan(interimBefore.Length));
        byte[] confirmedAfter = suite.Hash(confirmedBuf);

        byte[] tag = commitContent.Auth.ConfirmationTag ?? throw new InvalidDataException("Commit missing confirmation tag.");
        using var interimWriter = new TlsWriter(confirmedAfter.Length + tag.Length + 4);
        interimWriter.WriteBytes(confirmedAfter);
        interimWriter.WriteVector(tag);
        byte[] interimAfter = suite.Hash(interimWriter.WrittenSpan);
        return (confirmedAfter, interimAfter);
    }

    public static byte[] ComputeInterim(
        MlsCipherSuite suite,
        ReadOnlySpan<byte> confirmedHash,
        ReadOnlySpan<byte> confirmationTag)
    {
        using var writer = new TlsWriter(confirmedHash.Length + confirmationTag.Length + 4);
        writer.WriteBytes(confirmedHash);
        writer.WriteVector(confirmationTag);
        return suite.Hash(writer.WrittenSpan);
    }
}

public static class PskDerivation
{
    public static byte[] ComputePskSecret(MlsCipherSuite suite, IReadOnlyList<(PskId Id, byte[] Psk)> psks)
    {
        int nh = suite.HashSize;
        byte[] pskSecret = new byte[nh]; // 0^Nh
        if (psks.Count == 0)
            return pskSecret;

        byte[] zeroSalt = new byte[nh];
        for (ushort i = 0; i < psks.Count; i++)
        {
            var (id, psk) = psks[i];
            byte[] extracted = suite.HkdfExtract(zeroSalt, psk);
            try
            {
                using var labelWriter = new TlsWriter(128);
                id.WriteTo(labelWriter);
                labelWriter.WriteUint16(i);
                labelWriter.WriteUint16(checked((ushort)psks.Count));

                byte[] derived = suite.ExpandWithLabel(extracted, "derived psk", labelWriter.WrittenSpan, nh);
                try
                {
                    byte[] next = suite.HkdfExtract(derived, pskSecret);
                    CryptographicOperations.ZeroMemory(pskSecret);
                    pskSecret = next;
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(derived);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(extracted);
            }
        }
        return pskSecret;
    }
}

public sealed class MlsEpochSecrets : IDisposable
{
    private readonly MlsCipherSuite suite;
    private readonly byte[] joinerSecret;
    private readonly byte[] memberSecret;
    private readonly byte[] epochSecret;
    private bool disposed;

    public byte[] WelcomeSecret { get; }
    public byte[] SenderDataSecret { get; }
    public byte[] EncryptionSecret { get; }
    public byte[] ExporterSecret { get; }
    public byte[] ExternalSecret { get; }
    public byte[] ConfirmationKey { get; }
    public byte[] MembershipKey { get; }
    public byte[] ResumptionPsk { get; }
    public byte[] EpochAuthenticator { get; }
    public byte[] InitSecret { get; }

    private MlsEpochSecrets(MlsCipherSuite suite, byte[] joinerSecret, byte[] memberSecret, byte[] epochSecret)
    {
        this.suite = suite;
        this.joinerSecret = joinerSecret;
        this.memberSecret = memberSecret;
        this.epochSecret = epochSecret;

        WelcomeSecret = suite.DeriveSecret(memberSecret, "welcome");
        SenderDataSecret = suite.DeriveSecret(epochSecret, "sender data");
        EncryptionSecret = suite.DeriveSecret(epochSecret, "encryption");
        ExporterSecret = suite.DeriveSecret(epochSecret, "exporter");
        ExternalSecret = suite.DeriveSecret(epochSecret, "external");
        ConfirmationKey = suite.DeriveSecret(epochSecret, "confirm");
        MembershipKey = suite.DeriveSecret(epochSecret, "membership");
        ResumptionPsk = suite.DeriveSecret(epochSecret, "resumption");
        EpochAuthenticator = suite.DeriveSecret(epochSecret, "authentication");
        InitSecret = suite.DeriveSecret(epochSecret, "init");
    }

    public static MlsEpochSecrets DeriveFromCommit(
        MlsCipherSuite suite,
        ReadOnlySpan<byte> previousInitSecret,
        ReadOnlySpan<byte> commitSecret,
        ReadOnlySpan<byte> pskSecret,
        ReadOnlySpan<byte> groupContextBytes)
    {
        byte[] extracted = suite.HkdfExtract(previousInitSecret, commitSecret);
        byte[] joiner;
        try
        {
            joiner = suite.ExpandWithLabel(extracted, "joiner", groupContextBytes, suite.HashSize);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(extracted);
        }

        return DeriveFromJoiner(suite, joiner, pskSecret, groupContextBytes);
    }

    public static MlsEpochSecrets DeriveFromJoiner(
        MlsCipherSuite suite,
        ReadOnlySpan<byte> joinerSecret,
        ReadOnlySpan<byte> pskSecret,
        ReadOnlySpan<byte> groupContextBytes)
    {
        byte[] joinerCopy = joinerSecret.ToArray();
        byte[] member = suite.HkdfExtract(joinerCopy, pskSecret);
        byte[] epoch = suite.ExpandWithLabel(member, "epoch", groupContextBytes, suite.HashSize);
        return new MlsEpochSecrets(suite, joinerCopy, member, epoch);
    }

    public static (byte[] Key, byte[] Nonce) WelcomeKeyAndNonce(MlsCipherSuite suite, ReadOnlySpan<byte> welcomeSecret)
    {
        byte[] key = suite.ExpandWithLabel(welcomeSecret, "key", [], suite.AeadKeySize);
        byte[] nonce = suite.ExpandWithLabel(welcomeSecret, "nonce", [], suite.AeadNonceSize);
        return (key, nonce);
    }

    public byte[] CloneJoinerSecret()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return joinerSecret.ToArray();
    }

    public byte[] ComputeConfirmationTag(ReadOnlySpan<byte> confirmedTranscriptHash)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return suite.Hmac(ConfirmationKey, confirmedTranscriptHash);
    }

    public bool VerifyConfirmationTag(ReadOnlySpan<byte> confirmedTranscriptHash, ReadOnlySpan<byte> tag)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        byte[] expected = suite.Hmac(ConfirmationKey, confirmedTranscriptHash);
        return CryptographicOperations.FixedTimeEquals(expected, tag);
    }

    public byte[] ComputeMembershipTag(ReadOnlySpan<byte> encodedTbm)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return suite.Hmac(MembershipKey, encodedTbm);
    }

    public bool VerifyMembershipTag(ReadOnlySpan<byte> encodedTbm, ReadOnlySpan<byte> tag)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        byte[] expected = suite.Hmac(MembershipKey, encodedTbm);
        return CryptographicOperations.FixedTimeEquals(expected, tag);
    }

    public byte[] Export(ReadOnlySpan<byte> label, ReadOnlySpan<byte> context, int length)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        byte[] derived = suite.ExpandWithLabel(ExporterSecret, System.Text.Encoding.UTF8.GetString(label), [], suite.HashSize);
        try
        {
            return suite.ExpandWithLabel(derived, "exported", suite.Hash(context), length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(derived);
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        CryptographicOperations.ZeroMemory(joinerSecret);
        CryptographicOperations.ZeroMemory(memberSecret);
        CryptographicOperations.ZeroMemory(epochSecret);
        CryptographicOperations.ZeroMemory(WelcomeSecret);
        CryptographicOperations.ZeroMemory(SenderDataSecret);
        CryptographicOperations.ZeroMemory(EncryptionSecret);
        CryptographicOperations.ZeroMemory(ExporterSecret);
        CryptographicOperations.ZeroMemory(ExternalSecret);
        CryptographicOperations.ZeroMemory(ConfirmationKey);
        CryptographicOperations.ZeroMemory(MembershipKey);
        CryptographicOperations.ZeroMemory(ResumptionPsk);
        CryptographicOperations.ZeroMemory(EpochAuthenticator);
        CryptographicOperations.ZeroMemory(InitSecret);
        disposed = true;
    }
}

internal enum MlsRatchetFailureKind
{
    None = 0,
    ReplayOrConsumed = 1,
    GenerationExhausted = 2,
    ForwardSkipExceeded = 3,
    SkippedKeyBudgetExhausted = 4
}

public sealed class LeafRatchetChain : IDisposable
{
    public const int MaxForwardSkip = 128;
    public const int MaxSkippedKeys = 512;

    private readonly MlsCipherSuite suite;
    private byte[] chainSecret;
    private uint nextGeneration;
    private readonly Dictionary<uint, (byte[] Key, byte[] Nonce)> skipped = new();
    private bool disposed;

    public uint NextGeneration => nextGeneration;
    public int SkippedCount => skipped.Count;

    public LeafRatchetChain(MlsCipherSuite suite, byte[] initialSecret, uint nextGeneration = 0)
    {
        this.suite = suite;
        chainSecret = initialSecret;
        this.nextGeneration = nextGeneration;
    }

    public (uint Generation, byte[] Key, byte[] Nonce) NextSenderKey()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (nextGeneration == uint.MaxValue)
            throw new CryptographicException("MLS generation exhausted; advance the epoch.");
        uint gen = nextGeneration;
        byte[] key = suite.DeriveTreeSecret(chainSecret, "key", gen, suite.AeadKeySize);
        byte[] nonce = suite.DeriveTreeSecret(chainSecret, "nonce", gen, suite.AeadNonceSize);
        AdvanceChain();
        return (gen, key, nonce);
    }

    public (byte[] Key, byte[] Nonce) ConsumeReceiverKey(uint generation) =>
        ConsumeReceiverKey(generation, MaxSkippedKeys);

    internal (byte[] Key, byte[] Nonce) ConsumeReceiverKey(uint generation, int skippedKeyBudget)
    {
        if (!TryConsumeReceiverKey(generation, skippedKeyBudget, out byte[] key, out byte[] nonce,
                out _, out _, out _, out _, out string? error))
            throw new CryptographicException(error);
        return (key, nonce);
    }

    internal bool TryConsumeReceiverKey(
        uint generation,
        int skippedKeyBudget,
        out byte[] key,
        out byte[] nonce,
        out bool consumedSavedKey,
        out uint skippedFrom,
        out uint skippedCount,
        out MlsRatchetFailureKind failure,
        out string? errorMessage)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        key = [];
        nonce = [];
        consumedSavedKey = false;
        skippedFrom = nextGeneration;
        skippedCount = 0;
        failure = MlsRatchetFailureKind.None;
        errorMessage = null;

        if (skipped.Remove(generation, out var cached))
        {
            key = cached.Key;
            nonce = cached.Nonce;
            consumedSavedKey = true;
            return true;
        }

        if (generation < nextGeneration)
        {
            failure = MlsRatchetFailureKind.ReplayOrConsumed;
            errorMessage = $"Replayed or already consumed MLS generation {generation}.";
            return false;
        }

        if (generation == uint.MaxValue)
        {
            failure = MlsRatchetFailureKind.GenerationExhausted;
            errorMessage = "MLS generation exhausted; advance the epoch.";
            return false;
        }

        uint gap = generation - nextGeneration;
        if (gap > MaxForwardSkip)
        {
            failure = MlsRatchetFailureKind.ForwardSkipExceeded;
            errorMessage = $"MLS generation jump {gap} exceeds forward skip limit.";
            return false;
        }

        if (gap > 0 && (long)skipped.Count + gap > skippedKeyBudget)
        {
            failure = MlsRatchetFailureKind.SkippedKeyBudgetExhausted;
            errorMessage = "MLS skipped-key budget exhausted.";
            return false;
        }

        skippedCount = gap;
        while (nextGeneration < generation)
        {
            uint g = nextGeneration;
            byte[] k = suite.DeriveTreeSecret(chainSecret, "key", g, suite.AeadKeySize);
            byte[] n = suite.DeriveTreeSecret(chainSecret, "nonce", g, suite.AeadNonceSize);
            skipped[g] = (k, n);
            AdvanceChain();
        }

        key = suite.DeriveTreeSecret(chainSecret, "key", generation, suite.AeadKeySize);
        nonce = suite.DeriveTreeSecret(chainSecret, "nonce", generation, suite.AeadNonceSize);
        AdvanceChain();
        return true;
    }

    internal LeafRatchetChain Clone()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var (secret, generation, skippedCopy) = ExportState();
        var clone = new LeafRatchetChain(suite, secret.ToArray(), generation);
        try
        {
            foreach (var (index, (key, nonce)) in skippedCopy)
                clone.ImportSkipped(index, key.ToArray(), nonce.ToArray());
            return clone;
        }
        catch
        {
            clone.Dispose();
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            foreach (var (_, (key, nonce)) in skippedCopy)
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(nonce);
            }
        }
    }


    internal (byte[] ChainSecret, uint NextGeneration, KeyValuePair<uint, (byte[] Key, byte[] Nonce)>[] Skipped) ExportState()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var skippedCopy = skipped
            .Select(kv => new KeyValuePair<uint, (byte[], byte[])>(kv.Key, (kv.Value.Key.ToArray(), kv.Value.Nonce.ToArray())))
            .ToArray();
        return (chainSecret.ToArray(), nextGeneration, skippedCopy);
    }

    internal void ImportSkipped(uint generation, byte[] key, byte[] nonce)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (generation >= nextGeneration || key.Length != suite.AeadKeySize || nonce.Length != suite.AeadNonceSize ||
            skipped.Count >= MaxSkippedKeys || !skipped.TryAdd(generation, (key, nonce)))
            throw new InvalidDataException("Invalid persisted MLS skipped key.");
    }

    private void AdvanceChain()
    {
        byte[] next = suite.DeriveTreeSecret(chainSecret, "secret", nextGeneration, suite.HashSize);
        CryptographicOperations.ZeroMemory(chainSecret);
        chainSecret = next;
        nextGeneration = checked(nextGeneration + 1);
    }

    public void Dispose()
    {
        if (disposed) return;
        CryptographicOperations.ZeroMemory(chainSecret);
        foreach (var (_, (k, n)) in skipped)
        {
            CryptographicOperations.ZeroMemory(k);
            CryptographicOperations.ZeroMemory(n);
        }
        skipped.Clear();
        disposed = true;
    }
}

public sealed class SecretTree : IDisposable
{
    private readonly MlsCipherSuite suite;
    private readonly Dictionary<uint, (LeafRatchetChain Handshake, LeafRatchetChain Application)> chains = new();
    private bool disposed;

    public int LeafCount { get; }

    public SecretTree(MlsCipherSuite suite, int leafCount, ReadOnlySpan<byte> encryptionSecret)
    {
        this.suite = suite;
        LeafCount = TreeMath.PowerOfTwoLeaves(leafCount);

        byte[][] nodeSecrets = new byte[TreeMath.NodeCount(LeafCount)][];
        int root = TreeMath.Root(LeafCount);
        nodeSecrets[root] = encryptionSecret.ToArray();

        try
        {
            DeriveRecursive(root, nodeSecrets);
            for (int i = 0; i < LeafCount; i++)
            {
                byte[] leafSecret = nodeSecrets[TreeMath.LeafToNode(i)];
                var hs = new LeafRatchetChain(suite, suite.DeriveSecret(leafSecret, "handshake"));
                var app = new LeafRatchetChain(suite, suite.DeriveSecret(leafSecret, "application"));
                chains[(uint)i] = (hs, app);
            }
        }
        finally
        {
            foreach (byte[]? s in nodeSecrets)
            {
                if (s is not null)
                    CryptographicOperations.ZeroMemory(s);
            }
        }
    }

    private SecretTree(MlsCipherSuite suite, int leafCount, Dictionary<uint, (LeafRatchetChain, LeafRatchetChain)> chains)
    {
        this.suite = suite;
        LeafCount = leafCount;
        this.chains = chains;
    }

    private void DeriveRecursive(int node, byte[][] nodeSecrets)
    {
        if (TreeMath.IsLeaf(node))
            return;

        byte[] parentSecret = nodeSecrets[node];
        int left = TreeMath.Left(node)!.Value;
        int right = TreeMath.Right(node)!.Value;
        nodeSecrets[left] = suite.ExpandWithLabel(parentSecret, "tree", "left"u8, suite.HashSize);
        nodeSecrets[right] = suite.ExpandWithLabel(parentSecret, "tree", "right"u8, suite.HashSize);
        DeriveRecursive(left, nodeSecrets);
        DeriveRecursive(right, nodeSecrets);
    }

    public LeafRatchetChain GetChain(uint leafIndex, ContentType contentType)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!chains.TryGetValue(leafIndex, out var pair))
            throw new InvalidDataException($"Leaf {leafIndex} does not exist in SecretTree.");

        return contentType == ContentType.Application ? pair.Application : pair.Handshake;
    }

    internal void ReplaceChain(uint leafIndex, ContentType contentType, LeafRatchetChain expected, LeafRatchetChain replacement)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!chains.TryGetValue(leafIndex, out var pair))
            throw new InvalidDataException($"Leaf {leafIndex} does not exist in SecretTree.");

        LeafRatchetChain current = contentType == ContentType.Application ? pair.Application : pair.Handshake;
        if (!ReferenceEquals(current, expected))
            throw new InvalidOperationException("MLS receiver ratchet changed during message processing.");

        chains[leafIndex] = contentType == ContentType.Application
            ? (pair.Handshake, replacement)
            : (replacement, pair.Application);
        current.Dispose();
    }

    public int TotalSkippedKeys
    {
        get
        {
            int total = 0;
            foreach (var (_, (hs, app)) in chains)
                total += hs.SkippedCount + app.SkippedCount;
            return total;
        }
    }

    public byte[] SerializeState()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var w = new TlsWriter(1024);
        w.WriteUint32((uint)LeafCount);
        w.WriteUint32((uint)chains.Count);
        foreach (var (leaf, (hs, app)) in chains)
        {
            w.WriteUint32(leaf);
            WriteChain(w, hs);
            WriteChain(w, app);
        }
        return w.ToArray();
    }

    public static SecretTree DeserializeState(MlsCipherSuite suite, ReadOnlySpan<byte> bytes)
    {
        var r = new TlsReader(bytes);
        uint leafCount = r.ReadUint32();
        uint chainCount = r.ReadUint32();
        int minimumLeafBytes = 4 + 2 * (1 + suite.HashSize + 8);
        if (leafCount == 0 || (leafCount & (leafCount - 1)) != 0 ||
            chainCount != leafCount || chainCount > r.Remaining / minimumLeafBytes)
            throw new InvalidDataException("Invalid persisted MLS secret tree dimensions.");

        var dict = new Dictionary<uint, (LeafRatchetChain, LeafRatchetChain)>((int)chainCount);
        int budget = LeafRatchetChain.MaxSkippedKeys;
        try
        {
            for (int i = 0; i < chainCount; i++)
            {
                uint leaf = r.ReadUint32();
                if (leaf >= leafCount || dict.ContainsKey(leaf))
                    throw new InvalidDataException("Invalid persisted MLS secret tree leaf.");
                var hs = ReadChain(suite, ref r, ref budget);
                try
                {
                    var app = ReadChain(suite, ref r, ref budget);
                    dict.Add(leaf, (hs, app));
                }
                catch
                {
                    hs.Dispose();
                    throw;
                }
            }
            r.EnsureConsumed();
            return new SecretTree(suite, (int)leafCount, dict);
        }
        catch
        {
            foreach (var (hs, app) in dict.Values)
            {
                hs.Dispose();
                app.Dispose();
            }
            throw;
        }
    }

    internal static void WriteChain(TlsWriter w, LeafRatchetChain chain)
    {
        var (secret, nextGen, skipped) = chain.ExportState();
        try
        {
            w.WriteVector(secret);
            w.WriteUint32(nextGen);
            w.WriteUint32((uint)skipped.Length);
            foreach (var (gen, (k, n)) in skipped)
            {
                w.WriteUint32(gen);
                w.WriteVector(k);
                w.WriteVector(n);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
            foreach (var (_, (k, n)) in skipped)
            {
                CryptographicOperations.ZeroMemory(k);
                CryptographicOperations.ZeroMemory(n);
            }
        }
    }

    internal static LeafRatchetChain ReadChain(MlsCipherSuite suite, ref TlsReader r, ref int budget)
    {
        var secret = r.ReadVector(suite.HashSize);
        uint nextGen = r.ReadUint32();
        uint skippedCount = r.ReadUint32();
        if (secret.Length != suite.HashSize || budget < 0 || skippedCount > (uint)budget)
            throw new InvalidDataException("Invalid persisted MLS ratchet state.");
        var chain = new LeafRatchetChain(suite, secret.ToArray(), nextGen);
        try
        {
            for (int i = 0; i < skippedCount; i++)
            {
                uint gen = r.ReadUint32();
                var key = r.ReadVector(suite.AeadKeySize);
                var nonce = r.ReadVector(suite.AeadNonceSize);
                if (key.Length != suite.AeadKeySize || nonce.Length != suite.AeadNonceSize)
                    throw new InvalidDataException("Invalid persisted MLS skipped key size.");
                byte[] k = key.ToArray(), n = nonce.ToArray();
                try { chain.ImportSkipped(gen, k, n); }
                catch
                {
                    CryptographicOperations.ZeroMemory(k);
                    CryptographicOperations.ZeroMemory(n);
                    throw;
                }
            }
            budget -= (int)skippedCount;
            return chain;
        }
        catch
        {
            chain.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        foreach (var (_, (hs, app)) in chains)
        {
            hs.Dispose();
            app.Dispose();
        }
        chains.Clear();
        disposed = true;
    }
}
