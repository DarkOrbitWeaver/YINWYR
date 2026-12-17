using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Mls;

public sealed record MlsSender(SenderType Type, uint? LeafIndex, uint? SenderIndex)
{
    public static MlsSender Member(uint leafIndex) => new(SenderType.Member, leafIndex, null);

    public void WriteTo(TlsWriter writer)
    {
        writer.WriteUint8((byte)Type);
        switch (Type)
        {
            case SenderType.Member:
                writer.WriteUint32(LeafIndex ?? throw new InvalidDataException("Missing member leaf index."));
                break;
            case SenderType.External:
                writer.WriteUint32(SenderIndex ?? throw new InvalidDataException("Missing external sender index."));
                break;
            case SenderType.NewMemberProposal:
            case SenderType.NewMemberCommit:
                break;
            default:
                throw new InvalidDataException($"Invalid SenderType: {Type}");
        }
    }

    public static MlsSender ReadFrom(ref TlsReader reader)
    {
        var type = (SenderType)reader.ReadUint8();
        return type switch
        {
            SenderType.Member => new MlsSender(type, reader.ReadUint32(), null),
            SenderType.External => new MlsSender(type, null, reader.ReadUint32()),
            SenderType.NewMemberProposal => new MlsSender(type, null, null),
            SenderType.NewMemberCommit => new MlsSender(type, null, null),
            _ => throw new InvalidDataException($"Invalid SenderType: {type}")
        };
    }
}

public sealed record FramedContent(
    byte[] GroupId,
    ulong Epoch,
    MlsSender Sender,
    byte[] AuthenticatedData,
    ContentType ContentType,
    byte[]? ApplicationData,
    Proposal? Proposal,
    MlsCommit? Commit)
{
    public void WriteTo(TlsWriter writer)
    {
        writer.WriteVector(GroupId);
        writer.WriteUint64(Epoch);
        Sender.WriteTo(writer);
        writer.WriteVector(AuthenticatedData);
        writer.WriteUint8((byte)ContentType);
        switch (ContentType)
        {
            case ContentType.Application:
                writer.WriteVector(ApplicationData ?? []);
                break;
            case ContentType.Proposal:
                (Proposal ?? throw new InvalidDataException("Missing Proposal.")).WriteTo(writer);
                break;
            case ContentType.Commit:
                (Commit ?? throw new InvalidDataException("Missing Commit.")).WriteTo(writer);
                break;
            default:
                throw new InvalidDataException($"Invalid ContentType: {ContentType}");
        }
    }

    public static FramedContent ReadFrom(ref TlsReader reader)
    {
        byte[] groupId = reader.ReadVector(255).ToArray();
        ulong epoch = reader.ReadUint64();
        var sender = MlsSender.ReadFrom(ref reader);
        byte[] aad = reader.ReadVector(65_536).ToArray();
        var contentType = (ContentType)reader.ReadUint8();
        return contentType switch
        {
            ContentType.Application => new FramedContent(groupId, epoch, sender, aad, contentType,
                reader.ReadVector(65_536).ToArray(), null, null),
            ContentType.Proposal => new FramedContent(groupId, epoch, sender, aad, contentType,
                null, Proposal.ReadFrom(ref reader), null),
            ContentType.Commit => new FramedContent(groupId, epoch, sender, aad, contentType,
                null, null, MlsCommit.ReadFrom(ref reader)),
            _ => throw new InvalidDataException($"Invalid ContentType: {contentType}")
        };
    }

    public byte[] EncodeTbs(WireFormat wireFormat, MlsGroupContext? context)
    {
        byte[] encodedContext = Sender.Type is SenderType.Member or SenderType.NewMemberCommit
            ? (context ?? throw new InvalidDataException("Member/NewMemberCommit TBS requires GroupContext.")).Encode()
            : [];
        int capacity = ApplicationData is not null
            ? checked(ApplicationData.Length + AuthenticatedData.Length + GroupId.Length + encodedContext.Length + 64)
            : 4096;
        using var writer = new TlsWriter(capacity);
        writer.WriteUint16((ushort)ProtocolVersion.Mls10);
        writer.WriteUint16((ushort)wireFormat);
        WriteTo(writer);
        writer.WriteBytes(encodedContext);
        return writer.ToArray();
    }
}

public sealed record FramedContentAuthData(byte[] Signature, byte[]? ConfirmationTag)
{
    public void WriteTo(TlsWriter writer, ContentType contentType)
    {
        writer.WriteVector(Signature);
        if (contentType == ContentType.Commit)
            writer.WriteVector(ConfirmationTag ?? throw new InvalidDataException("Commit missing confirmation tag."));
    }

    public static FramedContentAuthData ReadFrom(ref TlsReader reader, ContentType contentType)
    {
        byte[] sig = reader.ReadVector(8192).ToArray();
        byte[]? tag = contentType == ContentType.Commit ? reader.ReadVector(256).ToArray() : null;
        return new FramedContentAuthData(sig, tag);
    }
}

public sealed record AuthenticatedContent(
    WireFormat WireFormat,
    FramedContent Content,
    FramedContentAuthData Auth)
{
    public byte[] Encode()
    {
        using var writer = new TlsWriter(4096);
        writer.WriteUint16((ushort)WireFormat);
        Content.WriteTo(writer);
        Auth.WriteTo(writer, Content.ContentType);
        return writer.ToArray();
    }

    public static AuthenticatedContent ReadFrom(ref TlsReader reader)
    {
        var wire = (WireFormat)reader.ReadUint16();
        var content = FramedContent.ReadFrom(ref reader);
        var auth = FramedContentAuthData.ReadFrom(ref reader, content.ContentType);
        return new AuthenticatedContent(wire, content, auth);
    }

    public byte[] EncodeConfirmedTranscriptInput()
    {
        using var writer = new TlsWriter(4096);
        writer.WriteUint16((ushort)WireFormat);
        Content.WriteTo(writer);
        writer.WriteVector(Auth.Signature);
        return writer.ToArray();
    }

    public bool VerifySignature(MlsCipherSuite suite, ReadOnlySpan<byte> signerPublicKey, MlsGroupContext? context)
    {
        byte[] tbs = Content.EncodeTbs(WireFormat, context);
        try
        {
            return suite.VerifyWithLabel(signerPublicKey, "FramedContentTBS", tbs, Auth.Signature);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(tbs);
        }
    }
}

public sealed record PublicMessage(FramedContent Content, FramedContentAuthData Auth, byte[]? MembershipTag)
{
    public byte[] Encode()
    {
        using var writer = new TlsWriter(4096);
        Content.WriteTo(writer);
        Auth.WriteTo(writer, Content.ContentType);
        if (Content.Sender.Type == SenderType.Member)
            writer.WriteVector(MembershipTag ?? throw new InvalidDataException("Member PublicMessage missing membership_tag."));
        return writer.ToArray();
    }

    public byte[] EncodeMlsMessage()
    {
        using var writer = new TlsWriter(4096);
        writer.WriteUint16((ushort)ProtocolVersion.Mls10);
        writer.WriteUint16((ushort)WireFormat.PublicMessage);
        writer.WriteBytes(Encode());
        return writer.ToArray();
    }

    public static PublicMessage ReadFrom(ref TlsReader reader)
    {
        var content = FramedContent.ReadFrom(ref reader);
        var auth = FramedContentAuthData.ReadFrom(ref reader, content.ContentType);
        byte[]? tag = content.Sender.Type == SenderType.Member ? reader.ReadVector(256).ToArray() : null;
        return new PublicMessage(content, auth, tag);
    }

    public byte[] EncodeTbm(MlsGroupContext context)
    {
        using var writer = new TlsWriter(4096);
        writer.WriteBytes(Content.EncodeTbs(WireFormat.PublicMessage, context));
        Auth.WriteTo(writer, Content.ContentType);
        return writer.ToArray();
    }
}

public sealed record PrivateMessage(
    byte[] GroupId,
    ulong Epoch,
    ContentType ContentType,
    byte[] AuthenticatedData,
    byte[] EncryptedSenderData,
    byte[] Ciphertext)
{
    public byte[] Encode()
    {
        using var writer = new TlsWriter(4096);
        writer.WriteVector(GroupId);
        writer.WriteUint64(Epoch);
        writer.WriteUint8((byte)ContentType);
        writer.WriteVector(AuthenticatedData);
        writer.WriteVector(EncryptedSenderData);
        writer.WriteVector(Ciphertext);
        return writer.ToArray();
    }

    public byte[] EncodeMlsMessage()
    {
        using var writer = new TlsWriter(4096);
        writer.WriteUint16((ushort)ProtocolVersion.Mls10);
        writer.WriteUint16((ushort)WireFormat.PrivateMessage);
        writer.WriteBytes(Encode());
        return writer.ToArray();
    }

    public static PrivateMessage ReadFrom(ref TlsReader reader)
    {
        byte[] groupId = reader.ReadVector(255).ToArray();
        ulong epoch = reader.ReadUint64();
        var contentType = (ContentType)reader.ReadUint8();
        byte[] aad = reader.ReadVector(65_536).ToArray();
        byte[] encSender = reader.ReadVector(64).ToArray();
        byte[] ct = reader.ReadVector(262_144).ToArray();
        return new PrivateMessage(groupId, epoch, contentType, aad, encSender, ct);
    }

    public static bool TryPeekGroupId(ReadOnlySpan<byte> mlsMessageBytes, out byte[] groupId, out ulong epoch) =>
        TryPeekHeader(mlsMessageBytes, out groupId, out epoch, out _);

    internal static bool TryPeekHeader(
        ReadOnlySpan<byte> mlsMessageBytes,
        out byte[] groupId,
        out ulong epoch,
        out ContentType contentType)
    {
        groupId = [];
        epoch = 0;
        contentType = default;
        try
        {
            var reader = new TlsReader(mlsMessageBytes);
            if ((ProtocolVersion)reader.ReadUint16() != ProtocolVersion.Mls10) return false;
            if ((WireFormat)reader.ReadUint16() != WireFormat.PrivateMessage) return false;
            groupId = reader.ReadVector(255).ToArray();
            epoch = reader.ReadUint64();
            contentType = (ContentType)reader.ReadUint8();
            return groupId.Length > 0;
        }
        catch (InvalidDataException)
        {
            groupId = [];
            epoch = 0;
            contentType = default;
            return false;
        }
    }

    public byte[] EncodeSenderDataAad()
    {
        using var writer = new TlsWriter(300);
        writer.WriteVector(GroupId);
        writer.WriteUint64(Epoch);
        writer.WriteUint8((byte)ContentType);
        return writer.ToArray();
    }

    public byte[] EncodeContentAad()
    {
        using var writer = new TlsWriter(300 + AuthenticatedData.Length);
        writer.WriteVector(GroupId);
        writer.WriteUint64(Epoch);
        writer.WriteUint8((byte)ContentType);
        writer.WriteVector(AuthenticatedData);
        return writer.ToArray();
    }
}
