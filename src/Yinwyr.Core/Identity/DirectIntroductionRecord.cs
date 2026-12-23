using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;

namespace Yinwyr.Core.Identity;

internal enum IntroductionKind : byte
{
    // Non-canonical initiator: handshake request + sender's mailbox grant to the recipient.
    Request = 1,
    // Canonical reply: handshake response (Welcome) + sender's mailbox grant to the recipient.
    Response = 2,
    // Canonical initiator: claimed KeyPackage + Welcome + sender's mailbox grant to the recipient.
    Welcome = 3,
    // Mailbox grant alone: the answer to a Welcome, or a new grant after an unblock.
    Grant = 4
}

internal sealed record DirectIntroduction(IntroductionKind Kind, byte[] SenderAccountId, byte[] RecipientAccountId,
    byte[] SenderDeviceId, byte[][] Payloads);

// Signed opaque introduction record carried by the introduction mailbox. The
// signature binds kind, both accounts and the sending device; payloads keep
// their own handshake/Welcome/grant verification downstream.
internal static class DirectIntroductionRecordCodec
{
    private static ReadOnlySpan<byte> Domain => "YINWYR-INTRODUCTION-V1"u8;
    private const int MaxRecordBytes = 256 * 1024;

    private static int PayloadCount(IntroductionKind kind) => kind switch
    {
        IntroductionKind.Request or IntroductionKind.Response => 2,
        IntroductionKind.Welcome => 3,
        IntroductionKind.Grant => 1,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static byte[] Create(IntroductionKind kind, ControlChainState sender, byte[] recipientAccountId,
        byte[] senderDeviceId, byte[] signingSeed, params byte[][] payloads)
    {
        if (payloads.Length != PayloadCount(kind) || recipientAccountId.Length != 32 || senderDeviceId.Length != 16)
            throw new ArgumentException("Invalid introduction record.");
        using var writer = new TlsWriter(8192);
        writer.WriteBytes(Domain);
        writer.WriteUint8((byte)kind);
        writer.WriteBytes(sender.AccountId);
        writer.WriteBytes(recipientAccountId);
        writer.WriteBytes(senderDeviceId);
        foreach (byte[] payload in payloads)
            writer.WriteVector(payload);
        writer.WriteVector(SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, signingSeed, writer.WrittenSpan));
        byte[] record = writer.ToArray();
        if (record.Length > MaxRecordBytes)
            throw new InvalidDataException("Introduction record too large.");
        return record;
    }

    internal static IntroductionKind ReadKind(byte[] ownRecord) => (IntroductionKind)ownRecord[Domain.Length];

    internal static bool IsFrom(byte[] encoded, byte[] expectedRecipientAccountId, ControlChainState sender)
    {
        try
        {
            ParseAndVerify(encoded, expectedRecipientAccountId, sender);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
        {
            return false;
        }
    }

    internal static DirectIntroduction ParseAndVerify(byte[] encoded, byte[] expectedRecipientAccountId, ControlChainState sender)
    {
        if (encoded.Length == 0 || encoded.Length > MaxRecordBytes)
            throw new InvalidDataException("Invalid introduction record.");
        var reader = new TlsReader(encoded);
        if (!reader.ReadOpaque(Domain.Length).SequenceEqual(Domain))
            throw new InvalidDataException("Invalid introduction domain.");
        byte kindByte = reader.ReadUint8();
        if (kindByte is < 1 or > 4)
            throw new InvalidDataException("Invalid introduction kind.");
        var kind = (IntroductionKind)kindByte;
        byte[] senderAccountId = reader.ReadOpaque(32).ToArray();
        byte[] recipientAccountId = reader.ReadOpaque(32).ToArray();
        byte[] senderDeviceId = reader.ReadOpaque(16).ToArray();
        if (!recipientAccountId.AsSpan().SequenceEqual(expectedRecipientAccountId) ||
            !senderAccountId.AsSpan().SequenceEqual(sender.AccountId))
            throw new CryptographicException("Introduction identity mismatch.");
        int count = PayloadCount(kind);
        var payloads = new byte[count][];
        for (int i = 0; i < count; i++)
            payloads[i] = reader.ReadVector(128 * 1024).ToArray();
        int signedLength = encoded.Length - reader.Remaining;
        byte[] signature = reader.ReadVector(SignaturePrimitives.MlDsa44SignatureSize).ToArray();
        reader.EnsureConsumed();
        var device = sender.ActiveDevices.SingleOrDefault(d => d.DeviceId.AsSpan().SequenceEqual(senderDeviceId))
            ?? throw new CryptographicException("Introduction signer is not active.");
        if (!SignaturePrimitives.Verify(SignatureAlgorithmKind.MlDsa44, device.MlsSigningMlDsa44PublicKey,
                encoded.AsSpan(0, signedLength), signature))
            throw new CryptographicException("Invalid introduction signature.");
        return new DirectIntroduction(kind, senderAccountId, recipientAccountId, senderDeviceId, payloads);
    }
}
