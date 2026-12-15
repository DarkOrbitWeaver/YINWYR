using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Mls;

public enum ProtocolVersion : ushort
{
    Mls10 = 1
}

public enum ContentType : byte
{
    Application = 1,
    Proposal = 2,
    Commit = 3
}

public enum WireFormat : ushort
{
    PublicMessage = 1,
    PrivateMessage = 2,
    Welcome = 3,
    GroupInfo = 4,
    KeyPackage = 5
}

public enum SenderType : byte
{
    Member = 1,
    External = 2,
    NewMemberProposal = 3,
    NewMemberCommit = 4
}

public enum LeafNodeSource : byte
{
    KeyPackage = 1,
    Update = 2,
    Commit = 3
}

public enum ProposalType : ushort
{
    Add = 1,
    Update = 2,
    Remove = 3,
    Psk = 4,
    ReInit = 5,
    ExternalInit = 6,
    GroupContextExtensions = 7
}

public enum CredentialType : ushort
{
    Basic = 1
}

public sealed record MlsCredential(CredentialType Type, byte[] Identity)
{
    public static MlsCredential Basic(byte[] identity) => new(CredentialType.Basic, identity);

    public void WriteTo(TlsWriter writer)
    {
        writer.WriteUint16((ushort)Type);
        if (Type != CredentialType.Basic)
            throw new NotSupportedException($"Unsupported credential type: {Type}");
        writer.WriteVector(Identity);
    }

    public static MlsCredential ReadFrom(ref TlsReader reader)
    {
        var type = (CredentialType)reader.ReadUint16();
        if (type != CredentialType.Basic)
            throw new InvalidDataException($"Unsupported credential type: {type}");
        byte[] id = reader.ReadVector(4096).ToArray();
        return new MlsCredential(type, id);
    }
}

public sealed record MlsExtension(ushort Type, byte[] Data)
{
    public void WriteTo(TlsWriter writer)
    {
        writer.WriteUint16(Type);
        writer.WriteVector(Data);
    }

    public static MlsExtension ReadFrom(ref TlsReader reader)
    {
        ushort type = reader.ReadUint16();
        byte[] data = reader.ReadVector(65_536).ToArray();
        return new MlsExtension(type, data);
    }

    public static void WriteList(TlsWriter writer, IReadOnlyList<MlsExtension> extensions)
    {
        using var inner = new TlsWriter();
        foreach (var ext in extensions)
            ext.WriteTo(inner);
        writer.WriteVector(inner.WrittenSpan);
    }

    public static MlsExtension[] ReadList(ref TlsReader reader)
    {
        var span = reader.ReadVector(131_072);
        var inner = new TlsReader(span);
        var list = new List<MlsExtension>();
        while (!inner.IsEmpty)
            list.Add(ReadFrom(ref inner));
        return list.ToArray();
    }
}

public sealed record MlsCapabilities(
    ushort[] Versions,
    ushort[] CipherSuites,
    ushort[] Extensions,
    ushort[] Proposals,
    ushort[] Credentials)
{
    public static MlsCapabilities DefaultForSuite(MlsCipherSuiteId suite) => new(
        [(ushort)ProtocolVersion.Mls10],
        [(ushort)suite],
        [],
        [1, 2, 3, 4, 7],
        [(ushort)CredentialType.Basic]);

    public void WriteTo(TlsWriter writer)
    {
        WriteUint16Vector(writer, Versions);
        WriteUint16Vector(writer, CipherSuites);
        WriteUint16Vector(writer, Extensions);
        WriteUint16Vector(writer, Proposals);
        WriteUint16Vector(writer, Credentials);
    }

    public static MlsCapabilities ReadFrom(ref TlsReader reader)
    {
        return new MlsCapabilities(
            ReadUint16Vector(ref reader),
            ReadUint16Vector(ref reader),
            ReadUint16Vector(ref reader),
            ReadUint16Vector(ref reader),
            ReadUint16Vector(ref reader));
    }

    private static void WriteUint16Vector(TlsWriter writer, ushort[] values)
    {
        using var inner = new TlsWriter(values.Length * 2);
        foreach (ushort v in values)
            inner.WriteUint16(v);
        writer.WriteVector(inner.WrittenSpan);
    }

    private static ushort[] ReadUint16Vector(ref TlsReader reader)
    {
        var span = reader.ReadVector(4096);
        if ((span.Length & 1) != 0)
            throw new InvalidDataException("Capabilities uint16 vector has odd byte length.");
        var inner = new TlsReader(span);
        var arr = new ushort[span.Length / 2];
        for (int i = 0; i < arr.Length; i++)
            arr[i] = inner.ReadUint16();
        return arr;
    }
}

public sealed record MlsLifetime(ulong NotBefore, ulong NotAfter)
{
    public bool IsValidAt(ulong unixSeconds) => unixSeconds >= NotBefore && unixSeconds <= NotAfter;

    public void WriteTo(TlsWriter writer)
    {
        writer.WriteUint64(NotBefore);
        writer.WriteUint64(NotAfter);
    }

    public static MlsLifetime ReadFrom(ref TlsReader reader) =>
        new(reader.ReadUint64(), reader.ReadUint64());
}

public sealed record MlsLeafNode(
    byte[] EncryptionKey,
    byte[] SignatureKey,
    MlsCredential Credential,
    MlsCapabilities Capabilities,
    LeafNodeSource Source,
    MlsLifetime? Lifetime,
    byte[]? ParentHash,
    MlsExtension[] Extensions,
    byte[] Signature)
{
    public byte[] EncodeTbs(byte[]? groupId, uint? leafIndex)
    {
        using var writer = new TlsWriter(2048);
        writer.WriteVector(EncryptionKey);
        writer.WriteVector(SignatureKey);
        Credential.WriteTo(writer);
        Capabilities.WriteTo(writer);
        writer.WriteUint8((byte)Source);
        switch (Source)
        {
            case LeafNodeSource.KeyPackage:
                (Lifetime ?? throw new InvalidDataException("KeyPackage leaf missing lifetime.")).WriteTo(writer);
                break;
            case LeafNodeSource.Update:
                break;
            case LeafNodeSource.Commit:
                writer.WriteVector(ParentHash ?? throw new InvalidDataException("Commit leaf missing parent hash."));
                break;
            default:
                throw new InvalidDataException($"Invalid LeafNodeSource: {Source}");
        }
        MlsExtension.WriteList(writer, Extensions);
        if (Source is LeafNodeSource.Update or LeafNodeSource.Commit)
        {
            writer.WriteVector(groupId ?? throw new InvalidDataException("Update/Commit leaf missing group_id."));
            writer.WriteUint32(leafIndex ?? throw new InvalidDataException("Update/Commit leaf missing leaf_index."));
        }
        return writer.ToArray();
    }

    public void WriteTo(TlsWriter writer)
    {
        writer.WriteVector(EncryptionKey);
        writer.WriteVector(SignatureKey);
        Credential.WriteTo(writer);
        Capabilities.WriteTo(writer);
        writer.WriteUint8((byte)Source);
        switch (Source)
        {
            case LeafNodeSource.KeyPackage:
                (Lifetime ?? throw new InvalidDataException("KeyPackage leaf missing lifetime.")).WriteTo(writer);
                break;
            case LeafNodeSource.Update:
                break;
            case LeafNodeSource.Commit:
                writer.WriteVector(ParentHash ?? throw new InvalidDataException("Commit leaf missing parent hash."));
                break;
            default:
                throw new InvalidDataException($"Invalid LeafNodeSource: {Source}");
        }
        MlsExtension.WriteList(writer, Extensions);
        writer.WriteVector(Signature);
    }

    public static MlsLeafNode ReadFrom(ref TlsReader reader)
    {
        byte[] encKey = reader.ReadVector(4096).ToArray();
        byte[] sigKey = reader.ReadVector(4096).ToArray();
        var cred = MlsCredential.ReadFrom(ref reader);
        var caps = MlsCapabilities.ReadFrom(ref reader);
        var source = (LeafNodeSource)reader.ReadUint8();
        MlsLifetime? lifetime = null;
        byte[]? parentHash = null;
        switch (source)
        {
            case LeafNodeSource.KeyPackage:
                lifetime = MlsLifetime.ReadFrom(ref reader);
                break;
            case LeafNodeSource.Update:
                break;
            case LeafNodeSource.Commit:
                parentHash = reader.ReadVector(256).ToArray();
                break;
            default:
                throw new InvalidDataException($"Invalid LeafNodeSource: {source}");
        }
        var extensions = MlsExtension.ReadList(ref reader);
        byte[] signature = reader.ReadVector(8192).ToArray();
        return new MlsLeafNode(encKey, sigKey, cred, caps, source, lifetime, parentHash, extensions, signature);
    }

    public bool VerifySignature(MlsCipherSuite suite, byte[]? groupId, uint? leafIndex)
    {
        byte[] tbs = EncodeTbs(groupId, leafIndex);
        try
        {
            return suite.VerifyWithLabel(SignatureKey, "LeafNodeTBS", tbs, Signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tbs);
        }
    }

    public static MlsLeafNode CreateSigned(
        MlsCipherSuite suite,
        byte[] encryptionKey,
        byte[] signaturePublicKey,
        byte[] signaturePrivateKey,
        MlsCredential credential,
        MlsCapabilities capabilities,
        LeafNodeSource source,
        MlsLifetime? lifetime,
        byte[]? parentHash,
        MlsExtension[] extensions,
        byte[]? groupId,
        uint? leafIndex)
    {
        var unsignedNode = new MlsLeafNode(
            encryptionKey, signaturePublicKey, credential, capabilities,
            source, lifetime, parentHash, extensions, []);
        byte[] tbs = unsignedNode.EncodeTbs(groupId, leafIndex);
        try
        {
            byte[] sig = suite.SignWithLabel(signaturePrivateKey, "LeafNodeTBS", tbs);
            return unsignedNode with { Signature = sig };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tbs);
        }
    }
}

public sealed record MlsParentNode(byte[] EncryptionKey, byte[] ParentHash, uint[] UnmergedLeaves)
{
    public void WriteTo(TlsWriter writer)
    {
        writer.WriteVector(EncryptionKey);
        writer.WriteVector(ParentHash);
        using var unmerged = new TlsWriter(UnmergedLeaves.Length * 4);
        foreach (uint leaf in UnmergedLeaves)
            unmerged.WriteUint32(leaf);
        writer.WriteVector(unmerged.WrittenSpan);
    }

    public static MlsParentNode ReadFrom(ref TlsReader reader)
    {
        byte[] encKey = reader.ReadVector(4096).ToArray();
        byte[] parentHash = reader.ReadVector(256).ToArray();
        var unmergedSpan = reader.ReadVector(65_536);
        if ((unmergedSpan.Length & 3) != 0)
            throw new InvalidDataException("Invalid unmerged_leaves byte length.");
        var inner = new TlsReader(unmergedSpan);
        uint[] unmerged = new uint[unmergedSpan.Length / 4];
        for (int i = 0; i < unmerged.Length; i++)
            unmerged[i] = inner.ReadUint32();
        return new MlsParentNode(encKey, parentHash, unmerged);
    }
}
