using System.Security.Cryptography;

namespace Yinwyr.Core.Crypto;

// Owned byte buffer that wipes its contents on dispose.
// Note: managed GC copies cannot be prevented completely; keep secret lifetimes short.
public sealed class OwnedSecret : IDisposable
{
    private byte[]? bytes;
    private bool disposed;

    public OwnedSecret(int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        bytes = new byte[length];
    }

    private OwnedSecret(byte[] ownedBytes)
    {
        bytes = ownedBytes;
    }

    public static OwnedSecret Random(int length)
    {
        var buffer = new byte[length];
        RandomNumberGenerator.Fill(buffer);
        return new OwnedSecret(buffer);
    }

    public static OwnedSecret CopyFrom(ReadOnlySpan<byte> source)
    {
        var buffer = source.ToArray();
        return new OwnedSecret(buffer);
    }

    public static OwnedSecret WrapOwned(byte[] buffer) => new(buffer);

    public ReadOnlySpan<byte> Span
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return bytes!;
        }
    }

    public byte[] ExposeArrayForCrypto()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return bytes!;
    }

    public byte[] CloneBytes()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return bytes!.ToArray();
    }

    public int Length
    {
        get
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            return bytes!.Length;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        if (bytes is not null)
        {
            CryptographicOperations.ZeroMemory(bytes);
            bytes = null;
        }
        disposed = true;
    }
}

public static class SecretWipe
{
    public static void Zero(byte[]? buffer)
    {
        if (buffer is not null)
            CryptographicOperations.ZeroMemory(buffer);
    }

    public static void Zero(Span<byte> buffer) => CryptographicOperations.ZeroMemory(buffer);
}
