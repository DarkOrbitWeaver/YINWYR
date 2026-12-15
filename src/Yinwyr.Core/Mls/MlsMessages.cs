using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Mls;

public sealed record MlsKeyPackage(
    ProtocolVersion Version,
    MlsCipherSuiteId CipherSuite,
    byte[] InitKey,
    MlsLeafNode LeafNode,
    MlsExtension[] Extensions,
    byte[] Signature)
{
    public byte[] EncodeTbs()
    {
        using var writer = new TlsWriter(4096);
        writer.WriteUint16((ushort)Version);
        writer.WriteUint16((ushort)CipherSuite);
        writer.WriteVector(InitKey);
        LeafNode.WriteTo(writer);
        MlsExtension.WriteList(writer, Extensions);
        return writer.ToArray();
    }

    public byte[] Encode()
    {
        using var writer = new TlsWriter(4096);
        writer.WriteUint16((ushort)Version);
        writer.WriteUint16((ushort)CipherSuite);
        writer.WriteVector(InitKey);
        LeafNode.WriteTo(writer);
        MlsExtension.WriteList(writer, Extensions);
        writer.WriteVector(Signature);
        return writer.ToArray();
    }

    public byte[] EncodeMlsMessage()
    {
        using var writer = new TlsWriter(4096);
        writer.WriteUint16((ushort)Version);
        writer.WriteUint16((ushort)WireFormat.KeyPackage);
        writer.WriteBytes(Encode());
        return writer.ToArray();
    }

    public static MlsKeyPackage ReadFrom(ref TlsReader reader)
    {
        var version = (ProtocolVersion)reader.ReadUint16();
        var suite = (MlsCipherSuiteId)reader.ReadUint16();
        byte[] initKey = reader.ReadVector(4096).ToArray();
        var leaf = MlsLeafNode.ReadFrom(ref reader);
        var exts = MlsExtension.ReadList(ref reader);
        byte[] sig = reader.ReadVector(8192).ToArray();
        return new MlsKeyPackage(version, suite, initKey, leaf, exts, sig);
    }

    public static MlsKeyPackage DecodeMlsMessage(ReadOnlySpan<byte> bytes)
    {
        var reader = new TlsReader(bytes);
        var version = (ProtocolVersion)reader.ReadUint16();
        var wire = (WireFormat)reader.ReadUint16();
        if (version != ProtocolVersion.Mls10 || wire != WireFormat.KeyPackage)
            throw new InvalidDataException("Not an MLS 1.0 KeyPackage message.");
        var pkg = ReadFrom(ref reader);
        reader.EnsureConsumed();
        return pkg;
    }

    public byte[] Reference(MlsCipherSuite suite) => suite.RefHash("MLS 1.0 KeyPackage Reference", Encode());

    public bool Verify(MlsCipherSuite suite, ulong? nowUnixSeconds = null)
    {
        if (Version != ProtocolVersion.Mls10 || (ushort)CipherSuite != (ushort)suite.Id)
            return false;
        if (LeafNode.Source != LeafNodeSource.KeyPackage)
            return false;
        if (InitKey.Length != suite.Hpke.Npk || LeafNode.EncryptionKey.Length != suite.Hpke.Npk)
            return false;
        if (InitKey.AsSpan().SequenceEqual(LeafNode.EncryptionKey))
            return false;
        if (nowUnixSeconds.HasValue && LeafNode.Lifetime is not null && !LeafNode.Lifetime.IsValidAt(nowUnixSeconds.Value))
            return false;
        if (!LeafNode.VerifySignature(suite, null, null))
            return false;
        byte[] tbs = EncodeTbs();
        try
        {
            return suite.VerifyWithLabel(LeafNode.SignatureKey, "KeyPackageTBS", tbs, Signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tbs);
        }
    }

    public static MlsKeyPackage CreateSigned(
        MlsCipherSuite suite,
        byte[] initPublicKey,
        MlsLeafNode leafNode,
        byte[] signaturePrivateKey,
        MlsExtension[] extensions)
    {
        var unsignedPkg = new MlsKeyPackage(ProtocolVersion.Mls10, suite.Id, initPublicKey, leafNode, extensions, []);
        byte[] tbs = unsignedPkg.EncodeTbs();
        try
        {
            byte[] sig = suite.SignWithLabel(signaturePrivateKey, "KeyPackageTBS", tbs);
            return unsignedPkg with { Signature = sig };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tbs);
        }
    }
}

public sealed record MlsGroupContext(
    ProtocolVersion Version,
    MlsCipherSuiteId CipherSuite,
    byte[] GroupId,
    ulong Epoch,
    byte[] TreeHash,
    byte[] ConfirmedTranscriptHash,
    MlsExtension[] Extensions)
{
    public byte[] Encode()
    {
        using var writer = new TlsWriter(512);
        writer.WriteUint16((ushort)Version);
        writer.WriteUint16((ushort)CipherSuite);
        writer.WriteVector(GroupId);
        writer.WriteUint64(Epoch);
        writer.WriteVector(TreeHash);
        writer.WriteVector(ConfirmedTranscriptHash);
        MlsExtension.WriteList(writer, Extensions);
        return writer.ToArray();
    }

    public static MlsGroupContext ReadFrom(ref TlsReader reader)
    {
        var version = (ProtocolVersion)reader.ReadUint16();
        var suite = (MlsCipherSuiteId)reader.ReadUint16();
        byte[] groupId = reader.ReadVector(255).ToArray();
        ulong epoch = reader.ReadUint64();
        byte[] treeHash = reader.ReadVector(256).ToArray();
        byte[] confirmedHash = reader.ReadVector(256).ToArray();
        var exts = MlsExtension.ReadList(ref reader);
        return new MlsGroupContext(version, suite, groupId, epoch, treeHash, confirmedHash, exts);
    }
}

public sealed record HpkeCiphertext(byte[] KemOutput, byte[] Ciphertext)
{
    public void WriteTo(TlsWriter writer)
    {
        writer.WriteVector(KemOutput);
        writer.WriteVector(Ciphertext);
    }

    public static HpkeCiphertext ReadFrom(ref TlsReader reader) =>
        new(reader.ReadVector(4096).ToArray(), reader.ReadVector(131_072).ToArray());
}

public sealed record UpdatePathNode(byte[] EncryptionKey, HpkeCiphertext[] EncryptedPathSecret)
{
    public void WriteTo(TlsWriter writer)
    {
        writer.WriteVector(EncryptionKey);
        using var inner = new TlsWriter();
        foreach (var ct in EncryptedPathSecret)
            ct.WriteTo(inner);
        writer.WriteVector(inner.WrittenSpan);
    }

    public static UpdatePathNode ReadFrom(ref TlsReader reader)
    {
        byte[] encKey = reader.ReadVector(4096).ToArray();
        var span = reader.ReadVector(131_072);
        var inner = new TlsReader(span);
        var list = new List<HpkeCiphertext>();
        while (!inner.IsEmpty)
            list.Add(HpkeCiphertext.ReadFrom(ref inner));
        return new UpdatePathNode(encKey, list.ToArray());
    }
}

public sealed record UpdatePath(MlsLeafNode LeafNode, UpdatePathNode[] Nodes)
{
    public void WriteTo(TlsWriter writer)
    {
        LeafNode.WriteTo(writer);
        using var inner = new TlsWriter();
        foreach (var n in Nodes)
            n.WriteTo(inner);
        writer.WriteVector(inner.WrittenSpan);
    }

    public static UpdatePath ReadFrom(ref TlsReader reader)
    {
        var leaf = MlsLeafNode.ReadFrom(ref reader);
        var span = reader.ReadVector(262_144);
        var inner = new TlsReader(span);
        var list = new List<UpdatePathNode>();
        while (!inner.IsEmpty)
            list.Add(UpdatePathNode.ReadFrom(ref inner));
        return new UpdatePath(leaf, list.ToArray());
    }
}

public sealed record PskId(byte PskType, byte[]? Id, byte? ResumptionUsage, byte[]? UsageGroupId, ulong? UsageEpoch, byte[] PskNonce)
{
    public void WriteTo(TlsWriter writer)
    {
        writer.WriteUint8(PskType);
        if (PskType == 1)
        {
            writer.WriteVector(Id ?? []);
        }
        else if (PskType == 2)
        {
            writer.WriteUint8(ResumptionUsage ?? 1);
            writer.WriteVector(UsageGroupId ?? []);
            writer.WriteUint64(UsageEpoch ?? 0);
        }
        else
        {
            throw new InvalidDataException($"Unsupported PSK type: {PskType}");
        }
        writer.WriteVector(PskNonce);
    }

    public static PskId ReadFrom(ref TlsReader reader)
    {
        byte pskType = reader.ReadUint8();
        byte[]? id = null;
        byte? usage = null;
        ulong? epoch = null;
        byte[]? gid = null;
        if (pskType == 1)
        {
            id = reader.ReadVector(4096).ToArray();
        }
        else if (pskType == 2)
        {
            usage = reader.ReadUint8();
            if (usage is < 1 or > 3) throw new InvalidDataException("Invalid resumption PSK usage.");
            gid = reader.ReadVector(255).ToArray();
            epoch = reader.ReadUint64();
        }
        else
        {
            throw new InvalidDataException($"Unsupported PSK type: {pskType}");
        }
        byte[] nonce = reader.ReadVector(256).ToArray();
        return new PskId(pskType, id, usage, gid, epoch, nonce);
    }
}

public sealed record Proposal(
    ProposalType Type,
    MlsKeyPackage? AddKeyPackage = null,
    MlsLeafNode? UpdateLeafNode = null,
    uint? RemoveLeaf = null,
    PskId? Psk = null,
    MlsExtension[]? GroupContextExtensions = null,
    byte[]? RawPayload = null)
{
    public void WriteTo(TlsWriter writer)
    {
        writer.WriteUint16((ushort)Type);
        switch (Type)
        {
            case ProposalType.Add:
                writer.WriteBytes((AddKeyPackage ?? throw new InvalidDataException("Missing Add KeyPackage.")).Encode());
                break;
            case ProposalType.Update:
                (UpdateLeafNode ?? throw new InvalidDataException("Missing Update LeafNode.")).WriteTo(writer);
                break;
            case ProposalType.Remove:
                writer.WriteUint32(RemoveLeaf ?? throw new InvalidDataException("Missing Remove leaf index."));
                break;
            case ProposalType.Psk:
                (Psk ?? throw new InvalidDataException("Missing PSK.")).WriteTo(writer);
                break;
            case ProposalType.GroupContextExtensions:
                MlsExtension.WriteList(writer, GroupContextExtensions ?? []);
                break;
            default:
                if (RawPayload is null)
                    throw new NotSupportedException($"Proposal type {Type} encoding requires raw payload.");
                writer.WriteBytes(RawPayload);
                break;
        }
    }

    public byte[] Encode()
    {
        using var w = new TlsWriter();
        WriteTo(w);
        return w.ToArray();
    }

    public static Proposal ReadFrom(ref TlsReader reader)
    {
        var type = (ProposalType)reader.ReadUint16();
        return type switch
        {
            ProposalType.Add => new Proposal(type, AddKeyPackage: MlsKeyPackage.ReadFrom(ref reader)),
            ProposalType.Update => new Proposal(type, UpdateLeafNode: MlsLeafNode.ReadFrom(ref reader)),
            ProposalType.Remove => new Proposal(type, RemoveLeaf: reader.ReadUint32()),
            ProposalType.Psk => new Proposal(type, Psk: PskId.ReadFrom(ref reader)),
            ProposalType.GroupContextExtensions => new Proposal(type, GroupContextExtensions: MlsExtension.ReadList(ref reader)),
            ProposalType.ReInit => ReadReInit(ref reader),
            ProposalType.ExternalInit => new Proposal(type, RawPayload: reader.ReadVector(4096).ToArray()),
            _ => throw new InvalidDataException($"Unsupported ProposalType: {type}")
        };
    }

    private static Proposal ReadReInit(ref TlsReader reader)
    {
        using var w = new TlsWriter();
        w.WriteVector(reader.ReadVector(255));
        w.WriteUint16(reader.ReadUint16());
        w.WriteUint16(reader.ReadUint16());
        MlsExtension.WriteList(w, MlsExtension.ReadList(ref reader));
        return new Proposal(ProposalType.ReInit, RawPayload: w.ToArray());
    }
}

public sealed record ProposalOrRef(bool IsReference, Proposal? Proposal, byte[]? Reference)
{
    public void WriteTo(TlsWriter writer)
    {
        if (IsReference)
        {
            writer.WriteUint8(2);
            writer.WriteVector(Reference ?? throw new InvalidDataException("Missing ProposalRef."));
        }
        else
        {
            writer.WriteUint8(1);
            (Proposal ?? throw new InvalidDataException("Missing inline Proposal.")).WriteTo(writer);
        }
    }

    public static ProposalOrRef ReadFrom(ref TlsReader reader)
    {
        byte kind = reader.ReadUint8();
        return kind switch
        {
            1 => new ProposalOrRef(false, Proposal.ReadFrom(ref reader), null),
            2 => new ProposalOrRef(true, null, reader.ReadVector(256).ToArray()),
            _ => throw new InvalidDataException($"Invalid ProposalOrRef kind: {kind}")
        };
    }
}

public sealed record MlsCommit(ProposalOrRef[] Proposals, UpdatePath? Path)
{
    public byte[] Encode()
    {
        using var writer = new TlsWriter(4096);
        WriteTo(writer);
        return writer.ToArray();
    }

    public void WriteTo(TlsWriter writer)
    {
        using var inner = new TlsWriter();
        foreach (var p in Proposals)
            p.WriteTo(inner);
        writer.WriteVector(inner.WrittenSpan);
        if (Path is null)
        {
            writer.WriteUint8(0);
        }
        else
        {
            writer.WriteUint8(1);
            Path.WriteTo(writer);
        }
    }

    public static MlsCommit ReadFrom(ref TlsReader reader)
    {
        var propSpan = reader.ReadVector(262_144);
        var propReader = new TlsReader(propSpan);
        var list = new List<ProposalOrRef>();
        while (!propReader.IsEmpty)
            list.Add(ProposalOrRef.ReadFrom(ref propReader));

        byte hasPath = reader.ReadUint8();
        UpdatePath? path = hasPath switch
        {
            0 => null,
            1 => UpdatePath.ReadFrom(ref reader),
            _ => throw new InvalidDataException($"Invalid optional UpdatePath flag: {hasPath}")
        };
        return new MlsCommit(list.ToArray(), path);
    }
}

public sealed record GroupSecrets(byte[] JoinerSecret, byte[]? PathSecret, PskId[] Psks)
{
    public byte[] Encode()
    {
        using var writer = new TlsWriter();
        writer.WriteVector(JoinerSecret);
        if (PathSecret is null)
        {
            writer.WriteUint8(0);
        }
        else
        {
            writer.WriteUint8(1);
            writer.WriteVector(PathSecret);
        }
        using var pskWriter = new TlsWriter();
        foreach (var p in Psks)
            p.WriteTo(pskWriter);
        writer.WriteVector(pskWriter.WrittenSpan);
        return writer.ToArray();
    }

    public static GroupSecrets ReadFrom(ref TlsReader reader)
    {
        byte[] joiner = reader.ReadVector(256).ToArray();
        byte hasPath = reader.ReadUint8();
        byte[]? path = hasPath switch
        {
            0 => null,
            1 => reader.ReadVector(256).ToArray(),
            _ => throw new InvalidDataException("Invalid optional path_secret in GroupSecrets.")
        };
        var pskSpan = reader.ReadVector(65_536);
        var pskReader = new TlsReader(pskSpan);
        var psks = new List<PskId>();
        while (!pskReader.IsEmpty)
            psks.Add(PskId.ReadFrom(ref pskReader));
        reader.EnsureConsumed();
        return new GroupSecrets(joiner, path, psks.ToArray());
    }
}

public sealed record GroupInfo(
    MlsGroupContext GroupContext,
    MlsExtension[] Extensions,
    byte[] ConfirmationTag,
    uint Signer,
    byte[] Signature)
{
    public byte[] EncodeTbs()
    {
        using var writer = new TlsWriter(1024);
        writer.WriteBytes(GroupContext.Encode());
        MlsExtension.WriteList(writer, Extensions);
        writer.WriteVector(ConfirmationTag);
        writer.WriteUint32(Signer);
        return writer.ToArray();
    }

    public byte[] Encode()
    {
        using var writer = new TlsWriter(2048);
        writer.WriteBytes(EncodeTbs());
        writer.WriteVector(Signature);
        return writer.ToArray();
    }

    public static GroupInfo ReadFrom(ref TlsReader reader)
    {
        var ctx = MlsGroupContext.ReadFrom(ref reader);
        var exts = MlsExtension.ReadList(ref reader);
        byte[] confTag = reader.ReadVector(256).ToArray();
        uint signer = reader.ReadUint32();
        byte[] sig = reader.ReadVector(8192).ToArray();
        return new GroupInfo(ctx, exts, confTag, signer, sig);
    }

    public bool VerifySignature(MlsCipherSuite suite, ReadOnlySpan<byte> signerPublicKey)
    {
        byte[] tbs = EncodeTbs();
        try
        {
            return suite.VerifyWithLabel(signerPublicKey, "GroupInfoTBS", tbs, Signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tbs);
        }
    }

    public static GroupInfo CreateSigned(
        MlsCipherSuite suite,
        MlsGroupContext groupContext,
        MlsExtension[] extensions,
        byte[] confirmationTag,
        uint signerLeafIndex,
        byte[] signerPrivateKey)
    {
        var unsignedInfo = new GroupInfo(groupContext, extensions, confirmationTag, signerLeafIndex, []);
        byte[] tbs = unsignedInfo.EncodeTbs();
        try
        {
            byte[] sig = suite.SignWithLabel(signerPrivateKey, "GroupInfoTBS", tbs);
            return unsignedInfo with { Signature = sig };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tbs);
        }
    }
}

public sealed record EncryptedGroupSecrets(byte[] NewMember, HpkeCiphertext EncryptedSecrets)
{
    public void WriteTo(TlsWriter writer)
    {
        writer.WriteVector(NewMember);
        EncryptedSecrets.WriteTo(writer);
    }

    public static EncryptedGroupSecrets ReadFrom(ref TlsReader reader) =>
        new(reader.ReadVector(256).ToArray(), HpkeCiphertext.ReadFrom(ref reader));
}

public sealed record Welcome(
    MlsCipherSuiteId CipherSuite,
    EncryptedGroupSecrets[] Secrets,
    byte[] EncryptedGroupInfo)
{
    public byte[] Encode()
    {
        using var writer = new TlsWriter(4096);
        writer.WriteUint16((ushort)CipherSuite);
        using var secWriter = new TlsWriter();
        foreach (var s in Secrets)
            s.WriteTo(secWriter);
        writer.WriteVector(secWriter.WrittenSpan);
        writer.WriteVector(EncryptedGroupInfo);
        return writer.ToArray();
    }

    public byte[] EncodeMlsMessage()
    {
        using var writer = new TlsWriter(4096);
        writer.WriteUint16((ushort)ProtocolVersion.Mls10);
        writer.WriteUint16((ushort)WireFormat.Welcome);
        writer.WriteBytes(Encode());
        return writer.ToArray();
    }

    public static Welcome ReadFrom(ref TlsReader reader)
    {
        var suite = (MlsCipherSuiteId)reader.ReadUint16();
        var secSpan = reader.ReadVector(262_144);
        var secReader = new TlsReader(secSpan);
        var list = new List<EncryptedGroupSecrets>();
        while (!secReader.IsEmpty)
            list.Add(EncryptedGroupSecrets.ReadFrom(ref secReader));
        byte[] encInfo = reader.ReadVector(1_048_576).ToArray();
        return new Welcome(suite, list.ToArray(), encInfo);
    }

    public static Welcome DecodeMlsMessage(ReadOnlySpan<byte> bytes)
    {
        var reader = new TlsReader(bytes);
        var version = (ProtocolVersion)reader.ReadUint16();
        var wire = (WireFormat)reader.ReadUint16();
        if (version != ProtocolVersion.Mls10 || wire != WireFormat.Welcome)
            throw new InvalidDataException("Not an MLS 1.0 Welcome message.");
        var w = ReadFrom(ref reader);
        reader.EnsureConsumed();
        return w;
    }
}
