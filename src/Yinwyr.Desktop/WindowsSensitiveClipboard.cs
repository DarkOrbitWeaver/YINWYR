using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Yinwyr.Views;

namespace Yinwyr.Desktop;

// Writes copied secrets directly because Avalonia's text copy does not expose the
// Windows clipboard formats that opt content out of clipboard history, cloud sync
// and clipboard monitors. ClearIfCurrentAsync removes only the entry this instance
// placed and leaves a clipboard item that was copied elsewhere untouched.
[SupportedOSPlatform("windows")]
internal sealed class WindowsSensitiveClipboard : ISensitiveClipboard
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private const uint GmemZeroInit = 0x0040;
    private const int OpenAttempts = 4;
    private const int OpenRetryMilliseconds = 5;
    private readonly Func<nint> ownerWindow;
    private readonly uint markerFormat;
    private readonly uint[] skipFormats;
    private byte[]? ownedDigest;
    private string? ownedMarker;
    private int ownedLength;

    public WindowsSensitiveClipboard(Func<nint> ownerWindow)
    {
        this.ownerWindow = ownerWindow;
        markerFormat = RegisterClipboardFormat("YINWYR.SensitiveCopy");
        skipFormats =
        [
            RegisterClipboardFormat("CanIncludeInClipboardHistory"),
            RegisterClipboardFormat("CanUploadToCloudClipboard"),
            RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing")
        ];
    }

    public Task SetSensitiveTextAsync(string text)
    {
        nint window = ownerWindow();
        if (window == nint.Zero || !OpenClipboardWithRetry(window))
            throw new InvalidOperationException("Clipboard is unavailable.");
        try
        {
            if (!EmptyClipboard()) throw new InvalidOperationException("Clipboard is unavailable.");
            string marker = Guid.NewGuid().ToString("N");
            if (markerFormat != 0) SetText(markerFormat, marker);
            SetText(CfUnicodeText, text);
            foreach (uint format in skipFormats)
            {
                if (format != 0 && !TrySetDwordZero(format))
                    Trace.TraceWarning("Clipboard privacy hint could not be applied.");
            }
            ownedDigest = Digest(text);
            ownedMarker = marker;
            ownedLength = text.Length;
            return Task.CompletedTask;
        }
        finally
        {
            _ = CloseClipboard();
        }
    }

    public Task ClearIfCurrentAsync()
    {
        byte[]? digest = ownedDigest;
        string? marker = ownedMarker;
        if (digest is null || marker is null) return Task.CompletedTask;
        int length = ownedLength;
        nint window = ownerWindow();
        if (window == nint.Zero || !OpenClipboardWithRetry(window)) return Task.CompletedTask;
        try
        {
            bool owned = HasOwnedMarker(marker) && HasText(digest, length);
            if (!owned)
            {
                ownedDigest = null;
                ownedMarker = null;
                ownedLength = 0;
                return Task.CompletedTask;
            }
            if (EmptyClipboard())
            {
                ownedDigest = null;
                ownedMarker = null;
                ownedLength = 0;
            }
        }
        finally
        {
            _ = CloseClipboard();
        }
        return Task.CompletedTask;
    }

    private static void SetText(uint format, string value)
    {
        nint memory = AllocateUnicode(value);
        if (SetClipboardData(format, memory) == nint.Zero)
        {
            _ = GlobalFree(memory);
            throw new InvalidOperationException("Clipboard is unavailable.");
        }
    }

    private static bool TrySetDwordZero(uint format)
    {
        nint memory = GlobalAlloc(GmemMoveable | GmemZeroInit, sizeof(uint));
        if (memory == nint.Zero) return false;
        if (SetClipboardData(format, memory) == nint.Zero)
        {
            _ = GlobalFree(memory);
            return false;
        }
        return true;
    }

    private static nint AllocateUnicode(string value)
    {
        nuint bytes = (nuint)((value.Length + 1) * sizeof(char));
        nint memory = GlobalAlloc(GmemMoveable | GmemZeroInit, bytes);
        if (memory == nint.Zero) throw new InvalidOperationException("Clipboard is unavailable.");
        nint target = GlobalLock(memory);
        if (target == nint.Zero)
        {
            _ = GlobalFree(memory);
            throw new InvalidOperationException("Clipboard is unavailable.");
        }
        try
        {
            char[] characters = value.ToCharArray();
            Marshal.Copy(characters, 0, target, characters.Length);
        }
        finally
        {
            _ = GlobalUnlock(memory);
        }
        return memory;
    }

    private bool HasOwnedMarker(string marker)
    {
        if (markerFormat == 0) return true;
        nint handle = GetClipboardData(markerFormat);
        if (handle == nint.Zero) return false;
        string? current = ReadClipboardUnicode(handle, marker.Length);
        return string.Equals(current, marker, StringComparison.Ordinal);
    }

    private static bool HasText(byte[] expectedDigest, int expectedLength)
    {
        nint handle = GetClipboardData(CfUnicodeText);
        if (handle == nint.Zero) return false;
        string? current = ReadClipboardUnicode(handle, expectedLength);
        if (current is null) return false;
        return CryptographicOperations.FixedTimeEquals(Digest(current), expectedDigest);
    }

    // Clipboard text is allocated by its owner, so bound the read with GlobalSize
    // and reject a block that does not contain a terminating NUL inside its size.
    private static string? ReadClipboardUnicode(nint handle, int expectedLength)
    {
        if (expectedLength < 0 || expectedLength >= int.MaxValue) return null;
        nuint size = GlobalSize(handle);
        if (size == 0 || size % sizeof(char) != 0) return null;
        nuint chars = size / sizeof(char);
        if (chars == 0) return null;
        nuint limit = (nuint)expectedLength + 1;
        int scan = chars < limit ? (int)chars : (int)limit;
        nint pointer = GlobalLock(handle);
        if (pointer == nint.Zero) return null;
        try
        {
            string? text = Marshal.PtrToStringUni(pointer, scan);
            if (text is null) return null;
            int end = text.IndexOf('\0');
            if (end < 0) return null;
            return text.Substring(0, end);
        }
        finally
        {
            _ = GlobalUnlock(handle);
        }
    }

    private static byte[] Digest(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));

    private static bool OpenClipboardWithRetry(nint window)
    {
        for (int attempt = 0; attempt < OpenAttempts; attempt++)
        {
            if (OpenClipboard(window)) return true;
            if (attempt + 1 < OpenAttempts) Thread.Sleep(OpenRetryMilliseconds);
        }
        return false;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint uFormat, nint hMem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetClipboardData(uint uFormat);

    [DllImport("user32.dll", EntryPoint = "RegisterClipboardFormatW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterClipboardFormat(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nuint GlobalSize(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalFree(nint hMem);
}