using System.Buffers.Binary;
using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Mls;

public enum MlsSecurityPolicy
{
    StrictProduction = 0,
    RfcVectorConformance = 1
}

public sealed class MlsKeyPackageBundle : IDisposable
{
    private byte[] initPrivateKey;
    private byte[] encryptionPrivateKey;
    private byte[] signaturePrivateKey;
    private bool disposed;

    public MlsKeyPackage KeyPackage { get; }
    public byte[] Reference { get; }

    public ReadOnlySpan<byte> InitPrivateKey
    {
        get { ObjectDisposedException.ThrowIf(disposed, this); return initPrivateKey; }
    }

    public ReadOnlySpan<byte> EncryptionPrivateKey
    {
        get { ObjectDisposedException.ThrowIf(disposed, this); return encryptionPrivateKey; }
    }

    public ReadOnlySpan<byte> SignaturePrivateKey
    {
        get { ObjectDisposedException.ThrowIf(disposed, this); return signaturePrivateKey; }
    }

    public MlsKeyPackageBundle(
        MlsKeyPackage keyPackage,
        byte[] reference,
        byte[] initPrivateKey,
        byte[] encryptionPrivateKey,
        byte[] signaturePrivateKey)
    {
        KeyPackage = keyPackage;
        Reference = reference;
        this.initPrivateKey = initPrivateKey;
        this.encryptionPrivateKey = encryptionPrivateKey;
        this.signaturePrivateKey = signaturePrivateKey;
    }

    public void Dispose()
    {
        if (disposed) return;
        CryptographicOperations.ZeroMemory(initPrivateKey);
        CryptographicOperations.ZeroMemory(encryptionPrivateKey);
        CryptographicOperations.ZeroMemory(signaturePrivateKey);
        disposed = true;
    }
}

public sealed class MlsCommitResult : IDisposable
{
    public byte[] CommitPrivateMessageBytes { get; }
    public byte[] CommitPublicMessageBytes { get; }
    public byte[]? WelcomeBytes { get; }
    public MlsGroupSession NextSession { get; }

    public MlsCommitResult(
        byte[] commitPrivateMessageBytes,
        byte[] commitPublicMessageBytes,
        byte[]? welcomeBytes,
        MlsGroupSession nextSession)
    {
        CommitPrivateMessageBytes = commitPrivateMessageBytes;
        CommitPublicMessageBytes = commitPublicMessageBytes;
        WelcomeBytes = welcomeBytes;
        NextSession = nextSession;
    }

    public void Dispose() => NextSession.Dispose();
}

public sealed partial class MlsGroupSession : IDisposable
{
    private readonly MlsCipherSuite suite;
    private readonly MlsSecurityPolicy policy;
    private readonly Dictionary<int, byte[]> nodePrivateKeys;
    private readonly Dictionary<string, (uint SenderLeaf, Proposal Proposal)> pendingProposals;
    private readonly Dictionary<ulong, byte[]> resumptionPsks;
    private byte[] leafSignaturePrivateKey;
    private byte[] initSecret;
    private byte[] interimTranscriptHash;
    private readonly SecretTree secretTree;
    private readonly byte[] senderDataSecret;
    private readonly byte[] confirmationKey;
    private readonly byte[] membershipKey;
    private readonly byte[] exporterSecret;
    private readonly byte[] resumptionPsk;
    private readonly byte[] epochAuthenticator;
    private bool disposed;

    public MlsCipherSuite Suite => suite;
    public MlsSecurityPolicy Policy => policy;
    public MlsGroupContext GroupContext { get; private set; }
    public RatchetTree Tree { get; }
    public uint OwnLeafIndex { get; }
    public byte[] EpochAuthenticator => epochAuthenticator.ToArray();
    public byte[] InterimTranscriptHash => interimTranscriptHash.ToArray();

    private MlsGroupSession(
        MlsCipherSuite suite,
        MlsSecurityPolicy policy,
        MlsGroupContext groupContext,
        RatchetTree tree,
        uint ownLeafIndex,
        byte[] leafSignaturePrivateKey,
        Dictionary<int, byte[]> nodePrivateKeys,
        byte[] initSecret,
        byte[] interimTranscriptHash,
        SecretTree secretTree,
        byte[] senderDataSecret,
        byte[] confirmationKey,
        byte[] membershipKey,
        byte[] exporterSecret,
        byte[] resumptionPsk,
        byte[] epochAuthenticator,
        Dictionary<string, (uint, Proposal)>? pendingProposals = null,
        Dictionary<ulong, byte[]>? priorResumptionPsks = null)
    {
        this.suite = suite;
        this.policy = policy;
        GroupContext = groupContext;
        Tree = tree;
        OwnLeafIndex = ownLeafIndex;
        this.leafSignaturePrivateKey = leafSignaturePrivateKey;
        this.nodePrivateKeys = nodePrivateKeys;
        this.initSecret = initSecret;
        this.interimTranscriptHash = interimTranscriptHash;
        this.secretTree = secretTree;
        this.senderDataSecret = senderDataSecret;
        this.confirmationKey = confirmationKey;
        this.membershipKey = membershipKey;
        this.exporterSecret = exporterSecret;
        this.resumptionPsk = resumptionPsk;
        this.epochAuthenticator = epochAuthenticator;
        this.pendingProposals = pendingProposals ?? new Dictionary<string, (uint, Proposal)>(StringComparer.Ordinal);
        this.resumptionPsks = priorResumptionPsks is not null ? new Dictionary<ulong, byte[]>(priorResumptionPsks) : new Dictionary<ulong, byte[]>();
        this.resumptionPsks[groupContext.Epoch] = resumptionPsk.ToArray();
    }

    public static MlsKeyPackageBundle CreateKeyPackage(
        MlsCipherSuite suite,
        MlsCredential credential,
        byte[] signaturePrivateKey,
        byte[] signaturePublicKey,
        ulong notBeforeUnixSeconds,
        ulong notAfterUnixSeconds,
        MlsExtension[]? leafExtensions = null,
        MlsExtension[]? packageExtensions = null)
    {
        var (initPriv, initPub) = suite.Hpke.GenerateKeyPair();
        var (encPriv, encPub) = suite.Hpke.GenerateKeyPair();
        var caps = MlsCapabilities.DefaultForSuite(suite.Id);
        var leaf = MlsLeafNode.CreateSigned(
            suite,
            encPub,
            signaturePublicKey,
            signaturePrivateKey,
            credential,
            caps,
            LeafNodeSource.KeyPackage,
            new MlsLifetime(notBeforeUnixSeconds, notAfterUnixSeconds),
            parentHash: null,
            leafExtensions ?? [],
            groupId: null,
            leafIndex: null);

        var kp = MlsKeyPackage.CreateSigned(suite, initPub, leaf, signaturePrivateKey, packageExtensions ?? []);
        byte[] reference = kp.Reference(suite);
        return new MlsKeyPackageBundle(kp, reference, initPriv, encPriv, signaturePrivateKey.ToArray());
    }

    public static MlsGroupSession CreateNewGroup(
        MlsCipherSuite suite,
        byte[] groupId,
        MlsCredential credential,
        byte[] signaturePrivateKey,
        byte[] signaturePublicKey,
        MlsSecurityPolicy policy = MlsSecurityPolicy.StrictProduction,
        MlsExtension[]? groupExtensions = null)
    {
        if (policy == MlsSecurityPolicy.StrictProduction && !suite.IsProductionCandidate)
            throw new InvalidOperationException($"Cipher suite 0x{(ushort)suite.Id:x4} is disallowed under StrictProduction policy.");

        var (encPriv, encPub) = suite.Hpke.GenerateKeyPair();
        var caps = MlsCapabilities.DefaultForSuite(suite.Id);
        var leaf = MlsLeafNode.CreateSigned(
            suite,
            encPub,
            signaturePublicKey,
            signaturePrivateKey,
            credential,
            caps,
            LeafNodeSource.KeyPackage,
            new MlsLifetime(0, ulong.MaxValue),
            parentHash: null,
            [],
            groupId: null,
            leafIndex: null);

        var tree = new RatchetTree(1);
        tree.SetLeaf(0, leaf);

        byte[] treeHash = tree.ComputeTreeHash(suite);
        byte[] zeroTranscript = [];
        var ctx = new MlsGroupContext(
            ProtocolVersion.Mls10,
            suite.Id,
            groupId.ToArray(),
            Epoch: 0,
            treeHash,
            zeroTranscript,
            groupExtensions ?? []);

        byte[] init0 = RandomNumberGenerator.GetBytes(suite.HashSize);
        byte[] commit0 = new byte[suite.HashSize];
        byte[] psk0 = new byte[suite.HashSize];
        using var secrets = MlsEpochSecrets.DeriveFromCommit(suite, init0, commit0, psk0, ctx.Encode());
        CryptographicOperations.ZeroMemory(init0);

        byte[] confTag = secrets.ComputeConfirmationTag(zeroTranscript);
        byte[] interim = TranscriptHashes.ComputeInterim(suite, zeroTranscript, confTag);
        var secretTree = new SecretTree(suite, tree.LeafCount, secrets.EncryptionSecret);
        var nodeKeys = new Dictionary<int, byte[]> { [0] = encPriv };

        return new MlsGroupSession(
            suite,
            policy,
            ctx,
            tree,
            ownLeafIndex: 0,
            signaturePrivateKey.ToArray(),
            nodeKeys,
            secrets.InitSecret.ToArray(),
            interim,
            secretTree,
            secrets.SenderDataSecret.ToArray(),
            secrets.ConfirmationKey.ToArray(),
            secrets.MembershipKey.ToArray(),
            secrets.ExporterSecret.ToArray(),
            secrets.ResumptionPsk.ToArray(),
            secrets.EpochAuthenticator.ToArray());
    }

    public static MlsGroupSession JoinFromWelcome(
        byte[] welcomeMessageBytes,
        MlsKeyPackageBundle myKeyPackage,
        RatchetTree? externalRatchetTree = null,
        IReadOnlyDictionary<string, byte[]>? externalPsks = null,
        MlsSecurityPolicy policy = MlsSecurityPolicy.StrictProduction,
        ulong? nowUnixSeconds = null,
        Func<MlsLeafNode, uint, bool>? rosterValidator = null)
    {
        var welcome = Welcome.DecodeMlsMessage(welcomeMessageBytes);
        bool allowControl = policy == MlsSecurityPolicy.RfcVectorConformance;
        var suite = MlsCipherSuite.FromId((ushort)welcome.CipherSuite, allowControlSuites: allowControl);
        if (policy == MlsSecurityPolicy.StrictProduction && !suite.IsProductionCandidate)
            throw new InvalidDataException("Welcome cipher suite rejected by StrictProduction policy.");

        if ((ushort)myKeyPackage.KeyPackage.CipherSuite != (ushort)suite.Id)
            throw new InvalidDataException("Welcome cipher suite does not match KeyPackage.");

        EncryptedGroupSecrets? myEncrypted = null;
        foreach (var s in welcome.Secrets)
        {
            if (CryptographicOperations.FixedTimeEquals(s.NewMember, myKeyPackage.Reference))
            {
                myEncrypted = s;
                break;
            }
        }
        if (myEncrypted is null)
            throw new InvalidDataException("Welcome does not contain secrets for this KeyPackage.");

        byte[] secretBytes = suite.DecryptWithLabel(
            myKeyPackage.InitPrivateKey,
            myEncrypted.EncryptedSecrets.KemOutput,
            "Welcome",
            welcome.EncryptedGroupInfo,
            myEncrypted.EncryptedSecrets.Ciphertext);

        GroupSecrets gs;
        try
        {
            var r = new TlsReader(secretBytes);
            gs = GroupSecrets.ReadFrom(ref r);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secretBytes);
        }

        var resolvedPsks = ResolvePsks(gs.Psks, externalPsks);
        byte[] pskSecret = PskDerivation.ComputePskSecret(suite, resolvedPsks);
        byte[] memberSecret = suite.HkdfExtract(gs.JoinerSecret, pskSecret);
        byte[] welcomeSecret = suite.DeriveSecret(memberSecret, "welcome");
        var (wKey, wNonce) = MlsEpochSecrets.WelcomeKeyAndNonce(suite, welcomeSecret);
        byte[] groupInfoBytes;
        try
        {
            groupInfoBytes = suite.Hpke.AeadOpen(wKey, wNonce, [], welcome.EncryptedGroupInfo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(pskSecret);
            CryptographicOperations.ZeroMemory(memberSecret);
            CryptographicOperations.ZeroMemory(welcomeSecret);
            CryptographicOperations.ZeroMemory(wKey);
            CryptographicOperations.ZeroMemory(wNonce);
        }

        var giReader = new TlsReader(groupInfoBytes);
        var groupInfo = GroupInfo.ReadFrom(ref giReader);
        giReader.EnsureConsumed();

        if ((ushort)groupInfo.GroupContext.CipherSuite != (ushort)suite.Id)
            throw new InvalidDataException("GroupInfo cipher suite mismatch.");

        RatchetTree? tree = externalRatchetTree?.Clone();
        foreach (var ext in groupInfo.Extensions)
        {
            if (ext.Type == 0x0002)
            {
                tree = RatchetTree.DecodeRatchetTree(ext.Data);
                break;
            }
        }
        if (tree is null)
            throw new InvalidDataException("Welcome GroupInfo missing ratchet_tree.");

        var signerLeaf = tree.GetLeaf(checked((int)groupInfo.Signer))
            ?? throw new InvalidDataException("GroupInfo signer leaf is blank.");
        if (!groupInfo.VerifySignature(suite, signerLeaf.SignatureKey))
            throw new InvalidDataException("GroupInfo signature verification failed.");

        byte[] computedTreeHash = tree.ComputeTreeHash(suite);
        if (!CryptographicOperations.FixedTimeEquals(computedTreeHash, groupInfo.GroupContext.TreeHash))
            throw new InvalidDataException("Welcome tree_hash mismatch.");

        if (nowUnixSeconds is { } now && myKeyPackage.KeyPackage.LeafNode.Lifetime?.IsValidAt(now) == false)
            throw new InvalidDataException("This KeyPackage has expired.");
        if (!tree.ValidateTree(suite, groupInfo.GroupContext.GroupId))
            throw new InvalidDataException("Welcome ratchet tree validation failed.");

        int? foundLeaf = null;
        byte[] myEncodedLeaf = EncodeLeaf(myKeyPackage.KeyPackage.LeafNode);
        for (int i = 0; i < tree.LeafCount; i++)
        {
            var leaf = tree.GetLeaf(i);
            if (leaf is null) continue;
            if (rosterValidator is not null && !rosterValidator(leaf, (uint)i))
                throw new InvalidDataException($"Unauthorized leaf {i} in Welcome tree.");
            if (EncodeLeaf(leaf).AsSpan().SequenceEqual(myEncodedLeaf))
                foundLeaf = i;
        }
        if (foundLeaf is null)
            throw new InvalidDataException("Own KeyPackage leaf not found in Welcome tree.");

        byte[] pskSecret2 = PskDerivation.ComputePskSecret(suite, resolvedPsks);
        using var secrets = MlsEpochSecrets.DeriveFromJoiner(suite, gs.JoinerSecret, pskSecret2, groupInfo.GroupContext.Encode());
        CryptographicOperations.ZeroMemory(pskSecret2);
        CryptographicOperations.ZeroMemory(gs.JoinerSecret);

        if (!secrets.VerifyConfirmationTag(groupInfo.GroupContext.ConfirmedTranscriptHash, groupInfo.ConfirmationTag))
            throw new InvalidDataException("Welcome confirmation_tag mismatch.");

        var nodeKeys = new Dictionary<int, byte[]>
        {
            [TreeMath.LeafToNode(foundLeaf.Value)] = myKeyPackage.EncryptionPrivateKey.ToArray()
        };

        if (gs.PathSecret is not null)
        {
            int lca = TreeMath.CommonAncestor(
                TreeMath.LeafToNode(checked((int)groupInfo.Signer)),
                TreeMath.LeafToNode(foundLeaf.Value));
            byte[] pathSecret = gs.PathSecret;
            int? cursor = lca;
            int[] committerFiltered = tree.FilteredDirectPath(checked((int)groupInfo.Signer))
                .Select(x => x.NodeIndex)
                .ToArray();
            var filteredSet = new HashSet<int>(committerFiltered);

            while (cursor is not null)
            {
                if (filteredSet.Contains(cursor.Value))
                {
                    byte[] nodeSecret = suite.ExpandWithLabel(pathSecret, "node", [], suite.HashSize);
                    var (nodePriv, nodePub) = suite.Hpke.DeriveKeyPair(nodeSecret);
                    CryptographicOperations.ZeroMemory(nodeSecret);
                    var parentNode = tree.GetParent(cursor.Value);
                    if (parentNode is not null && !parentNode.EncryptionKey.AsSpan().SequenceEqual(nodePub))
                    {
                        CryptographicOperations.ZeroMemory(nodePriv);
                        throw new InvalidDataException("Derived Welcome path node public key mismatch.");
                    }
                    nodeKeys[cursor.Value] = nodePriv;
                    byte[] nextPath = suite.ExpandWithLabel(pathSecret, "path", [], suite.HashSize);
                    CryptographicOperations.ZeroMemory(pathSecret);
                    pathSecret = nextPath;
                }
                cursor = TreeMath.Parent(cursor.Value, tree.LeafCount);
            }
            CryptographicOperations.ZeroMemory(pathSecret);
        }

        byte[] interim = TranscriptHashes.ComputeInterim(
            suite, groupInfo.GroupContext.ConfirmedTranscriptHash, groupInfo.ConfirmationTag);
        var secretTree = new SecretTree(suite, tree.LeafCount, secrets.EncryptionSecret);

        return new MlsGroupSession(
            suite,
            policy,
            groupInfo.GroupContext,
            tree,
            (uint)foundLeaf.Value,
            myKeyPackage.SignaturePrivateKey.ToArray(),
            nodeKeys,
            secrets.InitSecret.ToArray(),
            interim,
            secretTree,
            secrets.SenderDataSecret.ToArray(),
            secrets.ConfirmationKey.ToArray(),
            secrets.MembershipKey.ToArray(),
            secrets.ExporterSecret.ToArray(),
            secrets.ResumptionPsk.ToArray(),
            secrets.EpochAuthenticator.ToArray());
    }

    public byte[] SealApplicationMessage(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> authenticatedData = default, int paddingLength = 0) =>
        SealPrivateMessage(ContentType.Application, plaintext, null, null, authenticatedData, paddingLength);

    public byte[] SealBucketedApplicationMessage(ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> authenticatedData = default)
    {
        int minSize = plaintext.Length + suite.SignatureSize + 32;
        int target = minSize <= 3500 ? 3500 :
                     minSize <= 7500 ? 7500 :
                     minSize <= 15500 ? 15500 :
                     31500;
        int pad = Math.Max(0, target - (plaintext.Length + suite.SignatureSize + 8));
        return SealPrivateMessage(ContentType.Application, plaintext, null, null, authenticatedData, pad);
    }

    public byte[] SealProposalMessage(Proposal proposal, ReadOnlySpan<byte> authenticatedData = default) =>
        SealPrivateMessage(ContentType.Proposal, [], proposal, null, authenticatedData, paddingLength: 0);

    private byte[] SealPrivateMessage(
        ContentType contentType,
        ReadOnlySpan<byte> appData,
        Proposal? proposal,
        MlsCommit? commit,
        ReadOnlySpan<byte> authenticatedData,
        int paddingLength)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (paddingLength < 0 || paddingLength > 65_536)
            throw new ArgumentOutOfRangeException(nameof(paddingLength));

        var content = new FramedContent(
            GroupContext.GroupId,
            GroupContext.Epoch,
            MlsSender.Member(OwnLeafIndex),
            authenticatedData.ToArray(),
            contentType,
            contentType == ContentType.Application ? appData.ToArray() : null,
            proposal,
            commit);

        try
        {
            byte[] tbs = content.EncodeTbs(WireFormat.PrivateMessage, GroupContext);
            byte[] signature;
            try { signature = suite.SignWithLabel(leafSignaturePrivateKey, "FramedContentTBS", tbs); }
            finally { CryptographicOperations.ZeroMemory(tbs); }

            if (contentType == ContentType.Commit)
                throw new InvalidOperationException("Use CreateCommit to construct signed Commits.");

            if (contentType == ContentType.Proposal && proposal is not null)
            {
                var ac = new AuthenticatedContent(WireFormat.PrivateMessage, content, new FramedContentAuthData(signature, null));
                StageProposal(ac);
            }

            return SealPrivateContent(content, signature, null, paddingLength);
        }
        finally
        {
            if (content.ApplicationData is not null)
                CryptographicOperations.ZeroMemory(content.ApplicationData);
        }
    }

    private byte[] SealPrivateContent(FramedContent content, byte[] signature, byte[]? confirmationTag, int paddingLength)
    {
        var chain = secretTree.GetChain(OwnLeafIndex, content.ContentType);
        var (generation, key, nonce) = chain.NextSenderKey();
        ActiveStateChanged = true;
        byte[] guard = RandomNumberGenerator.GetBytes(4);
        for (int i = 0; i < 4; i++)
            nonce[i] ^= guard[i];

        int capacity = content.ApplicationData is not null
            ? checked(content.ApplicationData.Length + signature.Length + paddingLength + 16)
            : 512 + paddingLength;
        using var plainWriter = new TlsWriter(capacity);
        switch (content.ContentType)
        {
            case ContentType.Application:
                plainWriter.WriteVector(content.ApplicationData!);
                break;
            case ContentType.Proposal:
                content.Proposal!.WriteTo(plainWriter);
                break;
            case ContentType.Commit:
                content.Commit!.WriteTo(plainWriter);
                break;
        }
        plainWriter.WriteVector(signature);
        if (content.ContentType == ContentType.Commit)
            plainWriter.WriteVector(confirmationTag!);
        if (paddingLength > 0)
            plainWriter.WriteBytes(new byte[paddingLength]);

        var pmHeader = new PrivateMessage(content.GroupId, content.Epoch, content.ContentType, content.AuthenticatedData, [], []);
        byte[] contentAad = pmHeader.EncodeContentAad();
        byte[] senderAad = pmHeader.EncodeSenderDataAad();

        byte[] ciphertext;
        try
        {
            ciphertext = suite.Hpke.AeadSeal(key, nonce, contentAad, plainWriter.WrittenSpan);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(nonce);
        }

        ReadOnlySpan<byte> sample = ciphertext.AsSpan(0, Math.Min(ciphertext.Length, suite.HashSize));
        byte[] senderKey = suite.ExpandWithLabel(senderDataSecret, "key", sample, suite.AeadKeySize);
        byte[] senderNonce = suite.ExpandWithLabel(senderDataSecret, "nonce", sample, suite.AeadNonceSize);
        Span<byte> senderPlain = stackalloc byte[12];
        BinaryPrimitives.WriteUInt32BigEndian(senderPlain, OwnLeafIndex);
        BinaryPrimitives.WriteUInt32BigEndian(senderPlain[4..], generation);
        guard.CopyTo(senderPlain[8..]);

        byte[] encryptedSender;
        try
        {
            encryptedSender = suite.Hpke.AeadSeal(senderKey, senderNonce, senderAad, senderPlain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(senderKey);
            CryptographicOperations.ZeroMemory(senderNonce);
            CryptographicOperations.ZeroMemory(senderPlain);
        }

        var pm = pmHeader with { EncryptedSenderData = encryptedSender, Ciphertext = ciphertext };
        return pm.EncodeMlsMessage();
    }

    public AuthenticatedContent OpenPrivateMessage(ReadOnlySpan<byte> mlsMessageBytes) =>
        OpenPrivateMessageOrThrow(mlsMessageBytes, null, null);

    internal AuthenticatedContent OpenPrivateMessageForReceive(ReadOnlySpan<byte> mlsMessageBytes, long now) =>
        OpenPrivateMessageOrThrow(mlsMessageBytes, now, null);

    internal MlsOpenResult TryOpenPrivateMessageForReceive(
        ReadOnlySpan<byte> mlsMessageBytes,
        long? now,
        int? maxAdditionalSkippedKeys)
    {
        try
        {
            return OpenPrivateMessageCore(mlsMessageBytes, now, maxAdditionalSkippedKeys);
        }
        catch (Exception ex) when (UntrustedInput.IsRejection(ex) && ex is not ObjectDisposedException)
        {
            return new MlsOpenResult(MlsOpenStatus.AuthenticationOrFormatFailed, null, default, null, ex.Message);
        }
    }

    private AuthenticatedContent OpenPrivateMessageOrThrow(
        ReadOnlySpan<byte> mlsMessageBytes,
        long? now,
        int? maxAdditionalSkippedKeys)
    {
        var result = OpenPrivateMessageCore(mlsMessageBytes, now, maxAdditionalSkippedKeys);
        return result.Status switch
        {
            MlsOpenStatus.Opened => result.Content!,
            MlsOpenStatus.RatchetRejected => throw new CryptographicException(result.ErrorMessage),
            MlsOpenStatus.EpochUnavailable or MlsOpenStatus.ClockRollback => throw new InvalidDataException(result.ErrorMessage),
            _ => throw new InvalidDataException(result.ErrorMessage ?? "PrivateMessage rejected.")
        };
    }

    private MlsOpenResult OpenPrivateMessageCore(
        ReadOnlySpan<byte> mlsMessageBytes,
        long? now,
        int? maxAdditionalSkippedKeys)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        var reader = new TlsReader(mlsMessageBytes);
        var version = (ProtocolVersion)reader.ReadUint16();
        var wire = (WireFormat)reader.ReadUint16();
        if (version != ProtocolVersion.Mls10 || wire != WireFormat.PrivateMessage)
            throw new InvalidDataException("Expected MLS 1.0 PrivateMessage.");
        var pm = PrivateMessage.ReadFrom(ref reader);
        reader.EnsureConsumed();

        if (!pm.GroupId.AsSpan().SequenceEqual(GroupContext.GroupId))
            throw new InvalidDataException("PrivateMessage group_id mismatch.");

        PreviousEpochReceiver? previous = null;
        if (pm.Epoch != GroupContext.Epoch)
        {
            if (now is not long timestamp || previousReceiver is not { } retained ||
                pm.ContentType != ContentType.Application || pm.Epoch != retained.Context.Epoch)
                return new MlsOpenResult(MlsOpenStatus.EpochUnavailable, null, default, null, "PrivateMessage epoch unavailable.");
            if (timestamp < retained.RetainedAt || timestamp < retained.LastSeenAt)
                return new MlsOpenResult(MlsOpenStatus.ClockRollback, null, default, null, "Previous receive state rejected clock rollback.");
            if (timestamp - retained.RetainedAt >= PreviousReceiveLifetimeSeconds)
                return new MlsOpenResult(MlsOpenStatus.EpochUnavailable, null, default, null, "PrivateMessage epoch unavailable.");
            previous = retained;
        }
        var context = previous?.Context ?? GroupContext;
        byte[] dataSecret = previous?.SenderData ?? senderDataSecret;

        ReadOnlySpan<byte> sample = pm.Ciphertext.AsSpan(0, Math.Min(pm.Ciphertext.Length, suite.HashSize));
        byte[] senderKey = suite.ExpandWithLabel(dataSecret, "key", sample, suite.AeadKeySize);
        byte[] senderNonce = suite.ExpandWithLabel(dataSecret, "nonce", sample, suite.AeadNonceSize);

        byte[] senderPlain;
        try
        {
            senderPlain = suite.Hpke.AeadOpen(senderKey, senderNonce, pm.EncodeSenderDataAad(), pm.EncryptedSenderData);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(senderKey);
            CryptographicOperations.ZeroMemory(senderNonce);
        }

        if (senderPlain.Length != 12)
        {
            CryptographicOperations.ZeroMemory(senderPlain);
            throw new InvalidDataException("Invalid MLSSenderData length.");
        }

        uint senderLeaf = BinaryPrimitives.ReadUInt32BigEndian(senderPlain);
        uint generation = BinaryPrimitives.ReadUInt32BigEndian(senderPlain.AsSpan(4));
        Span<byte> reuseGuard = stackalloc byte[4];
        senderPlain.AsSpan(8, 4).CopyTo(reuseGuard);
        CryptographicOperations.ZeroMemory(senderPlain);

        if ((previous is not null || policy == MlsSecurityPolicy.StrictProduction) && senderLeaf == OwnLeafIndex)
            throw new InvalidDataException("Reflected PrivateMessage from own leaf rejected.");

        if (senderLeaf >= Tree.LeafCount)
            throw new InvalidDataException("MLS sender leaf is outside the tree.");
        var leafNode = Tree.GetLeaf((int)senderLeaf)
            ?? throw new InvalidDataException($"Sender leaf {senderLeaf} is blank.");

        var currentChain = previous is not null
            ? previous.GetChain(senderLeaf, leafNode)
            : secretTree.GetChain(senderLeaf, pm.ContentType);
        var stagedChain = currentChain.Clone();
        bool committed = false;
        try
        {
            int groupRemaining = Math.Max(0, LeafRatchetChain.MaxSkippedKeys - SavedReceiveKeyCount);
            int allowedAdditional = maxAdditionalSkippedKeys is int cap
                ? Math.Min(groupRemaining, Math.Max(0, cap))
                : groupRemaining;
            int budget = currentChain.SkippedCount + allowedAdditional;
            uint expectedGeneration = currentChain.NextGeneration;

            if (!stagedChain.TryConsumeReceiverKey(
                    generation, budget, out byte[] key, out byte[] nonce,
                    out bool consumedSavedKey, out uint skippedFrom, out uint skippedCount,
                    out MlsRatchetFailureKind failureKind, out string? failureMessage))
            {
                var failure = new MlsRatchetFailure(
                    failureKind, pm.Epoch, senderLeaf, expectedGeneration, generation,
                    failureMessage ?? "MLS ratchet rejected generation.");
                return new MlsOpenResult(MlsOpenStatus.RatchetRejected, null, default, failure, failure.Message);
            }

            for (int i = 0; i < 4; i++)
                nonce[i] ^= reuseGuard[i];

            byte[] plaintext;
            try
            {
                plaintext = suite.Hpke.AeadOpen(key, nonce, pm.EncodeContentAad(), pm.Ciphertext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(nonce);
            }

            try
            {
                var ptReader = new TlsReader(plaintext);
                byte[]? appData = null;
                Proposal? proposal = null;
                MlsCommit? commit = null;

                switch (pm.ContentType)
                {
                    case ContentType.Application:
                        appData = ptReader.ReadVector(65_536).ToArray();
                        break;
                    case ContentType.Proposal:
                        proposal = Proposal.ReadFrom(ref ptReader);
                        break;
                    case ContentType.Commit:
                        commit = MlsCommit.ReadFrom(ref ptReader);
                        break;
                    default:
                        throw new InvalidDataException($"Invalid ContentType: {pm.ContentType}");
                }

                var auth = FramedContentAuthData.ReadFrom(ref ptReader, pm.ContentType);
                if (ptReader.RemainingSpan.IndexOfAnyExcept((byte)0) >= 0)
                {
                    if (appData is not null) CryptographicOperations.ZeroMemory(appData);
                    throw new InvalidDataException("Non-zero padding bytes in PrivateMessage.");
                }

                var content = new FramedContent(
                    pm.GroupId,
                    pm.Epoch,
                    MlsSender.Member(senderLeaf),
                    pm.AuthenticatedData,
                    pm.ContentType,
                    appData,
                    proposal,
                    commit);

                var ac = new AuthenticatedContent(WireFormat.PrivateMessage, content, auth);
                if (!ac.VerifySignature(suite, leafNode.SignatureKey, context))
                {
                    if (appData is not null) CryptographicOperations.ZeroMemory(appData);
                    throw new InvalidDataException("PrivateMessage signature verification failed.");
                }

                int remainingSkipped = stagedChain.SkippedCount;
                uint nextGeneration = stagedChain.NextGeneration;
                if (previous is null)
                {
                    secretTree.ReplaceChain(senderLeaf, pm.ContentType, currentChain, stagedChain);
                    ActiveStateChanged = true;
                }
                else
                {
                    previous.ReplaceChain(senderLeaf, currentChain, stagedChain);
                    previous.LastSeenAt = Math.Max(previous.LastSeenAt, now!.Value);
                    PreviousReceiveChanged = true;
                }
                committed = true;

                if (pm.ContentType == ContentType.Proposal && proposal is not null)
                    StageProposal(ac);

                var metadata = new MlsReceiveMetadata(
                    pm.Epoch, senderLeaf, generation, nextGeneration,
                    skippedFrom, skippedCount, remainingSkipped,
                    previous is not null, consumedSavedKey);
                return new MlsOpenResult(MlsOpenStatus.Opened, ac, metadata, null, null);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(reuseGuard);
            if (!committed)
                stagedChain.Dispose();
        }
    }

    public AuthenticatedContent OpenPublicMessage(ReadOnlySpan<byte> mlsMessageBytes)
    {
        ObjectDisposedException.ThrowIf(disposed, this);

        var reader = new TlsReader(mlsMessageBytes);
        var version = (ProtocolVersion)reader.ReadUint16();
        var wire = (WireFormat)reader.ReadUint16();
        if (version != ProtocolVersion.Mls10 || wire != WireFormat.PublicMessage)
            throw new InvalidDataException("Expected MLS 1.0 PublicMessage.");
        var pubMsg = PublicMessage.ReadFrom(ref reader);
        reader.EnsureConsumed();

        if (!pubMsg.Content.GroupId.AsSpan().SequenceEqual(GroupContext.GroupId) ||
            pubMsg.Content.Epoch != GroupContext.Epoch)
            throw new InvalidDataException("PublicMessage group_id or epoch mismatch.");

        if (pubMsg.Content.ContentType == ContentType.Application)
            throw new InvalidDataException("RFC 9420 forbids Application data in PublicMessage.");

        if (pubMsg.Content.Sender.Type != SenderType.Member)
        {
            if (policy == MlsSecurityPolicy.StrictProduction)
                throw new InvalidDataException("External/non-member senders disallowed under StrictProduction policy.");
            return new AuthenticatedContent(WireFormat.PublicMessage, pubMsg.Content, pubMsg.Auth);
        }

        uint senderLeaf = pubMsg.Content.Sender.LeafIndex!.Value;
        var leafNode = Tree.GetLeaf(checked((int)senderLeaf))
            ?? throw new InvalidDataException($"PublicMessage sender leaf {senderLeaf} is blank.");

        if (!VerifyMembershipTag(pubMsg))
            throw new InvalidDataException("PublicMessage membership_tag verification failed.");

        var ac = new AuthenticatedContent(WireFormat.PublicMessage, pubMsg.Content, pubMsg.Auth);
        if (!ac.VerifySignature(suite, leafNode.SignatureKey, GroupContext))
            throw new InvalidDataException("PublicMessage signature verification failed.");

        if (pubMsg.Content.ContentType == ContentType.Proposal)
            StageProposal(ac);

        return ac;
    }

    private bool VerifyMembershipTag(PublicMessage pubMsg)
    {
        if (pubMsg.MembershipTag is null) return false;
        byte[] tbm = pubMsg.EncodeTbm(GroupContext);
        byte[] expected = suite.Hmac(membershipKey, tbm);
        return CryptographicOperations.FixedTimeEquals(expected, pubMsg.MembershipTag);
    }

    private void StageProposal(AuthenticatedContent proposalAc)
    {
        byte[] pRef = suite.RefHash("MLS 1.0 Proposal Reference", proposalAc.Encode());
        string key = Convert.ToHexString(pRef);
        pendingProposals[key] = (proposalAc.Content.Sender.LeafIndex!.Value, proposalAc.Content.Proposal!);
        ActiveStateChanged = true;
    }

    public void Dispose()
    {
        if (disposed) return;
        CryptographicOperations.ZeroMemory(leafSignaturePrivateKey);
        CryptographicOperations.ZeroMemory(initSecret);
        CryptographicOperations.ZeroMemory(interimTranscriptHash);
        CryptographicOperations.ZeroMemory(senderDataSecret);
        CryptographicOperations.ZeroMemory(confirmationKey);
        CryptographicOperations.ZeroMemory(membershipKey);
        CryptographicOperations.ZeroMemory(exporterSecret);
        CryptographicOperations.ZeroMemory(resumptionPsk);
        CryptographicOperations.ZeroMemory(epochAuthenticator);
        foreach (byte[] psk in resumptionPsks.Values)
            CryptographicOperations.ZeroMemory(psk);
        resumptionPsks.Clear();
        foreach (byte[] k in nodePrivateKeys.Values)
            CryptographicOperations.ZeroMemory(k);
        nodePrivateKeys.Clear();
        secretTree.Dispose();
        previousReceiver?.Dispose();
        previousReceiver = null;
        disposed = true;
    }
}
