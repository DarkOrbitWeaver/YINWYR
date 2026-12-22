using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Yinwyr.Core.Platform;

namespace Yinwyr.Desktop;

// Normal and PIN modes wrap the vault key for the current Windows user.
// Secure lock generates a saved unlock key on demand and removes this envelope.
// DPAPI separates Windows users and protects copies, but any process in the
// signed-in user session can unwrap it.
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsDeviceKeyProtector : IVaultKeyProtector
{
    private const int KeyLength = 32;
    private const uint CryptProtectUiForbidden = 0x1;

    public PlatformQualificationReport ProbeQualification() => new(
        KeyProtectionKind.DeviceLocalKey,
        false,
        false,
        "Windows DPAPI current-user convenience key.",
        IsDeviceLocalProtectionQualified: OperatingSystem.IsWindows());

    // DPAPI wraps under the signed-in Windows user's master key, which the app cannot
    // revoke; a copy of the vault files can still be opened by that same user.
    public Task DestroyAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (secretKey.Length != KeyLength) throw new ArgumentException("Expected a 256-bit vault key.", nameof(secretKey));
        if (purposeContext.Length is < 1 or > 256) throw new ArgumentException("Invalid key purpose.", nameof(purposeContext));

        byte[] entropy = SHA256.HashData(purposeContext);
        DataBlob input = default, entropyBlob = default, output = default;
        try
        {
            Allocate(secretKey, out input);
            Allocate(entropy, out entropyBlob);
            if (!CryptProtectData(ref input, nint.Zero, ref entropyBlob, nint.Zero, nint.Zero,
                    CryptProtectUiForbidden, out output))
                throw new CryptographicException("Windows could not protect the device unlock key.",
                    new Win32Exception(Marshal.GetLastWin32Error()));

            byte[] result = new byte[output.cbData];
            Marshal.Copy(output.pbData, result, 0, result.Length);
            return Task.FromResult(result);
        }
        finally
        {
            WipeAndFree(ref input);
            WipeAndFree(ref entropyBlob);
            WipeAndFree(ref output);
            CryptographicOperations.ZeroMemory(entropy);
        }
    }

    public Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (wrappedBlob.Length is < KeyLength or > 8192) throw new CryptographicException("Invalid device key envelope.");
        if (purposeContext.Length is < 1 or > 256) throw new CryptographicException("Invalid key purpose.");

        byte[] entropy = SHA256.HashData(purposeContext);
        DataBlob input = default, entropyBlob = default, output = default;
        byte[]? opened = null;
        try
        {
            Allocate(wrappedBlob, out input);
            Allocate(entropy, out entropyBlob);
            if (!CryptUnprotectData(ref input, nint.Zero, ref entropyBlob, nint.Zero, nint.Zero,
                    CryptProtectUiForbidden, out output))
                throw new CryptographicException("Windows could not open the device unlock key.",
                    new Win32Exception(Marshal.GetLastWin32Error()));

            opened = new byte[output.cbData];
            Marshal.Copy(output.pbData, opened, 0, opened.Length);
            if (opened.Length != KeyLength)
            {
                CryptographicOperations.ZeroMemory(opened);
                throw new CryptographicException("Unexpected device unlock key length.");
            }
            byte[] result = opened;
            opened = null;
            return Task.FromResult(result);
        }
        finally
        {
            WipeAndFree(ref input);
            WipeAndFree(ref entropyBlob);
            WipeAndFree(ref output);
            CryptographicOperations.ZeroMemory(entropy);
            if (opened is not null) CryptographicOperations.ZeroMemory(opened);
        }
    }

    private static void Allocate(ReadOnlySpan<byte> bytes, out DataBlob blob)
    {
        blob = new DataBlob { cbData = bytes.Length, pbData = Marshal.AllocHGlobal(bytes.Length) };
        try { Marshal.Copy(bytes.ToArray(), 0, blob.pbData, bytes.Length); }
        catch { Marshal.FreeHGlobal(blob.pbData); blob = default; throw; }
    }

    private static void WipeAndFree(ref DataBlob blob)
    {
        if (blob.pbData == nint.Zero) return;
        try
        {
            if (blob.cbData > 0) Marshal.Copy(new byte[blob.cbData], 0, blob.pbData, blob.cbData);
        }
        finally { LocalFree(blob.pbData); blob = default; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public nint pbData;
    }

    [LibraryImport("crypt32.dll", EntryPoint = "CryptProtectData", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(ref DataBlob input, nint description, ref DataBlob entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [LibraryImport("crypt32.dll", EntryPoint = "CryptUnprotectData", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(ref DataBlob input, nint description, ref DataBlob entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [LibraryImport("kernel32.dll", EntryPoint = "LocalFree")]
    private static partial nint LocalFree(nint memory);
}
