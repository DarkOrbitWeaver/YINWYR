using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Yinwyr.Core.Encoding;

// Canonical TLS presentation-language framing (RFC 9420 Section 2.1.2).
public sealed class TlsWriter : IDisposable
{
    private readonly MemoryStream stream;
    private bool disposed;

    public TlsWriter(int initialCapacity = 256)
    {
        stream = new MemoryStream(initialCapacity);
    }

    public int Length => checked((int)stream.Length);

    public void WriteUint8(byte value) => stream.WriteByte(value);

    public void WriteUint16(ushort value)
    {
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, value);
        stream.Write(buf);
    }

    public void WriteUint32(uint value)
    {
        Span<byte> buf = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buf, value);
        stream.Write(buf);
    }

    public void WriteUint64(ulong value)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(buf, value);
        stream.Write(buf);
    }

    public void WriteBytes(ReadOnlySpan<byte> bytes) => stream.Write(bytes);

    public void WriteVarInt(int value)
    {
        Span<byte> buf = stackalloc byte[4];
        int written = WriteLength(buf, value);
        stream.Write(buf[..written]);
    }

    public void WriteVector(ReadOnlySpan<byte> value)
    {
        WriteVarInt(value.Length);
        stream.Write(value);
    }

    public ReadOnlySpan<byte> WrittenSpan => stream.GetBuffer().AsSpan(0, checked((int)stream.Length));

    public byte[] ToArray() => WrittenSpan.ToArray();

    public static int WriteLength(Span<byte> output, int value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(value, 0x3fffffff);

        if (value < 64)
        {
            output[0] = (byte)value;
            return 1;
        }

        if (value < 16384)
        {
            BinaryPrimitives.WriteUInt16BigEndian(output, (ushort)(value | 0x4000));
            return 2;
        }

        BinaryPrimitives.WriteUInt32BigEndian(output, (uint)value | 0x80000000u);
        return 4;
    }

    public void Dispose()
    {
        if (disposed) return;
        byte[] buffer = stream.GetBuffer();
        CryptographicOperations.ZeroMemory(buffer);
        stream.Dispose();
        disposed = true;
    }
}

public ref struct TlsReader
{
    private ReadOnlySpan<byte> remaining;

    public TlsReader(ReadOnlySpan<byte> data)
    {
        remaining = data;
    }

    public int Remaining => remaining.Length;
    public bool IsEmpty => remaining.IsEmpty;
    public ReadOnlySpan<byte> RemainingSpan => remaining;

    public bool TryReadUint8(out byte value)
    {
        if (remaining.IsEmpty)
        {
            value = 0;
            return false;
        }

        value = remaining[0];
        remaining = remaining[1..];
        return true;
    }

    public byte ReadUint8()
    {
        if (!TryReadUint8(out byte value))
            throw new InvalidDataException("Unexpected end of TLS stream reading uint8.");
        return value;
    }

    public bool TryReadUint16(out ushort value)
    {
        if (remaining.Length < 2)
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt16BigEndian(remaining);
        remaining = remaining[2..];
        return true;
    }

    public ushort ReadUint16()
    {
        if (!TryReadUint16(out ushort value))
            throw new InvalidDataException("Unexpected end of TLS stream reading uint16.");
        return value;
    }

    public bool TryReadUint32(out uint value)
    {
        if (remaining.Length < 4)
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt32BigEndian(remaining);
        remaining = remaining[4..];
        return true;
    }

    public uint ReadUint32()
    {
        if (!TryReadUint32(out uint value))
            throw new InvalidDataException("Unexpected end of TLS stream reading uint32.");
        return value;
    }

    public bool TryReadUint64(out ulong value)
    {
        if (remaining.Length < 8)
        {
            value = 0;
            return false;
        }

        value = BinaryPrimitives.ReadUInt64BigEndian(remaining);
        remaining = remaining[8..];
        return true;
    }

    // Times travel as unsigned but are signed everywhere else.
    public long ReadUnixSeconds() => ReadUint64() is <= long.MaxValue and var value
        ? (long)value : throw new InvalidDataException("Time is out of range.");

    public ulong ReadUint64()
    {
        if (!TryReadUint64(out ulong value))
            throw new InvalidDataException("Unexpected end of TLS stream reading uint64.");
        return value;
    }

    public bool TryReadOpaque(int length, out ReadOnlySpan<byte> value)
    {
        if (length < 0 || remaining.Length < length)
        {
            value = default;
            return false;
        }

        value = remaining[..length];
        remaining = remaining[length..];
        return true;
    }

    public ReadOnlySpan<byte> ReadOpaque(int length)
    {
        if (!TryReadOpaque(length, out var value))
            throw new InvalidDataException($"Expected {length} bytes in TLS stream.");
        return value;
    }

    public bool TryReadLength(out int value)
    {
        value = 0;
        if (remaining.IsEmpty) return false;

        int prefix = remaining[0] >> 6;
        if (prefix == 3) return false;

        int size = 1 << prefix;
        if (remaining.Length < size) return false;

        int candidate = remaining[0] & 63;
        for (int i = 1; i < size; i++)
            candidate = (candidate << 8) | remaining[i];

        if ((size == 2 && candidate < 64) ||
            (size == 4 && candidate < 16384))
            return false;

        remaining = remaining[size..];
        value = candidate;
        return true;
    }

    public bool TryReadVector(int maxLength, out ReadOnlySpan<byte> value)
    {
        value = default;
        var cursor = remaining;
        if (maxLength < 0 || !TryReadLength(out int length) ||
            length > maxLength || length > remaining.Length)
        {
            remaining = cursor;
            return false;
        }

        value = remaining[..length];
        remaining = remaining[length..];
        return true;
    }

    public ReadOnlySpan<byte> ReadVector(int maxLength)
    {
        if (!TryReadVector(maxLength, out var value))
            throw new InvalidDataException("Invalid or oversized TLS vector.");
        return value;
    }

    public void EnsureConsumed()
    {
        if (!remaining.IsEmpty)
            throw new InvalidDataException($"Unexpected trailing bytes ({remaining.Length}) in TLS stream.");
    }
}
