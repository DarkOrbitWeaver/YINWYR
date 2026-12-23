using System.Security.Cryptography;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Mls;

namespace Yinwyr.Core.Identity;

// Both roots must already be independently pinned. This exchange does not establish identity.
internal static class DirectConversationHandshake
{
    internal const int MaxRecordBytes = 128 * 1024;
    internal const long RequestLifetimeSeconds = 24 * 3600;
    // Two devices that both pass the witness clock check can still be this far apart.
    internal const long ClockAllowanceSeconds = 2 * FreshnessEvaluator.ChallengeWindowSeconds;
    // The receiver refuses a longer lifetime than the limit, so leave room for a clock behind ours.
    internal const long NewRequestLifetimeSeconds = RequestLifetimeSeconds - ClockAllowanceSeconds;
    internal sealed record Request(byte[] Id, byte[] Package, long Expires);
    internal sealed record Response(byte[] Welcome);

    internal static byte[] CreateRequest(string origin, ControlChainState sender, ControlChainState recipient,
        byte[] deviceId, byte[] signingSeed, MlsKeyPackageBundle package, long expires)
    {
        using var writer = new TlsWriter(8192);
        writer.WriteBytes("YINWYR-DIRECT-REQUEST-V1"u8);
        WriteBinding(writer, origin, sender, recipient, deviceId);
        writer.WriteBytes(RandomNumberGenerator.GetBytes(16));
        writer.WriteUint64(checked((ulong)expires));
        writer.WriteVector(package.KeyPackage.EncodeMlsMessage());
        return Sign(writer, signingSeed);
    }

    internal static bool IsRequest(byte[] encoded) => encoded.AsSpan().StartsWith("YINWYR-DIRECT-REQUEST-V1"u8);

    internal static bool IsCurrentRequest(byte[] encoded, string origin, ControlChainState sender, ControlChainState recipient, long now)
    {
        try
        {
            VerifyRequest(encoded, origin, sender, recipient, now);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
        {
            return false;
        }
    }

    internal static Request VerifyRequest(byte[] encoded, string origin, ControlChainState sender,
        ControlChainState recipient, long now, bool answered = false)
    {
        if (encoded.Length > MaxRecordBytes || sender.ActiveDevices.Count != 1 ||
            recipient.ActiveDevices.Count != 1 || !PairingCeremony.ShouldCreateCanonicalGroup(recipient.AccountId, sender.AccountId))
            throw new InvalidDataException("Direct setup requires the canonical creator and one active device per account.");
        var reader = new TlsReader(encoded);
        if (!reader.ReadOpaque("YINWYR-DIRECT-REQUEST-V1"u8.Length).SequenceEqual("YINWYR-DIRECT-REQUEST-V1"u8))
            throw new InvalidDataException("Invalid direct request domain.");
        var device = ReadBinding(ref reader, origin, sender, recipient);
        byte[] id = reader.ReadOpaque(16).ToArray();
        long expires = checked((long)reader.ReadUint64());
        byte[] package = reader.ReadVector(65_536).ToArray();
        VerifySignature(ref reader, encoded, device.MlsSigningMlDsa44PublicKey);
        if (now < 0 || !answered && (expires <= now || expires - now > RequestLifetimeSeconds))
            throw new InvalidDataException("Direct request expired or invalid.");
        var kp = MlsKeyPackage.DecodeMlsMessage(package);
        if (!kp.Verify(MlsCipherSuite.PqHybrid0x0020, checked((ulong)now)) ||
            !kp.LeafNode.Credential.Identity.AsSpan().SequenceEqual(device.DeviceId) ||
            !kp.LeafNode.SignatureKey.AsSpan().SequenceEqual(device.MlsSigningMlDsa44PublicKey))
            throw new CryptographicException("Direct request package is not authorized.");
        return new Request(id, package, expires);
    }

    internal static byte[] CreateResponse(string origin, ControlChainState sender, ControlChainState recipient,
        byte[] deviceId, byte[] signingSeed, byte[] exactRequest, byte[] welcome)
    {
        using var writer = new TlsWriter(8192);
        writer.WriteBytes("YINWYR-DIRECT-RESPONSE-V1"u8);
        WriteBinding(writer, origin, sender, recipient, deviceId);
        writer.WriteBytes(SHA384.HashData(exactRequest));
        writer.WriteVector(welcome);
        return Sign(writer, signingSeed);
    }

    internal static Response VerifyResponse(byte[] encoded, string origin, ControlChainState sender,
        ControlChainState recipient, byte[] exactRequest)
    {
        if (encoded.Length > MaxRecordBytes || sender.ActiveDevices.Count != 1 || recipient.ActiveDevices.Count != 1 ||
            !PairingCeremony.ShouldCreateCanonicalGroup(sender.AccountId, recipient.AccountId))
            throw new InvalidDataException("Invalid direct response roster.");
        var reader = new TlsReader(encoded);
        if (!reader.ReadOpaque("YINWYR-DIRECT-RESPONSE-V1"u8.Length).SequenceEqual("YINWYR-DIRECT-RESPONSE-V1"u8))
            throw new InvalidDataException("Invalid direct response domain.");
        var device = ReadBinding(ref reader, origin, sender, recipient);
        if (!reader.ReadOpaque(48).SequenceEqual(SHA384.HashData(exactRequest)))
            throw new CryptographicException("Direct response does not match the pending request.");
        byte[] welcome = reader.ReadVector(120_000).ToArray();
        VerifySignature(ref reader, encoded, device.MlsSigningMlDsa44PublicKey);
        return new Response(welcome);
    }

    internal sealed record DeviceRequest(byte[] DeviceId,byte[] Committer,byte[] Package);
    internal sealed record DeviceWelcome(byte[] Welcome,ulong Epoch,byte[] ContextDigest)
    {
        internal bool Matches(MlsGroupSession session)=>Epoch==session.GroupContext.Epoch &&
            ContextDigest.AsSpan().SequenceEqual(SHA384.HashData(session.GroupContext.Encode()));
    }

    // This request is addressed to one existing installation of the same
    // account. Do not hand the same one-use package to competing committers.
    internal static byte[] CreateDeviceRequest(string origin,ControlChainState own,ControlChainState peer,
        byte[] device,byte[] committer,byte[] seed,MlsKeyPackageBundle package,long expires)
    {
        using var w=new TlsWriter(8192);
        w.WriteBytes("YINWYR-DIRECT-DEVICE-REQUEST-V1"u8);
        WriteBinding(w,origin,own,peer,device);
        w.WriteBytes(committer);
        w.WriteBytes(RandomNumberGenerator.GetBytes(16));
        w.WriteUint64(checked((ulong)expires));
        w.WriteVector(package.KeyPackage.EncodeMlsMessage());
        return Sign(w,seed);
    }

    internal static DeviceRequest VerifyDeviceRequest(byte[] record,string origin,ControlChainState own,
        ControlChainState peer,long now)
    {
        if(record.Length>MaxRecordBytes || own.ActiveDevices.Count is <2 or >3 ||
            peer.ActiveDevices.Count is <1 or >3)
            throw new InvalidDataException("Invalid conversation device roster.");
        var r=new TlsReader(record);
        if(!r.ReadOpaque("YINWYR-DIRECT-DEVICE-REQUEST-V1"u8.Length).SequenceEqual("YINWYR-DIRECT-DEVICE-REQUEST-V1"u8))
            throw new InvalidDataException("Invalid conversation admission request.");
        var device=ReadBinding(ref r,origin,own,peer);
        byte[] committer=r.ReadOpaque(16).ToArray();
        r.ReadOpaque(16);
        long expires=checked((long)r.ReadUint64());
        byte[] package=r.ReadVector(65_536).ToArray();
        VerifySignature(ref r,record,device.MlsSigningMlDsa44PublicKey);
        if(committer.AsSpan().SequenceEqual(device.DeviceId) ||
            !own.ActiveDevices.Any(d=>d.DeviceId.AsSpan().SequenceEqual(committer)) ||
            now<0 || expires<=now || expires-now>RequestLifetimeSeconds)
            throw new CryptographicException("Conversation admission target or lifetime invalid.");
        var kp=MlsKeyPackage.DecodeMlsMessage(package);
        if(!kp.Verify(MlsCipherSuite.PqHybrid0x0020,checked((ulong)now)) ||
            !kp.LeafNode.Credential.Identity.AsSpan().SequenceEqual(device.DeviceId) ||
            !kp.LeafNode.SignatureKey.AsSpan().SequenceEqual(device.MlsSigningMlDsa44PublicKey))
            throw new CryptographicException("Conversation admission package is not authorized.");
        return new DeviceRequest(device.DeviceId,committer,package);
    }

    internal static byte[] CreateDeviceWelcome(string origin,ControlChainState own,ControlChainState peer,
        byte[] committer,byte[] seed,byte[] exactRequest,byte[] welcome,MlsGroupSession next)
    {
        using var w=new TlsWriter(8192);
        w.WriteBytes("YINWYR-DIRECT-DEVICE-WELCOME-V1"u8);
        WriteBinding(w,origin,own,peer,committer);
        w.WriteBytes(SHA384.HashData(exactRequest));
        w.WriteUint64(next.GroupContext.Epoch);
        w.WriteBytes(SHA384.HashData(next.GroupContext.Encode()));
        w.WriteVector(welcome);
        return Sign(w,seed);
    }

    internal static DeviceWelcome VerifyDeviceWelcome(byte[] record,string origin,ControlChainState own,
        ControlChainState peer,byte[] exactRequest,byte[] committer)
    {
        if(record.Length>MaxRecordBytes)throw new InvalidDataException("Conversation Welcome too large.");
        var r=new TlsReader(record);
        if(!r.ReadOpaque("YINWYR-DIRECT-DEVICE-WELCOME-V1"u8.Length).SequenceEqual("YINWYR-DIRECT-DEVICE-WELCOME-V1"u8))
            throw new InvalidDataException("Invalid conversation Welcome domain.");
        var device=ReadBinding(ref r,origin,own,peer);
        if(!device.DeviceId.AsSpan().SequenceEqual(committer) ||
            !r.ReadOpaque(48).SequenceEqual(SHA384.HashData(exactRequest)))
            throw new CryptographicException("Conversation Welcome is not from the designated installation.");
        ulong epoch=r.ReadUint64();
        byte[] digest=r.ReadOpaque(48).ToArray();
        byte[] welcome=r.ReadVector(120_000).ToArray();
        VerifySignature(ref r,record,device.MlsSigningMlDsa44PublicKey);
        if(epoch<2||welcome.Length==0)throw new CryptographicException("Invalid ordered conversation epoch.");
        return new DeviceWelcome(welcome,epoch,digest);
    }

    private static void WriteBinding(TlsWriter writer, string origin, ControlChainState sender,
        ControlChainState recipient, byte[] deviceId)
    {
        writer.WriteVector(System.Text.Encoding.UTF8.GetBytes(origin));
        writer.WriteBytes(sender.AccountId);
        writer.WriteBytes(sender.HeadDigest);
        writer.WriteBytes(recipient.AccountId);
        writer.WriteBytes(recipient.HeadDigest);
        writer.WriteBytes(deviceId);
    }

    private static DeviceIdentityRecord ReadBinding(ref TlsReader reader, string origin,
        ControlChainState sender, ControlChainState recipient)
    {
        if (!reader.ReadVector(512).SequenceEqual(System.Text.Encoding.UTF8.GetBytes(origin)) ||
            !reader.ReadOpaque(32).SequenceEqual(sender.AccountId) ||
            !reader.ReadOpaque(48).SequenceEqual(sender.HeadDigest) ||
            !reader.ReadOpaque(32).SequenceEqual(recipient.AccountId) ||
            !reader.ReadOpaque(48).SequenceEqual(recipient.HeadDigest))
            throw new CryptographicException("Direct setup identity or directory head changed.");
        byte[] deviceId = reader.ReadOpaque(16).ToArray();
        return sender.ActiveDevices.SingleOrDefault(d => d.DeviceId.AsSpan().SequenceEqual(deviceId))
            ?? throw new CryptographicException("Direct setup signer is not active.");
    }

    private static byte[] Sign(TlsWriter writer, byte[] seed)
    {
        writer.WriteVector(SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, seed, writer.WrittenSpan));
        byte[] record = writer.ToArray();
        if (record.Length > MaxRecordBytes) throw new InvalidDataException("Direct setup record too large.");
        return record;
    }

    private static void VerifySignature(ref TlsReader reader, byte[] encoded, byte[] key)
    {
        int length = encoded.Length - reader.Remaining;
        byte[] signature = reader.ReadVector(SignaturePrimitives.MlDsa44SignatureSize).ToArray();
        reader.EnsureConsumed();
        if (!SignaturePrimitives.Verify(SignatureAlgorithmKind.MlDsa44, key, encoded.AsSpan(0,length), signature))
            throw new CryptographicException("Invalid direct setup signature.");
    }
}
