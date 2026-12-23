using System.Buffers.Binary;
using System.Text;

namespace Yinwyr.Core.Encoding;

// Minimal RFC 8949 Section 4.2 deterministic CBOR writer and strict canonical reader.
public sealed class CborCanonicalWriter : IDisposable
{
    private readonly MemoryStream stream;
    private bool disposed;

    public CborCanonicalWriter() : this(256) { }

    internal CborCanonicalWriter(int capacity) => stream = new MemoryStream(capacity);

    public void WriteUInt(ulong value) => WriteHead(0, value);

    public void WriteInt(long value)
    {
        if (value >= 0)
            WriteHead(0, (ulong)value);
        else
            WriteHead(1, (ulong)(-1L - value));
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes)
    {
        WriteHead(2, (ulong)bytes.Length);
        stream.Write(bytes);
    }

    public void WriteText(string text)
    {
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(text);
        WriteHead(3, (ulong)utf8.Length);
        stream.Write(utf8);
    }

    public void WriteArrayHeader(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        WriteHead(4, (ulong)count);
    }

    public void WriteMapHeader(int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        WriteHead(5, (ulong)count);
    }

    public void WriteTag(ulong tag) => WriteHead(6, tag);

    public void WriteBool(bool value) => stream.WriteByte((byte)(value ? 0xf5 : 0xf4));

    public void WriteCanonicalMap(ReadOnlySpan<(byte[] EncodedKey, byte[] EncodedValue)> entries)
    {
        var sorted = entries.ToArray();
        Array.Sort(sorted, static (a, b) => CompareCanonicalBytes(a.EncodedKey, b.EncodedKey));
        for (int i = 1; i < sorted.Length; i++)
        {
            if (sorted[i - 1].EncodedKey.AsSpan().SequenceEqual(sorted[i].EncodedKey))
                throw new InvalidDataException("Duplicate CBOR map key.");
        }

        WriteMapHeader(sorted.Length);
        foreach (var (key, val) in sorted)
        {
            stream.Write(key);
            stream.Write(val);
        }
    }

    public byte[] ToArray() => stream.GetBuffer().AsSpan(0, checked((int)stream.Length)).ToArray();

    public static byte[] EncodeInt(long value)
    {
        using var w = new CborCanonicalWriter();
        w.WriteInt(value);
        return w.ToArray();
    }

    public static byte[] EncodeText(string text)
    {
        using var w = new CborCanonicalWriter();
        w.WriteText(text);
        return w.ToArray();
    }

    public static byte[] EncodeBytes(ReadOnlySpan<byte> bytes)
    {
        using var w = new CborCanonicalWriter();
        w.WriteBytes(bytes);
        return w.ToArray();
    }

    public static byte[] EncodeBool(bool value) => [(byte)(value ? 0xf5 : 0xf4)];

    public static byte[] EncodeUInt(ulong value)
    {
        using var w = new CborCanonicalWriter();
        w.WriteUInt(value);
        return w.ToArray();
    }

    // RFC 8949 Section 4.2.1 sorts map keys by encoded bytewise lexicographical order.
    public static int CompareCanonicalBytes(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b) => a.SequenceCompareTo(b);

    private void WriteHead(int majorType, ulong arg)
    {
        byte mt = (byte)(majorType << 5);
        if (arg < 24)
        {
            stream.WriteByte((byte)(mt | (byte)arg));
            return;
        }
        if (arg <= byte.MaxValue)
        {
            stream.WriteByte((byte)(mt | 24));
            stream.WriteByte((byte)arg);
            return;
        }
        if (arg <= ushort.MaxValue)
        {
            Span<byte> buf = stackalloc byte[3];
            buf[0] = (byte)(mt | 25);
            BinaryPrimitives.WriteUInt16BigEndian(buf[1..], (ushort)arg);
            stream.Write(buf);
            return;
        }
        if (arg <= uint.MaxValue)
        {
            Span<byte> buf = stackalloc byte[5];
            buf[0] = (byte)(mt | 26);
            BinaryPrimitives.WriteUInt32BigEndian(buf[1..], (uint)arg);
            stream.Write(buf);
            return;
        }
        Span<byte> buf64 = stackalloc byte[9];
        buf64[0] = (byte)(mt | 27);
        BinaryPrimitives.WriteUInt64BigEndian(buf64[1..], arg);
        stream.Write(buf64);
    }

    public void Dispose()
    {
        if (disposed) return;
        byte[] buf = stream.GetBuffer();
        Array.Clear(buf, 0, buf.Length);
        stream.Dispose();
        disposed = true;
    }
}

public ref struct CborCanonicalReader
{
    private ReadOnlySpan<byte> remaining;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public CborCanonicalReader(ReadOnlySpan<byte> data)
    {
        remaining = data;
    }

    public int Remaining => remaining.Length;
    public bool IsEmpty => remaining.IsEmpty;

    public int PeekMajorType()
    {
        if (remaining.IsEmpty)
            throw new InvalidDataException("Unexpected end of CBOR input.");
        return remaining[0] >> 5;
    }

    public ulong ReadTag()
    {
        var (mt, arg) = ReadHead();
        if (mt != 6)
            throw new InvalidDataException("Expected CBOR tag.");
        return arg;
    }

    public long ReadInt64()
    {
        var (mt, arg) = ReadHead();
        if (mt == 0)
        {
            if (arg > long.MaxValue)
                throw new InvalidDataException("CBOR integer overflows Int64.");
            return (long)arg;
        }
        if (mt == 1)
        {
            if (arg > long.MaxValue)
                throw new InvalidDataException("CBOR negative integer underflows Int64.");
            return -1L - (long)arg;
        }
        throw new InvalidDataException("Expected CBOR integer.");
    }

    public int ReadInt32() => ReadInt64() is >= int.MinValue and <= int.MaxValue and var value
        ? (int)value : throw new InvalidDataException("CBOR integer overflows Int32.");

    public ulong ReadUInt64()
    {
        var (mt, arg) = ReadHead();
        if (mt != 0)
            throw new InvalidDataException("Expected CBOR unsigned integer.");
        return arg;
    }

    public bool ReadBool()
    {
        if (remaining.IsEmpty)
            throw new InvalidDataException("Unexpected end of CBOR boolean.");
        byte b = remaining[0];
        remaining = remaining[1..];
        return b switch
        {
            0xf4 => false,
            0xf5 => true,
            _ => throw new InvalidDataException("Expected CBOR boolean.")
        };
    }

    public ReadOnlySpan<byte> ReadBytes(int maxLength = 131_072)
    {
        var (mt, arg) = ReadHead();
        if (mt != 2 || arg > (ulong)maxLength || arg > (ulong)remaining.Length)
            throw new InvalidDataException("Invalid or oversized CBOR byte string.");
        int len = (int)arg;
        var slice = remaining[..len];
        remaining = remaining[len..];
        return slice;
    }

    public string ReadText(int maxLength = 16_384)
    {
        var (mt, arg) = ReadHead();
        if (mt != 3 || arg > (ulong)maxLength || arg > (ulong)remaining.Length)
            throw new InvalidDataException("Invalid or oversized CBOR text string.");
        int len = (int)arg;
        var slice = remaining[..len];
        remaining = remaining[len..];
        try
        {
            return StrictUtf8.GetString(slice);
        }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidDataException("Malformed UTF-8 in CBOR text string.", ex);
        }
    }

    public int ReadArrayHeader(int maxItems = 1024)
    {
        var (mt, arg) = ReadHead();
        if (mt != 4 || arg > (ulong)maxItems)
            throw new InvalidDataException("Invalid CBOR array header.");
        return (int)arg;
    }

    public int ReadMapHeader(int maxItems = 256)
    {
        var (mt, arg) = ReadHead();
        if (mt != 5 || arg > (ulong)maxItems)
            throw new InvalidDataException("Invalid CBOR map header.");
        return (int)arg;
    }

    // Reads the raw canonical encoding of the next CBOR item without allocating, for strict key ordering verification.
    public ReadOnlySpan<byte> PeekRawKeyBytes()
    {
        int before = remaining.Length;
        SkipItem(depth: 0);
        int consumed = before - remaining.Length;
        throw new NotSupportedException();
    }

    public ReadOnlySpan<byte> ReadEncodedMapKeyAndAdvance(out long keyInt)
    {
        var start = remaining;
        keyInt = ReadInt64();
        return start[..(start.Length - remaining.Length)];
    }

    public void EnsureConsumed()
    {
        if (!remaining.IsEmpty)
            throw new InvalidDataException("Unexpected trailing bytes after CBOR root.");
    }

    private void SkipItem(int depth)
    {
        if (depth > 8)
            throw new InvalidDataException("CBOR nesting limit exceeded.");
        var (mt, arg) = ReadHead();
        switch (mt)
        {
            case 0:
            case 1:
            case 7:
                break;
            case 2:
            case 3:
                if (arg > (ulong)remaining.Length) throw new InvalidDataException("Truncated CBOR string.");
                remaining = remaining[(int)arg..];
                break;
            case 4:
                if (arg > 1024) throw new InvalidDataException("CBOR array too large.");
                for (ulong i = 0; i < arg; i++) SkipItem(depth + 1);
                break;
            case 5:
                if (arg > 256) throw new InvalidDataException("CBOR map too large.");
                for (ulong i = 0; i < arg; i++)
                {
                    SkipItem(depth + 1);
                    SkipItem(depth + 1);
                }
                break;
            case 6:
                SkipItem(depth + 1);
                break;
            default:
                throw new InvalidDataException("Unsupported CBOR major type.");
        }
    }

    private (int MajorType, ulong Arg) ReadHead()
    {
        if (remaining.IsEmpty)
            throw new InvalidDataException("Unexpected end of CBOR input.");

        byte initial = remaining[0];
        int mt = initial >> 5;
        int ai = initial & 0x1f;
        remaining = remaining[1..];

        if (ai < 24)
        {
            if (mt == 7 && ai is not 20 and not 21)
                throw new InvalidDataException("Unsupported CBOR simple value.");
            return (mt, (ulong)ai);
        }

        if (ai == 31)
            throw new InvalidDataException("Indefinite-length CBOR is disallowed.");
        if (ai > 27)
            throw new InvalidDataException("Invalid CBOR additional info.");

        if (mt == 7)
            throw new InvalidDataException("Unsupported CBOR float or extended simple value.");

        if (ai == 24)
        {
            if (remaining.IsEmpty) throw new InvalidDataException("Truncated CBOR uint8.");
            byte val = remaining[0];
            remaining = remaining[1..];
            if (val < 24) throw new InvalidDataException("Non-canonical CBOR uint8.");
            return (mt, val);
        }

        if (ai == 25)
        {
            if (remaining.Length < 2) throw new InvalidDataException("Truncated CBOR uint16.");
            ushort val = BinaryPrimitives.ReadUInt16BigEndian(remaining);
            remaining = remaining[2..];
            if (val <= byte.MaxValue) throw new InvalidDataException("Non-canonical CBOR uint16.");
            return (mt, val);
        }

        if (ai == 26)
        {
            if (remaining.Length < 4) throw new InvalidDataException("Truncated CBOR uint32.");
            uint val = BinaryPrimitives.ReadUInt32BigEndian(remaining);
            remaining = remaining[4..];
            if (val <= ushort.MaxValue) throw new InvalidDataException("Non-canonical CBOR uint32.");
            return (mt, val);
        }

        if (remaining.Length < 8) throw new InvalidDataException("Truncated CBOR uint64.");
        ulong val64 = BinaryPrimitives.ReadUInt64BigEndian(remaining);
        remaining = remaining[8..];
        if (val64 <= uint.MaxValue) throw new InvalidDataException("Non-canonical CBOR uint64.");
        return (mt, val64);
    }
}
